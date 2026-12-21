namespace RingControl.Core.Live;

/// <summary>
/// Puts RTP packets back in sequence order before they are depacketised. UDP may reorder,
/// duplicate or drop packets; feeding those straight into an H.264 depacketiser splices
/// unrelated fragments together and corrupts the recording.
///
/// Packets that arrive in order are delivered immediately. After a gap, later packets are
/// held for a short time in case the missing one is just late; then the gap is reported.
/// </summary>
public sealed class RtpReorderBuffer
{
    private const int MaxHeldPackets = 64;
    private const uint MaxHeldTicks = 90000 / 4; // 250 ms of video
    private const int ResyncDistance = 3000;

    private readonly object _sync = new();
    private readonly Dictionary<ushort, (byte[] Payload, uint Timestamp)> _held = new();
    private readonly Action<byte[], uint> _deliver;
    private readonly Action _lost;

    private bool _started;
    private ushort _expected;
    private uint _ssrc;

    public RtpReorderBuffer(Action<byte[], uint> deliver, Action lost)
    {
        _deliver = deliver;
        _lost = lost;
    }

    public void Push(uint ssrc, ushort sequence, uint timestamp, byte[] payload)
    {
        lock (_sync)
        {
            if (!_started)
            {
                _started = true;
                _ssrc = ssrc;
                _expected = sequence;
            }

            var distance = (short)(sequence - _expected);

            if (ssrc != _ssrc || distance is > ResyncDistance or < -ResyncDistance)
            {
                // The sender restarted the stream: whatever was held belongs to the old one.
                _held.Clear();
                _ssrc = ssrc;
                _expected = sequence;
                distance = 0;
                _lost();
            }

            if (distance < 0)
            {
                // Duplicate, or so late that its place was already given up.
                return;
            }

            if (distance > 0)
            {
                _held.TryAdd(sequence, (payload, timestamp));

                if (ShouldGiveUp(timestamp))
                {
                    SkipGap();
                }

                return;
            }

            _expected++;
            _deliver(payload, timestamp);
            Drain();
        }
    }

    private bool ShouldGiveUp(uint newestTimestamp)
    {
        if (_held.Count > MaxHeldPackets)
        {
            return true;
        }

        var first = _held[NearestHeld()];
        return (int)(newestTimestamp - first.Timestamp) > MaxHeldTicks;
    }

    private void SkipGap()
    {
        _expected = NearestHeld();
        _lost();
        Drain();
    }

    private ushort NearestHeld() => _held.Keys.MinBy(key => (ushort)(key - _expected));

    private void Drain()
    {
        while (_held.Remove(_expected, out var packet))
        {
            _expected++;
            _deliver(packet.Payload, packet.Timestamp);
        }
    }
}
