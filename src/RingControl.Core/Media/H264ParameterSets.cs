namespace RingControl.Core.Media;

/// <summary>
/// Remembers the latest SPS/PPS of an H.264 RTP stream, so a recording that starts in the
/// middle of the stream can still write a valid header.
/// </summary>
public sealed class H264ParameterSets
{
    private readonly object _sync = new();
    private byte[]? _sps;
    private byte[]? _pps;

    public (byte[]? Sps, byte[]? Pps) Current
    {
        get
        {
            lock (_sync)
            {
                return (_sps, _pps);
            }
        }
    }

    public void Reset()
    {
        lock (_sync)
        {
            _sps = null;
            _pps = null;
        }
    }

    public void Observe(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 1)
        {
            return;
        }

        if ((payload[0] & 0x1F) != 24)
        {
            Keep(payload);
            return;
        }

        // STAP-A: several NAL units in one packet.
        var index = 1;
        while (index + 2 <= payload.Length)
        {
            var length = (payload[index] << 8) | payload[index + 1];
            index += 2;
            if (length <= 0 || index + length > payload.Length)
            {
                return;
            }

            Keep(payload.Slice(index, length));
            index += length;
        }
    }

    private void Keep(ReadOnlySpan<byte> nal)
    {
        var type = nal[0] & 0x1F;
        if (type is not (7 or 8))
        {
            return;
        }

        lock (_sync)
        {
            if (type == 7)
            {
                _sps = nal.ToArray();
            }
            else
            {
                _pps = nal.ToArray();
            }
        }
    }
}
