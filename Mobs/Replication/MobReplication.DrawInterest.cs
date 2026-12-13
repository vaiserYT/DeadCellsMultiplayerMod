using dc.en;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    internal sealed partial class MobReplication
    {
        internal void ConsumeIncomingMobDraws(NetNode net)
        {
            if (!net.TryConsumeMobDraws(out var draws))
                return;

            try
            {
                MobSyncTrace.LogRecvDraws("clientDrawsFromClient", draws);
                if (session.Registry.IsSyncQuiescedForTransition())
                    return;
                ApplyIncomingMobDraws(draws);
            }
            finally
            {
                NetNode.ReleaseConsumedList(draws);
            }
        }

        private void ApplyIncomingMobDraws(IReadOnlyList<NetNode.MobDraw> draws)
        {
            if (draws == null || draws.Count == 0)
                return;

            var rejectedGeneration = 0;
            var rejectedCount = 0;
            lock (Sync)
            {
                session.Registry.PruneInvalidTrackedMobsLocked();
                for (int i = 0; i < draws.Count; i++)
                {
                    var draw = draws[i];
                    if (!session.Registry.ShouldAcceptPacketGenerationLocked(draw.Generation, ref rejectedCount, ref rejectedGeneration))
                        continue;

                    var mob = session.Registry.ResolveTrackedMobBySyncIdLocked(draw.MobIndex);
                    if (mob == null)
                        continue;

                    if (!session.Registry.IsSyncMob(mob))
                        continue;

                    TryApplyHostDrawRequestLocked(mob, draw);
                }
            }

            session.Registry.LogRejectedPacketGeneration("clientDrawOnHost", rejectedCount, rejectedGeneration);
        }

        private void TryApplyHostDrawRequestLocked(Mob mob, NetNode.MobDraw draw)
        {
            if (mob == null)
                return;

            if (session.Registry.TryGetMobSyncId(mob, out var drawSyncId) && drawSyncId >= 0)
            {
                SetHostClientInterestLocked(drawSyncId, draw.UserId, !draw.IsOutOfGame);
                if (!draw.IsOutOfGame)
                {
                    EnqueueHostMobDirtyLocked(drawSyncId, HostMobDirtyFlags.State | HostMobDirtyFlags.ForceState);
                    if (draw.IsOnScreen)
                        session.Lifecycle.TryWakeMobForForcedSimulation(mob);
                }
            }
        }
    }
}
