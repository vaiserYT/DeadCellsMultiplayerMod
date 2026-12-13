using dc;
using dc.en;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    internal sealed partial class MobAi
    {
        private readonly MobSyncSession session;
        private object Sync => session.Sync;

        internal MobAi(MobSyncSession session) => this.session = session;

        private readonly Dictionary<Mob, Entity?> clientCachedAttackTargetByMob = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<Mob, int> hostLastSentContactTargetUserIdByMob = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<Mob, string> clientQueuedOldSkillMarkers = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<Mob, double> clientNetworkAttackStartFrame = new(ReferenceEqualityComparer.Instance);
        private readonly List<Entity> hostDetectedTargets = new();
        private readonly List<Entity> _clientDetectedTargetsScratch = new();
        private readonly List<PendingClientBossAttack> clientPendingBossAttacks = new();
        private readonly List<ResolvedClientBossAttack> _resolvedClientBossAttacksScratch = new();
        private int forceExactNemesisTargetDepth;
        private int clientNetworkQueuedAttackDepth;
        private Mob? clientNetworkQueuedAttackMob;
        private int clientNetworkAttackReplayDepth;
        private Mob? clientNetworkAttackReplayMob;
        private readonly HashSet<Mob> clientActiveNetworkAttackMobs = new(ReferenceEqualityComparer.Instance);

        // Direct boss skill callbacks are allowed only while an attack packet or an accepted host
        // boss animation has opened this presentation lease. Guarded by Sync.
        private readonly HashSet<Mob> clientBossSkillCallbackLeaseMobs = new(ReferenceEqualityComparer.Instance);

        private readonly HashSet<Mob> clientAiLockedMobs = new(ReferenceEqualityComparer.Instance);

        private readonly struct PendingClientBossAttack
        {
            public readonly NetNode.MobAttack Attack;
            public readonly double ExpiresAtFrame;

            public PendingClientBossAttack(NetNode.MobAttack attack, double expiresAtFrame)
            {
                Attack = attack;
                ExpiresAtFrame = expiresAtFrame;
            }
        }

        private readonly struct ResolvedClientBossAttack
        {
            public readonly Mob Mob;
            public readonly NetNode.MobAttack Attack;

            public ResolvedClientBossAttack(Mob mob, NetNode.MobAttack attack)
            {
                Mob = mob;
                Attack = attack;
            }
        }

        private readonly struct ClientMobAttackIntent
        {
            public readonly string SkillId;
            public readonly bool RequiresTargetInArea;
            public readonly int? Data;
            public readonly int TargetUserId;
            public readonly int AttackDir;

            public ClientMobAttackIntent(string skillId, bool requiresTargetInArea, int? data, int targetUserId, int attackDir)
            {
                SkillId = skillId ?? string.Empty;
                RequiresTargetInArea = requiresTargetInArea;
                Data = data;
                TargetUserId = targetUserId;
                AttackDir = attackDir;
            }
        }

        internal void ResetLevelLocked()
        {
            activity.Clear();
            positionFeedMobs.Clear();
            ClearHostMobStallRecoveryLocked();
            ResetPlayerCombatStateRepairLocked();
            clientCachedAttackTargetByMob.Clear();
            clientQueuedOldSkillMarkers.Clear();
            hostLastSentContactTargetUserIdByMob.Clear();
            clientActiveNetworkAttackMobs.Clear();
            clientBossSkillCallbackLeaseMobs.Clear();
            clientNetworkAttackStartFrame.Clear();
            clientAiLockedMobs.Clear();
            _clientLastFedPositionBySyncId.Clear();
            hostDetectedTargets.Clear();
            _clientDetectedTargetsScratch.Clear();
            clientPendingBossAttacks.Clear();
            _resolvedClientBossAttacksScratch.Clear();
            clientNetworkQueuedAttackDepth = 0;
            clientNetworkQueuedAttackMob = null;
            clientNetworkAttackReplayDepth = 0;
            clientNetworkAttackReplayMob = null;
            forceExactNemesisTargetDepth = 0;
            _hostRemoteActivationMobs.Clear();
            _hostRemoteActivationPlayers.Clear();
            _hostRemoteActivationCursor = 0;
        }

        internal void ForgetMobLocked(Mob mob)
        {
            clientCachedAttackTargetByMob.Remove(mob);
            clientQueuedOldSkillMarkers.Remove(mob);
            hostLastSentContactTargetUserIdByMob.Remove(mob);
            clientActiveNetworkAttackMobs.Remove(mob);
            clientBossSkillCallbackLeaseMobs.Remove(mob);
            clientNetworkAttackStartFrame.Remove(mob);
            clientAiLockedMobs.Remove(mob);
        }

        internal void ForgetIdLocked(int syncId)
        {
            activity.Forget(syncId);
            RemoveHostMobStallRecoveryLocked(syncId);
            _clientLastFedPositionBySyncId.Remove(syncId);
        }

        private readonly List<Mob> positionFeedMobs = new();
        internal bool HostAbsent => _clientHostAbsent;
        internal bool HostInOtherLevel => _clientHostInOtherMainLevel;
        internal int PendingBossAttackCount => clientPendingBossAttacks.Count;
        internal int PoisonedReplayCount => _poisonedOldSkillReplays.Count;
        internal bool TracksAiLock(Mob mob) => clientAiLockedMobs.Contains(mob);
        internal void NextFrameLocked() => activity.NextFrame();
    }
}
