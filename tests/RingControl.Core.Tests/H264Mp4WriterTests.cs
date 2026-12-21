using System.Buffers.Binary;
using System.Diagnostics;
using RingControl.Core.Media;

namespace RingControl.Core.Tests;

/// <summary>
/// Feeds a real H.264 stream (3 s, 320x240, 10 fps, made with ffmpeg) to the writer as RTP
/// payloads, the way Ring delivers it, and checks the resulting MP4.
/// </summary>
public sealed class H264Mp4WriterTests : IDisposable
{
    private const int Fps = 10;
    private const int Frames = 30;
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "ringcontrol-tests-" + Guid.NewGuid().ToString("N"));

    public H264Mp4WriterTests() => Directory.CreateDirectory(_folder);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch
        {
            // Ignore.
        }
    }

    [Fact]
    public void Writes_a_playable_mp4_from_rtp_payloads()
    {
        var path = Path.Combine(_folder, "clip.mp4");
        using (var writer = new H264Mp4Writer(path))
        {
            foreach (var (payload, timestamp) in Packetize(ReadNals()))
            {
                writer.WritePayload(payload, timestamp);
            }

            writer.Complete();

            Assert.True(writer.HasStarted);
            Assert.Equal(320, writer.Width);
            Assert.Equal(240, writer.Height);
            Assert.InRange(writer.FrameCount, Frames - 1, Frames);
            Assert.InRange(writer.Duration.TotalSeconds, 2.8, 3.1);
        }

        var boxes = TopLevelBoxes(File.ReadAllBytes(path));
        Assert.Equal("ftyp", boxes[0]);
        Assert.Equal("moov", boxes[1]);
        Assert.Contains("moof", boxes);
        Assert.Contains("mdat", boxes);

        AssertDecodes(path, Frames - 1);
    }

    [Fact]
    public void Waits_for_a_keyframe_before_writing()
    {
        var path = Path.Combine(_folder, "late-start.mp4");
        var nals = ReadNals();

        // Start in the middle of a GOP, as when a recording starts on a running stream:
        // drop everything up to (but excluding) the second keyframe's parameter sets.
        var secondKeyframe = nals.Select((n, i) => (n, i)).Where(x => NalType(x.n.Data) == 5).Skip(1).First().i;
        var start = nals.Select((n, i) => (n, i)).First(x => x.i > 2 && NalType(x.n.Data) == 1).i;
        Assert.True(start < secondKeyframe);

        using (var writer = new H264Mp4Writer(path))
        {
            foreach (var (payload, timestamp) in Packetize(nals.Skip(start).ToList()))
            {
                writer.WritePayload(payload, timestamp);
            }

            writer.Complete();
            Assert.InRange(writer.FrameCount, Frames - 11, Frames - 9);
        }

        AssertDecodes(path, Frames - 11);
    }

    [Fact]
    public void A_lost_fragment_does_not_corrupt_the_file()
    {
        var path = Path.Combine(_folder, "loss.mp4");
        var packets = Packetize(ReadNals());

        // Drop one fragment in the middle of a large frame and report the loss.
        var victim = packets.FindIndex(packets.Count / 2, p => (p.Payload[0] & 0x1F) == 28 && (p.Payload[1] & 0xC0) == 0);
        Assert.True(victim > 0, "The fixture must contain fragmented frames.");

        using (var writer = new H264Mp4Writer(path))
        {
            for (var i = 0; i < packets.Count; i++)
            {
                if (i == victim)
                {
                    writer.NotifyPacketLoss();
                    continue;
                }

                writer.WritePayload(packets[i].Payload, packets[i].Timestamp);
            }

            writer.Complete();
        }

        AssertDecodes(path, minimumFrames: 10);
    }

    [Fact]
    public void An_empty_recording_leaves_no_header_and_does_not_throw()
    {
        var path = Path.Combine(_folder, "empty.mp4");
        using var writer = new H264Mp4Writer(path);
        writer.Complete();

        Assert.False(writer.HasStarted);
        Assert.Equal(0, writer.FrameCount);
    }

    private sealed record Nal(byte[] Data, uint Timestamp);

    private static int NalType(byte[] nal) => nal[0] & 0x1F;

    /// <summary>Splits the Annex-B fixture into NAL units with 90 kHz timestamps.</summary>
    private static List<Nal> ReadNals()
    {
        var data = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "testsrc-320x240-10fps.h264"));
        var starts = new List<(int Offset, int Prefix)>();

        for (var i = 0; i + 3 <= data.Length; i++)
        {
            if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 1)
            {
                var prefix = i > 0 && data[i - 1] == 0 ? 4 : 3;
                starts.Add((i + 3, prefix));
                i += 2;
            }
        }

        var nals = new List<Nal>();
        var frame = 0;
        for (var n = 0; n < starts.Count; n++)
        {
            var begin = starts[n].Offset;
            var end = n + 1 < starts.Count ? starts[n + 1].Offset - starts[n + 1].Prefix : data.Length;
            var nal = data[begin..end];
            nals.Add(new Nal(nal, (uint)(frame * 90000 / Fps)));

            if (NalType(nal) is 1 or 5)
            {
                frame++;
            }
        }

        return nals;
    }

    /// <summary>RFC 6184 packetization: single NAL units, or FU-A fragments above 1000 bytes.</summary>
    private static List<(byte[] Payload, uint Timestamp)> Packetize(IReadOnlyList<Nal> nals)
    {
        const int Mtu = 1000;
        var packets = new List<(byte[], uint)>();

        foreach (var nal in nals)
        {
            if (nal.Data.Length <= Mtu)
            {
                packets.Add((nal.Data, nal.Timestamp));
                continue;
            }

            var header = nal.Data[0];
            var offset = 1;
            while (offset < nal.Data.Length)
            {
                var size = Math.Min(Mtu, nal.Data.Length - offset);
                var fragment = new byte[size + 2];
                fragment[0] = (byte)((header & 0xE0) | 28);
                fragment[1] = (byte)(header & 0x1F);
                if (offset == 1)
                {
                    fragment[1] |= 0x80;
                }

                if (offset + size == nal.Data.Length)
                {
                    fragment[1] |= 0x40;
                }

                Array.Copy(nal.Data, offset, fragment, 2, size);
                packets.Add((fragment, nal.Timestamp));
                offset += size;
            }
        }

        return packets;
    }

    private static List<string> TopLevelBoxes(byte[] file)
    {
        var boxes = new List<string>();
        var offset = 0;
        while (offset + 8 <= file.Length)
        {
            var size = (int)BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(offset));
            boxes.Add(System.Text.Encoding.ASCII.GetString(file, offset + 4, 4));
            Assert.True(size >= 8 && offset + size <= file.Length, $"Invalid box size at {offset}.");
            offset += size;
        }

        Assert.Equal(file.Length, offset);
        return boxes;
    }

    /// <summary>Decodes the file with ffmpeg when it is installed (skipped otherwise).</summary>
    private static void AssertDecodes(string path, int minimumFrames)
    {
        var ffmpeg = FindFfmpeg();
        if (ffmpeg is null)
        {
            return;
        }

        var info = new ProcessStartInfo(ffmpeg)
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };

        foreach (var arg in new[] { "-v", "error", "-xerror", "-i", path, "-f", "framemd5", "-" })
        {
            info.ArgumentList.Add(arg);
        }

        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEnd();
        process.WaitForExit();

        Assert.True(process.ExitCode == 0, "ffmpeg could not decode the file: " + errors);
        var frames = output.Result.Split('\n').Count(line => line.Length > 0 && !line.StartsWith('#'));
        Assert.True(frames >= minimumFrames, $"Decoded {frames} frames, expected at least {minimumFrames}.");
    }

    private static string? FindFfmpeg()
    {
        var name = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        var candidates = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Append(@"C:\ffmpeg\bin");

        return candidates.Select(dir => Path.Combine(dir, name)).FirstOrDefault(File.Exists);
    }
}
