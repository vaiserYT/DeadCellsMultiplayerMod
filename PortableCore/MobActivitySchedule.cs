using System.Collections.Generic;

namespace DeadCellsMultiplayerMod.PortableCore;

/// <summary>Per-level cadence for background AI checks and remote wake-up keyframes.</summary>
/// <remarks>Owned by MobSync under its registry lock. Only positive host IDs enter this schedule.</remarks>
internal sealed class MobActivitySchedule
{
    internal const int ReviewInterval = 8;
    private readonly Dictionary<int, uint> lastWake = new();
    private uint frame;

    internal void NextFrame() => frame = unchecked(frame + 1);

    // Spread sleeping enemies across updates. Even if ftime is fractional or skips ticks,
    // each id gets a full check once per interval of game updates.
    internal bool ReviewDue(int id) =>
        id <= 0 || (unchecked((uint)id + frame) % ReviewInterval) == 0;

    // Vanilla may cull a remote-only mob again on every update. It still needs promotion
    // each time, but only the transition needs a forced snapshot. Normal deltas and
    // reliable keyframes continue independently. A skipped scan errs on the safe side.
    internal bool BeginWake(int id, uint scanInterval = 1)
    {
        if (id <= 0) return false;
        bool first = !lastWake.TryGetValue(id, out uint previous) || unchecked(frame - previous) > scanInterval;
        lastWake[id] = frame;
        return first;
    }

    internal void Forget(int id) => lastWake.Remove(id);

    internal void Clear()
    {
        lastWake.Clear();
        frame = 0;
    }
}
