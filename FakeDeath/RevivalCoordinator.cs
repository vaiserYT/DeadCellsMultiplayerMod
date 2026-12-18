using System.Diagnostics;

namespace DeadCellsMultiplayerMod;

// Main thread only. The victim owns the down id. The helper owns one flask
// reservation until the victim reports who actually revived them.
internal sealed class RevivalCoordinator
{
    internal enum Result { None, Spent, Refund, LateSpent }
    // A lost request must not lock the flask. After a timeout keep only the
    // down identity, never a reference to the player, flask or transport.
    private readonly Dictionary<int, long> _refunded = new();
    private const double HoldSeconds = Core.Constants.GameConstants.ReviveHoldSeconds;
    private const double ReplySeconds = 4;
    private long _holdStart, _holdDownId, _deadline, _pendingDownId;
    internal long LocalDownId { get; private set; }
    internal int Holding { get; private set; }
    internal int Pending { get; private set; }
    internal bool Downed => LocalDownId != 0;
    internal string Phase => Downed ? "Downed" : Pending != 0 ? "Reviving" :
        Holding != 0 ? "Holding" : "Alive";

    internal bool NeedsBody { get; private set; }

    // Standing actors use cy + yr = cy + 1. setPosPixel floors that
    // coordinate into the solid cell below. Include subpixel landing drift.
    internal static double HeadSpawnY(double feetY)
    {
        var floor = Math.Floor(feetY / 24) * 24;
        return feetY - floor <= .5 ? floor - .5 : feetY;
    }

    internal static bool BetweenEntranceAndPile(double entrance, double pile, double gate) =>
        gate > Math.Min(entrance, pile) && gate < Math.Max(entrance, pile);

    internal static bool HeadInReach(double hx, double hy, double x, double y)
    {
        const double radius = Core.Constants.GameConstants.ReviveHomunculusBodyMaxDistancePx;
        var dx = hx - x;
        var dy = hy - y;
        return dx * dx + dy * dy <= radius * radius;
    }

    internal void Down(long now, bool leftBodyBehind = false)
    {
        CancelHold();
        LocalDownId = now;
        NeedsBody = leftBodyBehind;
    }

    internal long StandUp()
    {
        var id = LocalDownId;
        LocalDownId = 0;
        NeedsBody = false;
        return id;
    }

    internal bool CanAccept(long downId) => Downed && !NeedsBody && (downId == 0 || downId == LocalDownId);

    internal bool Hold(int target, long downId, long now)
    {
        if (target <= 0 || Downed || Pending != 0)
            return false;
        if (Holding != target || _holdDownId != downId)
        {
            Holding = target;
            _holdDownId = downId;
            _holdStart = now;
        }
        return now - _holdStart >= (long)(Stopwatch.Frequency * HoldSeconds);
    }

    internal void CancelHold() => Holding = 0;

    internal void Reserve(long now)
    {
        if (Holding == 0 || Pending != 0)
            throw new InvalidOperationException("A revive requires one completed hold.");
        Pending = Holding;
        _pendingDownId = _holdDownId;
        _refunded.Remove(Pending);
        _deadline = now + (long)(Stopwatch.Frequency * ReplySeconds);
        CancelHold();
    }

    internal Result Observe(int target, long downId, bool down, int revivedBy, int helper)
    {
        if (_refunded.TryGetValue(target, out var expired))
        {
            if (down && downId > expired)
                _refunded.Remove(target);
            if (!down && downId == expired)
            {
                _refunded.Remove(target);
                return helper > 0 && revivedBy == helper ? Result.LateSpent : Result.None;
            }
        }
        if (Pending == 0 || target != Pending)
            return Result.None;
        if (downId != _pendingDownId)
            return down && downId > _pendingDownId ? Cancel() : Result.None;
        if (down)
            return Result.None;
        Pending = 0;
        // A legacy peer reports only the transition back to life.
        return downId == 0 || revivedBy == helper ? Result.Spent : Result.Refund;
    }

    internal Result Tick(long now)
    {
        if (Pending == 0 || now < _deadline) return Result.None;
        if (_pendingDownId > 0) _refunded[Pending] = _pendingDownId;
        return Cancel();
    }

    internal void Forget(int target) => _refunded.Remove(target);

    internal Result Reset()
    {
        _refunded.Clear();
        CancelHold();
        return Cancel();
    }

    internal Result Cancel()
    {
        if (Pending == 0) return Result.None;
        Pending = 0;
        return Result.Refund;
    }
}
