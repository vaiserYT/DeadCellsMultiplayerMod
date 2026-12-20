using dc;
using dc.en;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using static DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobSyncPrimitives;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    internal sealed partial class MobAi
    {
        private void TrySendHostMobAttack(Mob mob, string skillId, bool requiresTargetInArea, int? data, Entity? explicitTarget = null)
        {
            if (mob == null || string.IsNullOrWhiteSpace(skillId))
                return;

            var net = LobbySession.NetRef;
            if (!IsHost(net))
                return;

            if (!session.Registry.IsSyncMob(mob))
                return;

            if (!session.Registry.TryGetMobSyncId(mob, out var mobSyncId))
                return;
            if (!session.Registry.TryGetCurrentLevelIdentityToken(out var identityToken))
                return;

            var targetEntity = ResolveMobAttackTargetEntity(mob, explicitTarget);

            var targetUserId = ResolveHostTargetUserId(targetEntity, net!.id);

            var x = GetWorldX(mob);
            var y = GetWorldY(mob);
            var dir = NormalizeDir(mob.dir);
            var encodedSkill = Uri.EscapeDataString(GiantArenaSync.WithPattern(mob, skillId));
            var reqTarget = requiresTargetInArea ? 1 : 0;
            var dataVal = data ?? 0;
            // Phase 3: per-boss monotonic attack sequence (0 for non-bosses) so the client can drop
            // replayed / out-of-order boss attacks deterministically via a high-water mark.
            var attackSeq = session.Registry.NextHostBossAttackSeq(mob);
            var attackEvent = $"attack|{encodedSkill}|0|0|{reqTarget}|{dataVal}|{targetUserId}|{dir}|{attackSeq}";
            if (mob is dc.en.mob.boss.MamaTick tick && TryCaptureTickCharge(tick, skillId, out var cue))
                attackEvent += "|" + cue;
            var mobType = BuildMobStateTypeSignature(mob);
            var update = new NetNode.MobEventUpdate(mobSyncId, x, y, dir, session.Replication.SingleEvent(attackEvent), mobType, identityToken);
            MobSyncTrace.LogSendMobEvents(MobSyncNetRoleForTrace(net), session.Replication.SingleUpdate(update));
            net.SendMobEvents(session.Replication.SingleUpdate(update));
            Tools.GameTrace.Event("mob", "host sent attack syncId={SyncId} skill={Skill} targetUser={TargetUser} seq={Seq}",
                mobSyncId, skillId, targetUserId, attackSeq);

            // For bosses, force a state sync immediately after attack to sync spawned entities
            if (BossSyncHelpers.IsBossMob(mob))
            {
                lock (Sync)
                {
                    session.Replication.EnqueueHostMobDirtyLocked(mobSyncId, MobReplication.HostMobDirtyFlags.State | MobReplication.HostMobDirtyFlags.ForceState);
                }
            }
        }

        private bool ShouldSendHostContactPacket(Mob mob, Entity? target)
        {
            if (mob == null)
                return false;

            var userId = ResolveHostTargetUserId(target ?? ResolveCurrentHostPlayerCombatTarget(mob), LobbySession.NetRef?.id ?? 0);
            if (userId <= 0)
                return false;

            lock (Sync)
            {
                if (hostLastSentContactTargetUserIdByMob.TryGetValue(mob, out var lastTargetUserId) &&
                    lastTargetUserId == userId)
                    return false;

                hostLastSentContactTargetUserIdByMob[mob] = userId;
                return true;
            }
        }
    }
}
