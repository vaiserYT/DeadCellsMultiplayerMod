using dc.en;
using static DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobSyncConstants;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    internal sealed partial class MobAi
    {
        internal void ConsumeIncomingHostMobAttacks(NetNode net)
        {
            // Quiesce check before dequeue so reliable attack events survive a level transition
            // instead of being drained and discarded (invisible attacks after doors).
            if (session.Registry.IsSyncQuiescedForTransition())
                return;

            if (!net.TryConsumeMobAttacks(out var attacks))
                return;

            try
            {
                MobSyncTrace.LogRecvAttacks("hostAttacksFromHost", attacks);
                ApplyIncomingHostMobAttacks(attacks);
            }
            finally
            {
                NetNode.ReleaseConsumedList(attacks);
            }
        }

        private void ApplyIncomingHostMobAttacks(IReadOnlyList<NetNode.MobAttack> attacks)
        {
            if (attacks == null || attacks.Count == 0)
                return;

            var rejectedGeneration = 0;
            var rejectedCount = 0;
            for (int i = 0; i < attacks.Count; i++)
            {
                var attack = attacks[i];
                Mob? mob = null;
                lock (Sync)
                {
                    if (!session.Registry.ShouldAcceptPacketGenerationLocked(attack.Generation, ref rejectedCount, ref rejectedGeneration))
                        continue;
                    mob = session.Registry.ResolveTrackedMobForIncomingAttackLocked(attack);
                    // Dormant client tombstone: the host is pushing an attack for a sync id whose
                    // local replica was removed without a confirmed death. Recreate it so the attack
                    // has a target to apply to instead of being buffered/dropped.
                    if (mob == null &&
                        session.Registry.TryRecoverTombstonedSyncIdLocked(attack.Index, attack.Type, attack.X, attack.Y, out var attackRecovered) &&
                        attackRecovered != null)
                    {
                        mob = attackRecovered;
                    }
                    // Phase 3: deterministically drop a replayed / out-of-order boss attack whose
                    // sequence was already applied for this stable identity. Pure check only — the
                    // high-water mark is advanced *after* the attack is actually queued below.
                    if (mob != null && session.Registry.IsReplayedBossAttackLocked(mob, attack.AttackSeq))
                        continue;
                }

                if (mob == null)
                {
                    QueuePendingClientBossAttack(attack);
                    Tools.GameTrace.Event("mob", "client attack buffered (unresolved) syncId={SyncId} skill={Skill}", attack.Index, attack.SkillId);
                    continue;
                }

                // Native boss attacks are not atomic: their projectiles, phase transitions, landing
                // motion, cleanup and dialogue often run for many later updates.  The client queue
                // guard still prevents the replica from choosing unrelated attacks, while the
                // presentation lease below lets the host-selected skill finish its vanilla lifecycle.
                TryQueueClientMobAttack(mob, attack.SkillId, attack.RequiresTargetInArea, attack.Data, attack.TargetUserId, attack.Dir);
                // Phase 3 fix: only now that the attack was dispatched to the client attack
                // processor is the sequence considered applied. An attack that was buffered (mob
                // unresolved) never reaches here, so a legitimate retry is not blocked.
                lock (Sync)
                {
                    session.Registry.MarkBossAttackAppliedLocked(mob, attack.AttackSeq);
                }
            }

            session.Registry.LogRejectedPacketGeneration("hostAttackOnClient", rejectedCount, rejectedGeneration);
        }

        /// <summary>
        /// Buffers an attack whose sync id did not resolve this frame so a later retry can still
        /// play it. Bosses need this across phase rebuilds; NORMAL mobs need it too — a runtime
        /// spawn whose MOBREG has not landed yet (or a mid-rebind wrapper churn) previously dropped
        /// the attack outright, which is the "mob never attacks on one client" symptom. The retry
        /// window is short (see ClientPendingBossAttackRetryFrames) and the cap evicts oldest, so
        /// non-boss buffering cannot starve bosses in practice.
        /// </summary>
        private void QueuePendingClientBossAttack(NetNode.MobAttack attack)
        {
            lock (Sync)
            {
                if (clientPendingBossAttacks.Count >= ClientPendingBossAttackLimit)
                    clientPendingBossAttacks.RemoveAt(0);

                clientPendingBossAttacks.Add(new PendingClientBossAttack(
                    attack,
                    session.Registry.GetCurrentFrame(null) + ClientPendingBossAttackRetryFrames));
            }
        }

        internal void RetryPendingClientBossAttacks()
        {
            _resolvedClientBossAttacksScratch.Clear();
            var frame = session.Registry.GetCurrentFrame(null);

            lock (Sync)
            {
                for (var i = clientPendingBossAttacks.Count - 1; i >= 0; i--)
                {
                    var pending = clientPendingBossAttacks[i];
                    if (pending.Attack.Generation != session.Registry.Generation ||
                        frame > pending.ExpiresAtFrame)
                    {
                        clientPendingBossAttacks.RemoveAt(i);
                        continue;
                    }

                    var mob = session.Registry.ResolveTrackedMobForIncomingAttackLocked(pending.Attack);
                    if (mob == null)
                        continue;

                    clientPendingBossAttacks.RemoveAt(i);
                    // Phase 3: a fresher packet may already have applied this (or a newer) sequence
                    // while it was buffered; drop the stale replay instead of double-firing. Pure
                    // check — the mark is advanced only after the attack is queued below.
                    if (session.Registry.IsReplayedBossAttackLocked(mob, pending.Attack.AttackSeq))
                        continue;
                    _resolvedClientBossAttacksScratch.Add(new ResolvedClientBossAttack(mob, pending.Attack));
                }
            }

            // Reverse the scratch list because pending entries were removed newest-to-oldest.
            for (var i = _resolvedClientBossAttacksScratch.Count - 1; i >= 0; i--)
            {
                var resolved = _resolvedClientBossAttacksScratch[i];
                TryQueueClientMobAttack(
                    resolved.Mob,
                    resolved.Attack.SkillId,
                    resolved.Attack.RequiresTargetInArea,
                    resolved.Attack.Data,
                    resolved.Attack.TargetUserId,
                    resolved.Attack.Dir);
                // Phase 3 fix: sequence is applied only after the buffered attack was dispatched.
                lock (Sync)
                {
                    session.Registry.MarkBossAttackAppliedLocked(resolved.Mob, resolved.Attack.AttackSeq);
                }
            }

            _resolvedClientBossAttacksScratch.Clear();
        }
    }
}
