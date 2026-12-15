using Serilog;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    internal sealed partial class MobRegistry
    {
        // Full mob-sync quiescence during level transitions: from door activation until the new
        // level's registry commit, NOTHING is applied to mobs and nothing is sent. The v0.8.25
        // crash log showed 3 seconds of move/state application to the old level's 75 mobs between
        // the door activation and the mid-load render fatal - mutating mobs the transition is
        // dismantling, behind a fading screen where none of it is visible anyway.
        private long _syncQuiescedUntilTicks;

        private bool _returningFromPortal;

        internal void QuiesceForLevelTransition(bool returningFromPortal)
        {
            _returningFromPortal = returningFromPortal;
            _syncQuiescedUntilTicks = System.Diagnostics.Stopwatch.GetTimestamp()
                + (long)(System.Diagnostics.Stopwatch.Frequency * 8.0);
            Log.Information("[MobSync] quiesced for level transition");
        }

        internal bool IsSyncQuiescedForTransition()
        {
            if (_syncQuiescedUntilTicks == 0)
                return false;
            if (System.Diagnostics.Stopwatch.GetTimestamp() >= _syncQuiescedUntilTicks)
            {
                _syncQuiescedUntilTicks = 0;
                Log.Information("[MobSync] quiesce window expired (timeout)");
                return false;
            }
            return true;
        }

        private void ClearSyncQuiesceAfterRebuild()
        {
            if (_syncQuiescedUntilTicks == 0)
                return;
            _syncQuiescedUntilTicks = 0;
            Log.Information("[MobSync] resumed after rebuild commit");
        }
    }
}
