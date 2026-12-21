using RingControl.Core.Live;

namespace RingControl.Core.Tests;

public class RtpReorderBufferTests
{
    private readonly List<int> _delivered = new();
    private int _losses;

    private RtpReorderBuffer Create() => new(
        (payload, _) => _delivered.Add(payload[0] | (payload[1] << 8)),
        () => _losses++);

    private static byte[] Payload(int sequence) => new[] { (byte)sequence, (byte)(sequence >> 8) };

    private static void Push(RtpReorderBuffer buffer, int sequence, uint ssrc = 1)
        => buffer.Push(ssrc, (ushort)sequence, (uint)(sequence * 3000), Payload(sequence & 0xFFFF));

    [Fact]
    public void Delivers_in_order_packets_immediately()
    {
        var buffer = Create();
        for (var i = 100; i < 110; i++)
        {
            Push(buffer, i);
        }

        Assert.Equal(Enumerable.Range(100, 10), _delivered);
        Assert.Equal(0, _losses);
    }

    [Fact]
    public void Reorders_packets_that_arrive_out_of_order()
    {
        var buffer = Create();
        foreach (var sequence in new[] { 1, 3, 2, 5, 4, 6 })
        {
            Push(buffer, sequence);
        }

        Assert.Equal(new[] { 1, 2, 3, 4, 5, 6 }, _delivered);
        Assert.Equal(0, _losses);
    }

    [Fact]
    public void Drops_duplicates_and_late_packets()
    {
        var buffer = Create();
        foreach (var sequence in new[] { 1, 2, 2, 3, 1, 4 })
        {
            Push(buffer, sequence);
        }

        Assert.Equal(new[] { 1, 2, 3, 4 }, _delivered);
    }

    [Fact]
    public void Handles_sequence_wraparound()
    {
        var buffer = Create();
        foreach (var sequence in new[] { 65534, 65535, 1, 0, 2 })
        {
            Push(buffer, sequence);
        }

        Assert.Equal(new[] { 65534, 65535, 0, 1, 2 }, _delivered);
        Assert.Equal(0, _losses);
    }

    [Fact]
    public void Skips_a_lost_packet_and_reports_it()
    {
        var buffer = Create();
        Push(buffer, 1);

        // Packet 2 never arrives; once enough later packets are buffered the gap is skipped.
        for (var i = 3; i < 200; i++)
        {
            Push(buffer, i);
        }

        Assert.Equal(1, _delivered[0]);
        Assert.Equal(3, _delivered[1]);
        Assert.DoesNotContain(2, _delivered);
        Assert.True(_losses >= 1);
        Assert.Equal(_delivered.OrderBy(x => x), _delivered);
    }

    [Fact]
    public void Resynchronises_when_the_camera_restarts_the_stream()
    {
        var buffer = Create();
        Push(buffer, 10);
        Push(buffer, 11);
        Push(buffer, 5000, ssrc: 2);
        Push(buffer, 5001, ssrc: 2);

        Assert.Equal(new[] { 10, 11, 5000, 5001 }, _delivered);
    }
}
