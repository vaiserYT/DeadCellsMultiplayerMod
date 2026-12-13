using dc.en;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using DeadCellsMultiplayerMod.PortableCore;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    internal sealed partial class MobAi
    {
        private readonly MobActivitySchedule activity = new();

        // Only defer repeated AI maintenance. Registry, damage, death, interest, movement,
        // remote activation and incoming attack processing keep their normal cadence.
        internal bool CanDeferDormantAi(Mob mob, bool client)
        {
            if (client && _clientHostAbsent)
                return false;

            try
            {
                if (!mob.isOutOfGame || mob.isOnScreen || mob.onScreenRecent > 0 ||
                    BossSyncHelpers.IsBossMob(mob) || mob.aTarget != null || mob.nemesisTarget != null)
                    return false;

                lock (Sync)
                {
                    if (!session.Registry.TryGetMappedIdLocked(mob, out int id) || activity.ReviewDue(id))
                        return false;

                    if (client)
                    {
                        // Never delay acquiring the initial lock, replaying an attack, or
                        // following a target that just arrived from the host.
                        return clientAiLockedMobs.Contains(mob) &&
                               !clientActiveNetworkAttackMobs.Contains(mob) &&
                               !clientCachedAttackTargetByMob.ContainsKey(mob) &&
                               mob.queuedSkill == null && mob.queuedOldSkill?.a == null;
                    }

                    return !hostLastSentContactTargetUserIdByMob.ContainsKey(mob) &&
                           !session.Replication.IsMobClientVisibleForSync(id);
                }
            }
            catch
            {
                // A partially constructed proxy must still go through normal validation.
                return false;
            }
        }
    }
}
