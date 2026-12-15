using dc.en;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using static DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobSyncPrimitives;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    internal sealed partial class MobLifecycle
    {
        private void MarkSuppressedClientMobDie(Mob? mob)
        {
            if (mob == null)
                return;

            lock (Sync)
            {
                clientPendingSuppressedMobDies.Add(mob);
            }
        }

        private bool WasClientMobDeathSuppressed(Mob? mob)
        {
            if (mob == null)
                return false;

            lock (Sync)
            {
                return clientPendingSuppressedMobDies.Contains(mob) ||
                       clientPendingSuppressedBossDies.Contains(mob);
            }
        }

        private int GetClientAuthoritativeLifeFallback(Mob? mob, int fallbackLife)
        {
            var recovered = System.Math.Max(1, fallbackLife);
            if (mob == null)
                return recovered;

            lock (Sync)
            {
                if (session.Replication.TryGetTargetLocked(mob, out var target) && target.Life > 0)
                    recovered = System.Math.Max(recovered, target.Life);
            }

            return recovered;
        }

        private void TryRecoverSuppressedClientMobDie(Mob? mob, int fallbackLife)
        {
            if (mob == null)
                return;

            bool hadSuppressedDie;
            lock (Sync)
            {
                hadSuppressedDie = clientPendingSuppressedMobDies.Remove(mob);
            }

            if (!hadSuppressedDie)
                return;

            try
            {
                if (!mob.destroyed && mob.life <= 0)
                    mob.life = GetClientAuthoritativeLifeFallback(mob, fallbackLife);
            }
            catch
            {
            }

            // Restore the older native handoff after a locally suppressed lethal callback. The
            // regular client authority update will relock the replica when no native attack/phase
            // callback remains active.
            session.Ai.TryUnlockClientMobAiAuthority(mob);
        }

        private bool ShouldSuppressClientBossDie(Mob? mob)
        {
            if (mob == null || !BossSyncHelpers.IsBossMob(mob))
                return false;

            var net = LobbySession.NetRef;
            if (!IsClient(net))
                return false;
            if (!session.Registry.IsSyncMob(mob))
                return false;

            return System.Threading.Volatile.Read(ref authoritativeClientBossDieDepth) <= 0;
        }

        private void MarkSuppressedClientBossDie(Mob? mob)
        {
            if (mob == null)
                return;

            lock (Sync)
            {
                clientPendingSuppressedBossDies.Add(mob);
            }
        }

        private void ClearSuppressedClientBossDie(Mob? mob)
        {
            if (mob == null)
                return;

            lock (Sync)
            {
                clientPendingSuppressedBossDies.Remove(mob);
            }
        }

        private void TryRecoverSuppressedClientBossDie(Mob? mob, int fallbackLife)
        {
            if (mob == null || mob.destroyed)
                return;

            var net = LobbySession.NetRef;
            if (!IsClient(net))
            {
                ClearSuppressedClientBossDie(mob);
                return;
            }

            bool hadSuppressedDie;
            lock (Sync)
            {
                hadSuppressedDie = clientPendingSuppressedBossDies.Remove(mob);
            }

            if (!hadSuppressedDie)
                return;

            try
            {
                if (mob.life <= 0)
                    mob.life = System.Math.Max(1, fallbackLife);
            }
            catch
            {
            }
        }

        private void RunWithAuthoritativeClientMobDie(Mob? mob, Action action)
        {
            if (action == null)
                return;

            var net = LobbySession.NetRef;
            if (!IsClient(net) || mob == null || !session.Registry.IsSyncMob(mob))
            {
                action();
                return;
            }

            var isBoss = BossSyncHelpers.IsBossMob(mob);
            authoritativeClientMobDieDepth++;
            if (isBoss)
                authoritativeClientBossDieDepth++;
            try
            {
                action();
            }
            finally
            {
                if (isBoss)
                    authoritativeClientBossDieDepth--;
                authoritativeClientMobDieDepth--;
            }
        }
    }
}
