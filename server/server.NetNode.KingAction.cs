using System.Globalization;

public sealed partial class NetNode
{
    // A complete visual sample, never a request to run an item or skill on the receiver.
    // Item offsets are relative to the body. Homunculus coordinates are in world pixels.
    internal enum ActionKind { Clear, Pickup, Homunculus, Cinematic, BossCell }
    internal readonly record struct KingAction(long Sequence, string Level, int Branch, ActionKind Kind,
        int X = 0, int Y = 0, int A = 0, int B = 0, int C = 0, int D = 0, string Data = "")
    {
        public const int Parts = 18;
        public const int BytesPerPart = 4;
        public const int LifetimeMs = 1600;

        internal string Line(int owner) => string.Create(CultureInfo.InvariantCulture,
            $"{(Kind == ActionKind.Clear ? "KEND" : "KACT")}|{owner}|{Sequence}|{Level}|{Branch}|{(int)Kind}|{X}|{Y}|{A}|{B}|{C}|{D}|{Data}");

        internal bool Valid()
        {
            if (Sequence <= 0 || Branch < 0 || Level.Length is 0 or > 128 ||
                Level.Contains('|') || Level.Any(char.IsControl)) return false;
            switch (Kind)
            {
                case ActionKind.Clear: return Data.Length == 0;
                case ActionKind.Cinematic:
                    return X is >= -32768 and <= 1048576 && Y is >= -32768 and <= 1048576 &&
                        A is >= -800 and <= 800 && B is >= -800 and <= 800 &&
                        C is >= -100000 and <= 100000 && D is >= 0 and <= 511 &&
                        (Data.Length == 0 || Level == "QueenArena" && Data is "Q0" or "Q1" or "Q2" or "Q3" or "Q4" or "Q5");
                case ActionKind.BossCell:
                case ActionKind.Pickup:
                    return X is >= -4096 and <= 4096 && Y is >= -4096 and <= 4096 &&
                        A is >= -1600 and <= 1600 && B is >= -1600 and <= 1600 &&
                        C is >= -100000 and <= 100000 && D is >= 0 and <= 255 &&
                        Data.Length is > 0 and <= 120 && Data.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '_');
                case ActionKind.Homunculus:
                    Span<byte> buffer = stackalloc byte[Parts * BytesPerPart];
                    return X is >= -32768 and <= 1048576 && Y is >= -32768 and <= 1048576 &&
                        A is >= -128 and <= 128 && B is >= -128 and <= 128 &&
                        C is >= 0 and <= 0xffffff && D is >= 0 and <= 7 &&
                        Data.Length == 96 && Convert.TryFromBase64String(Data, buffer, out int length) &&
                        length == buffer.Length;
                default: return false;
            }
        }

        internal static bool TryRead(string line, out int owner, out KingAction sample)
        {
            owner = 0;
            sample = default;
            if (line.Length > 420) return false;
            var fields = line.Split('|');
            if (fields.Length != 13 || fields[0] is not ("KACT" or "KEND") ||
                !int.TryParse(fields[1], out owner) || owner <= 0 ||
                !long.TryParse(fields[2], out long seq)) return false;
            Span<int> values = stackalloc int[8];
            for (int i = 0; i < values.Length; i++)
                if (!int.TryParse(fields[i+4], CultureInfo.InvariantCulture, out values[i])) return false;
            sample = new(seq, fields[3], values[0], (ActionKind)values[1],
                values[2], values[3], values[4], values[5], values[6], values[7], fields[12]);
            return (fields[0] == "KEND") == (sample.Kind == ActionKind.Clear) && sample.Valid();
        }
    }

    internal void SendKingAction(KingAction sample)
    {
        if (ID > 0 && HasAnyConnection() && sample.Valid()) SendRaw(sample.Line(ID));
    }

    internal readonly record struct ActionFrame(KingAction From, KingAction To, double T, double X, double Y)
    {
        internal double Mix(double a, double b) => a + (b-a)*T;
    }

    // Feed the smoother on arrival, not on the next render tick. A burst of
    // packets between frames then retains the actual timing of the animation.
    internal sealed class ActionTrack
    {
        private readonly DeadCellsMultiplayerMod.Network.RemoteMotionSmoother _motion;

        internal ActionTrack(bool buffered = true)
        {
            _motion = new(buffered);
        }

        private readonly KingAction[] _samples = new KingAction[16];
        private int _next, _count;
        private long _lastAt;
        private KingAction _latest;
        private double _played;
        private long _readAt;

        internal bool Add(KingAction sample, long now)
        {
            if (sample.Sequence <= _latest.Sequence) return false;
            if (sample.Kind != _latest.Kind || sample.Level != _latest.Level || sample.Branch != _latest.Branch ||
                (sample.Kind == ActionKind.Pickup && sample.Data != _latest.Data) ||
                now - _lastAt > KingAction.LifetimeMs)
            {
                _motion.Reset();
                _next = _count = 0;
                _readAt = 0;
            }
            _latest = sample;
            _lastAt = now;
            if (sample.Kind == ActionKind.Clear) return true;
            _samples[_next] = sample;
            _next = (_next+1) % _samples.Length;
            _count = Math.Min(_count+1, _samples.Length);
            _motion.Add(sample.Sequence, now, sample.X, sample.Y);
            return true;
        }

        internal bool BehindQueenScene(int branch, string stage, long now)
        {
            if (_latest.Level != "QueenArena" || _latest.Branch != branch ||
                now - _lastAt > KingAction.LifetimeMs) return false;
            if (stage == "Q5")
                return _latest.Kind == ActionKind.BossCell ||
                       _latest.Kind == ActionKind.Cinematic && _latest.Data == "Q4";
            return _latest.Kind == ActionKind.Cinematic && _latest.Data.Length == 2 &&
                string.CompareOrdinal(_latest.Data, stage) < 0;
        }

        internal ActionFrame Read(string level, int branch, long now)
        {
            if (_count == 0 || _latest.Level != level || _latest.Branch != branch ||
                now - _lastAt > KingAction.LifetimeMs) return default;
            if (!_motion.Buffered) return new(_latest, _latest, 0, _latest.X, _latest.Y);
            // Increasing the buffer to absorb jitter must not rewind a pickup.
            double delay = _motion.OffsetMs + _motion.DelayMs;
            // Don't jump when an early packet lowers the estimated clock offset.
            // Limit extrapolation at the ends of short, fast pickup tweens.
            double elapsed = Math.Max(0, now - _readAt);
            _played = _readAt == 0 || elapsed > 160 ? now - delay :
                Math.Clamp(now - delay, _played + elapsed*.75, _played + elapsed*1.25);
            _played = Math.Min(_played, _latest.Sequence + 10);
            _readAt = now;
            if (!_motion.TryGet(_played + delay, out var x, out var y)) return default;
            var after = _latest;
            for (int i = 2; i <= _count && _played < after.Sequence; i++)
            {
                var before = _samples[(_next + _samples.Length - i) % _samples.Length];
                if (before.Sequence <= _played)
                {
                    var t = (_played - before.Sequence) / (after.Sequence - before.Sequence);
                    return new(before, after, t, x, y);
                }
                after = before;
            }
            return new(after, after, 0, x, y);
        }
    }

    internal bool WaitingForQueenScene(int branch, string stage, long now)
    {
        lock (_sync)
        {
            foreach (var player in _remotes.Values)
                if (player.Actions?.BehindQueenScene(branch, stage, now) == true) return true;
        }
        return false;
    }

    internal ActionFrame GetKingAction(int owner, string level, int branch, long now)
    {
        lock (_sync)
        {
            if (_remotes.TryGetValue(owner, out var state) && state.HasPosition && state.Actions != null)
                return state.Actions.Read(level, branch, now);
        }
        return default;
    }
}
