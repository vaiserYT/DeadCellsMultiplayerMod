using dc.en;
using DeadCellsMultiplayerMod.Mobs.Bosses;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    internal sealed partial class MobRegistry
    {
        internal Mob? ResolveMobBySyncIdLocked(int mobIndex)
        {
            var mob = ResolveTrackedMobBySyncIdLocked(mobIndex);
            if (mob == null || !IsSyncMob(mob))
            {
                if (mob == null)
                    LogFocusSyncLifecycleLocked(mobIndex, "HIT_RESOLVE", "tracked_null");
                else
                    LogFocusSyncLifecycleLocked(mobIndex, "HIT_RESOLVE", "not_sync_mob");
                return null;
            }

            try
            {
                if (mob.destroyed || mob._level == null)
                {
                    _trackedMobValidationPending = true;
                    LogFocusSyncLifecycleLocked(
                        mobIndex,
                        "HIT_RESOLVE",
                        mob.destroyed ? "mapped_but_destroyed" : "mapped_but_level_null");
                    return null;
                }

                if (!DoesLevelMatchCurrentIdentityLocked(mob._level))
                {
                    _trackedMobValidationPending = true;
                    LogFocusSyncLifecycleLocked(mobIndex, "HIT_RESOLVE", "mapped_but_level_mismatch");
                    return null;
                }
            }
            catch
            {
                _trackedMobValidationPending = true;
                LogFocusSyncLifecycleLocked(mobIndex, "HIT_RESOLVE", "mapped_but_threw");
                return null;
            }

            return mob;
        }

        /// <summary>Scale mob HP for multiplayer: +0.5 per player for regular mobs, +2 per player for bosses.</summary>
        private void ScaleMobHpForMultiplayer(Mob mob)
        {
            BossHpScaling.ScaleForMultiplayer(mob);
        }

        /// <summary>
        /// True while any tracked, non-destroyed boss encounter combatant is still alive in the
        /// current level. Unlike a level-id check this goes false the moment the fight is actually
        /// over, and it covers Boss Rush duo clones that can outlive the primary Level.boss.
        /// Cached for 250ms — callers poll it per frame from door/interaction code.
        /// </summary>
        internal bool HasLivingTrackedBoss()
        {
            var now = System.Environment.TickCount64;
            if (_livingTrackedBossCacheTickMs != 0 && now - _livingTrackedBossCacheTickMs < 250)
                return _livingTrackedBossCacheValue;

            var alive = false;
            lock (Sync)
            {
                for (var i = 0; i < trackedMobs.Count; i++)
                {
                    var mob = trackedMobs[i];
                    if (mob == null)
                        continue;
                    try
                    {
                        if (mob.destroyed || mob.life <= 0)
                            continue;
                        if (Bosses.BossSyncHelpers.IsBossMob(mob))
                        {
                            alive = true;
                            break;
                        }
                    }
                    catch
                    {
                    }
                }
            }

            _livingTrackedBossCacheValue = alive;
            _livingTrackedBossCacheTickMs = now;
            return alive;
        }

        private long _livingTrackedBossCacheTickMs;

        private bool _livingTrackedBossCacheValue;
    }
}
