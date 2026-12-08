using System;

namespace DeadCellsMultiplayerMod.Network;

/// <summary>
/// Plays a remote player's positions back smoothly: a small adaptive jitter buffer with
/// interpolation, sampled every rendered frame.
/// </summary>
/// <remarks>
/// <para>
/// Before this the teammate was placed on the newest packet the moment it arrived. Packets do not
/// arrive evenly - Steam delivers in bursts, the receive loop polls on a timer, and the internet
/// adds jitter and loss - so the teammate froze for a few frames and then jumped (measured on a
/// 70 ms / +-30 ms / 3 % loss link: 18 pauses over 40 ms in 9 s, two snaps).
/// </para>
/// <para>
/// Each position carries the sender's clock. The receiver learns the offset between the two
/// clocks from the least-delayed recent packet, then shows the teammate where they were
/// <c>delay</c> ms ago, interpolating between the two samples around that moment. The delay
/// follows the measured jitter (95th percentile of packet lateness plus one send interval), so
/// a clean connection costs only a couple of frames and a bad one is still smooth. If the buffer
/// runs dry the last motion is extended for at most <see cref="MaxExtrapolationMs"/>.
/// Positions from a peer that sends no clock fall back to the arrival time, which still removes
/// the frame-to-frame freeze/jump pattern.
/// </para>
/// Pure logic with caller-supplied times, so it can be unit tested. Not thread safe; the owner
/// locks.
/// </remarks>
public sealed class RemoteMotionSmoother
{
    private const int Capacity = 512;
    private const double WindowMs = 3000;
    internal const double MinDelayMs = 12;
    internal const double MaxDelayMs = 160;
    internal const double MaxExtrapolationMs = 50;

    /// <summary>A step this large between two packets is a teleport (door, revive, level), not motion.</summary>
    internal const double SnapDistancePx = 160;

    private readonly struct Sample
    {
        public readonly double SenderMs;
        public readonly double LocalMs;
        public readonly double X;
        public readonly double Y;
        public readonly bool Snap;

        public Sample(double senderMs, double localMs, double x, double y, bool snap)
        {
            SenderMs = senderMs;
            LocalMs = localMs;
            X = x;
            Y = y;
            Snap = snap;
        }
    }

    private readonly Sample[] _ring = new Sample[Capacity];
    private readonly double[] _scratch = new double[Capacity];
    private int _start;
    private int _count;
    private double _offsetMs;
    private double _delayMs = 40;
    private bool _hasDelay;
    private int _addsSinceDelayUpdate;

    public int Count => _count;
    public double DelayMs => _delayMs;
    public double OffsetMs => _offsetMs;

    public void Reset()
    {
        _start = 0;
        _count = 0;
        _hasDelay = false;
        _delayMs = 40;
        _addsSinceDelayUpdate = 0;
    }

    /// <param name="senderMs">The sender's clock in ms, or NaN when the peer sends none.</param>
    /// <param name="localMs">This machine's clock in ms when the packet arrived.</param>
    public void Add(double senderMs, double localMs, double x, double y)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(localMs))
            return;
        if (!double.IsFinite(senderMs))
            senderMs = localMs;

        var snap = false;
        if (_count > 0)
        {
            var last = At(_count - 1);
            if (senderMs <= last.SenderMs)
                return; // reordered or duplicate; the newer one already won

            // A clock jump means a new session/process on the sender side: start over.
            if (senderMs - last.SenderMs > 10_000 || localMs - last.LocalMs > 10_000)
            {
                Reset();
            }
            else
            {
                var dx = x - last.X;
                var dy = y - last.Y;
                snap = dx * dx + dy * dy > SnapDistancePx * SnapDistancePx;
            }
        }

        if (_count == Capacity)
        {
            _start = (_start + 1) % Capacity;
            _count--;
        }
        _ring[(_start + _count) % Capacity] = new Sample(senderMs, localMs, x, y, snap);
        _count++;

        // Forget samples older than the window (keep at least two to interpolate).
        while (_count > 2 && localMs - At(0).LocalMs > WindowMs)
        {
            _start = (_start + 1) % Capacity;
            _count--;
        }

        UpdateClockAndDelay();
    }

    /// <summary>Where to draw the remote player at <paramref name="localNowMs"/>.</summary>
    public bool TryGet(double localNowMs, out double x, out double y)
    {
        x = 0;
        y = 0;
        if (_count == 0)
            return false;

        var play = localNowMs - _offsetMs - _delayMs; // in the sender's clock

        var newest = At(_count - 1);
        if (play >= newest.SenderMs)
        {
            x = newest.X;
            y = newest.Y;
            if (_count >= 2)
            {
                var prev = At(_count - 2);
                var span = newest.SenderMs - prev.SenderMs;
                if (!newest.Snap && span > 0.5 && span < 100)
                {
                    var ahead = Math.Min(play - newest.SenderMs, MaxExtrapolationMs);
                    x += (newest.X - prev.X) / span * ahead;
                    y += (newest.Y - prev.Y) / span * ahead;
                }
            }
            return true;
        }

        var oldest = At(0);
        if (play <= oldest.SenderMs)
        {
            x = oldest.X;
            y = oldest.Y;
            return true;
        }

        // Newest sample at or before the playback point (searching from the newest end).
        var i = _count - 2;
        while (i > 0 && At(i).SenderMs > play)
            i--;

        var a = At(i);
        var b = At(i + 1);
        if (b.Snap)
        {
            // Hold until the teleport is reached, then jump; never sweep across the map.
            x = a.X;
            y = a.Y;
            return true;
        }

        var t = (play - a.SenderMs) / (b.SenderMs - a.SenderMs);
        t = Math.Clamp(t, 0, 1);
        x = a.X + (b.X - a.X) * t;
        y = a.Y + (b.Y - a.Y) * t;
        return true;
    }

    private Sample At(int index) => _ring[(_start + index) % Capacity];

    private void UpdateClockAndDelay()
    {
        // Clock offset = local - sender of the least-delayed packet in the window. It only gets
        // smaller from new data, and grows back as old minima leave the window (clock drift,
        // route changes).
        var offset = double.MaxValue;
        for (var i = 0; i < _count; i++)
        {
            var s = At(i);
            offset = Math.Min(offset, s.LocalMs - s.SenderMs);
        }
        _offsetMs = offset;

        if (_count < 8)
        {
            if (!_hasDelay)
                _delayMs = 40;
            return;
        }

        // The jitter statistics change slowly; refreshing them every few packets is plenty.
        if (_hasDelay && ++_addsSinceDelayUpdate < 8)
            return;
        _addsSinceDelayUpdate = 0;

        // Lateness of each packet beyond the best one, and the typical send interval.
        var n = 0;
        for (var i = 0; i < _count; i++)
        {
            var s = At(i);
            _scratch[n++] = s.LocalMs - s.SenderMs - offset;
        }
        Array.Sort(_scratch, 0, n);
        var p95 = _scratch[Math.Min(n - 1, (int)(n * 0.95))];

        n = 0;
        for (var i = 1; i < _count; i++)
        {
            var gap = At(i).SenderMs - At(i - 1).SenderMs;
            if (gap > 0 && gap < 250)
                _scratch[n++] = gap;
        }
        var interval = 16.7;
        if (n > 0)
        {
            Array.Sort(_scratch, 0, n);
            interval = _scratch[n / 2];
        }

        var target = Math.Clamp(p95 + interval + 4, MinDelayMs, MaxDelayMs);
        if (!_hasDelay)
        {
            _delayMs = target;
            _hasDelay = true;
        }
        else
        {
            // Grow fast when the link gets worse (avoid running dry), shrink slowly when it
            // improves (each shrink makes the teammate move a little faster for a moment).
            var rate = target > _delayMs ? 0.25 : 0.01;
            _delayMs += (target - _delayMs) * rate;
        }
    }
}
