using dc.en;
using dc.tool.atk;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using Serilog;
using static DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobSyncPrimitives;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    internal sealed partial class MobLifecycle
    {
        internal void ConsumeIncomingMobHits(NetNode net)
        {
            _mobHitMergeScratch.Clear();
            if (net.TryConsumeMobHits(out var incoming) && incoming != null && incoming.Count > 0)
            {
                try
                {
                    _mobHitMergeScratch.AddRange(incoming);
                }
                finally
                {
                    NetNode.ReleaseConsumedList(incoming);
                }
            }

            if (_mobHitMergeScratch.Count == 0)
                return;

            MobSyncTrace.LogRecvHits(net.IsHost ? "hitsOnHost" : "hitsOnClient", _mobHitMergeScratch);

            if (session.Registry.IsSyncQuiescedForTransition())
            {
                _mobHitMergeScratch.Clear();
                return;
            }

            ApplyIncomingMobHits(_mobHitMergeScratch, 0, _mobHitMergeScratch.Count, false);
        }

        internal void ConsumeIncomingMobDies(NetNode net)
        {
            // Check quiesce BEFORE dequeuing: TryConsume removes packets from the pending queue, so
            // draining during a level transition silently discarded reliable MOBDIE packets — a mob
            // then stayed alive for one player only (no watchdog for non-bosses). Leaving them queued
            // is safe: after the transition the generation check rejects stale-level packets, and
            // current-level packets apply normally.
            if (session.Registry.IsSyncQuiescedForTransition())
                return;

            if (!net.TryConsumeMobDies(out var dies))
                return;

            try
            {
                MobSyncTrace.LogRecvDies(net.IsHost ? "diesOnHost" : "diesOnClient", dies);

                // Host is authoritative for mob death. Ignore remote client die packets.
                if (net.IsHost)
                    return;

                ApplyIncomingMobDies(dies);
            }
            finally
            {
                NetNode.ReleaseConsumedList(dies);
            }
        }

        private void ApplyIncomingMobDies(IReadOnlyList<NetNode.MobDie> dies)
        {
            if (dies == null || dies.Count == 0)
                return;

            _dieVictimsScratch.Clear();
            _dieVictimDedupScratch.Clear();
            var rejectedGeneration = 0;
            var rejectedCount = 0;
            lock (Sync)
            {
                session.Registry.PruneInvalidTrackedMobsLocked();
                for (int i = 0; i < dies.Count; i++)
                {
                    var die = dies[i];
                    if (!session.Registry.ShouldAcceptPacketGenerationLocked(die.Generation, ref rejectedCount, ref rejectedGeneration))
                        continue;

                    // A host-confirmed death always wins over a dormant client tombstone: the
                    // identity is dead, never resurrected. Clear the tombstone so no later state/hit
                    // can recreate a replica for a mob the host has confirmed dead.
                    if (IsClient(LobbySession.NetRef) && session.Registry.HasClientMobTombstoneLocked(die.MobIndex))
                        session.Registry.RemoveClientMobTombstoneLocked(die.MobIndex, "authoritative_mobdie");

                    var mob = ResolveMobFromDieLocked(die);
                    if (mob == null)
                    {
                        // A dropped boss death is what strands the client boss at 0/1 HP with a
                        // locked camera and no rewards. Buffer boss-typed packets for retry and
                        // bounded escalation instead of losing them.
                        RememberUnresolvedBossDieLocked(die);
                        Tools.GameTrace.Event("mob", "client MOBDIE unresolved syncId={SyncId} gen={Gen} type={Type} (boss-buffered={Boss})",
                            die.MobIndex, die.Generation, die.Type ?? string.Empty, BossSyncHelpers.IsBossTypeSignature(die.Type));
                        continue;
                    }

                    var isBoss = BossSyncHelpers.IsBossMob(mob);
                    if (isBoss && clientCompletedAuthoritativeBossDeaths.Contains(mob))
                        continue;
                    var life = 0;
                    try
                    {
                        life = mob.life;
                        if (mob.destroyed)
                            continue;
                    }
                    catch
                    {
                        continue;
                    }

                    // Hardening: do not ignore dead-but-not-destroyed mobs. This was a common
                    // source of client-side ghost elites: life already reached 0, HP bar disappeared,
                    // but onDie/despawn never ran locally. Let the authoritative MOBDIE packet finish cleanup.
                    if (!isBoss && life <= 0 && mob.destroyed)
                        continue;

                    if (_dieVictimDedupScratch.Add(mob))
                        _dieVictimsScratch.Add(mob);
                }
            }

            session.Registry.LogRejectedPacketGeneration("mobDie", rejectedCount, rejectedGeneration);

            _dieVictimDedupScratch.Clear();

            for (int i = 0; i < _dieVictimsScratch.Count; i++)
            {
                var mob = _dieVictimsScratch[i];
                if (mob == null)
                    continue;

                // Non-boss (client): DEFER to the mob's own update cycle instead of re-running
                // onDie synchronously. The hardening that processed dead-but-not-destroyed mobs
                // here re-killed mobs that had already died cleanly (host MOBDIE arriving after a
                // local kill), corrupting their death state - the source of the level-transition
                // render fatal. The deferred flush skips mobs that finish destroying themselves
                // and only completes genuinely stuck ghosts.
                if (!IsHost(LobbySession.NetRef) && !BossSyncHelpers.IsBossMob(mob) && TryDeferCulledClientMobDeath(mob))
                    continue;

                GiantArenaSync.FinishDeath(mob);
                TryWakeMobForForcedSimulation(mob);
                try
                {
                    RunWithAuthoritativeClientMobDie(mob, () =>
                    {
                        RunWithSuppressedMobDieSend(() =>
                        {
                            mob.life = 0;
                            mob.onDie();
                        });
                    });

                    Tools.GameTrace.Event("mob", "client applied authoritative death type={Type}", mob.GetType().Name);

                    if (BossSyncHelpers.IsBossMob(mob) && IsCompletedAuthoritativeBossDeath(mob))
                    {
                        lock (Sync)
                        {
                            clientCompletedAuthoritativeBossDeaths.Add(mob);
                            _clientBossAuthoritativeZeroLifeFrame.Remove(mob);
                        }
                    }

                }
                catch
                {
                }

            }

            _dieVictimsScratch.Clear();
        }

        private bool IsCompletedAuthoritativeBossDeath(Mob mob)
        {
            if (mob == null)
                return false;

            try
            {
                return mob.destroyed || mob.life <= 0;
            }
            catch
            {
                return true;
            }
        }

        private void ApplyIncomingMobHits(IReadOnlyList<NetNode.MobHit> hits, bool reResolveMobBySyncIdOnApply)
        {
            if (hits == null || hits.Count == 0)
                return;
            ApplyIncomingMobHits(hits, 0, hits.Count, reResolveMobBySyncIdOnApply);
        }

        private void ApplyIncomingMobHits(IReadOnlyList<NetNode.MobHit> hits, int start, int count, bool reResolveMobBySyncIdOnApply)
        {
            if (hits == null || count <= 0)
                return;

            var end = start + count;
            if (start < 0 || end > hits.Count)
                return;

            var net = LobbySession.NetRef;
            var isHost = IsHost(net);
            _pendingMobHitAppliesScratch.Clear();
            var rejectedGeneration = 0;
            var rejectedCount = 0;

            lock (Sync)
            {
                session.Registry.PruneInvalidTrackedMobsLocked();
                for (int i = start; i < end; i++)
                {
                    var hit = hits[i];
                    if (!session.Registry.ShouldAcceptPacketGenerationLocked(hit.Generation, ref rejectedCount, ref rejectedGeneration))
                        continue;

                    if (isHost && !IsKnownRemoteHitSenderOnHost(net, hit.UserId))
                        continue;

                    // A simultaneous killing blow can arrive after the host removed the
                    // victim. Never rebind that late hit to another nearby same-type mob.
                    if (isHost && _hostDeathTombstonesBySyncId.TryGetValue(hit.MobIndex, out var death) &&
                        death.Generation == hit.Generation)
                        continue;
                    if (!isHost && _clientMobLifecycle.IsDead(hit.Generation, hit.MobIndex))
                        continue;

                    var mob = ResolveMobFromHitLocked(hit);
                    if (mob == null)
                    {
                        // This is where a client's damage is lost. The host already publishes an
                        // immediate reliable keyframe after every hit it DOES apply (below), so a
                        // client needing many times more hits than the host is this drop, not a
                        // missing HP broadcast. Count it so the rate is visible without per-packet spam.
                        MobSyncTrace.LogDamageDropped(isHost, hit.MobIndex, hit.UserId, hit.DamageHint);
                        continue;
                    }

                    if (hit.KnockbackOnly)
                    {
                        // A push from the remote player's attack, no damage: the host gives its
                        // enemy the same push so the remote screen's motion is not pulled back.
                        if (isHost && !BossSyncHelpers.IsBossMob(mob))
                            _pendingRemoteKnockbacksScratch.Add((mob, hit.KnockbackX));
                        continue;
                    }

                    if (!TryGetMobLifeAndMaxSafe(mob, out var prevLife, out var maxLife))
                        continue;

                    var targetLife = ClientMobState.ReplicaLife(hit.Hp, maxLife, fromHost: !isHost);
                    var isBoss = BossSyncHelpers.IsBossMob(mob);
                    // A remote player's hit is an INPUT/intent, never authoritative HP. Replaying the
                    // reported damage through the host's native hit path preserves elite invulnerability,
                    // phase transitions, onDamage hooks and final death logic. The absolute HP field is
                    // retained only as a compatibility fallback for packets that carry no damage hint.
                    var replaySpecialHit = isHost && hit.DamageHint > 0.0;
                    if (replaySpecialHit)
                        targetLife = prevLife;

                    // On a client, every hit in this queue came from the authoritative host, so its
                    // absolute result is applied even when it raises a speculative local value. On the
                    // host, an old/no-hint client packet can only lower HP and can never heal a mob.
                    if (isHost && !replaySpecialHit && targetLife >= prevLife)
                    {
                        replaySpecialHit = hit.DamageHint > 0.0 || ShouldReplayIncomingHitWithoutLifeDelta(mob);
                        if (!replaySpecialHit)
                            continue;

                        targetLife = prevLife;
                    }

                    var forceDie = targetLife <= 0 && prevLife > 0;
                    var syncId = -1;
                    session.Registry.TryGetMobSyncId(mob, out syncId);
                    MobSyncTrace.LogIncomingHitApply(syncId, hit.Hp, hit.UserId, replaySpecialHit, forceDie);
                    MobSyncTrace.LogDamageApplied(isHost, syncId, prevLife, targetLife, hit.DamageHint, replaySpecialHit);
                    _pendingMobHitAppliesScratch.Add(new PendingMobHitApply(
                        mob,
                        hit.UserId,
                        prevLife,
                        targetLife,
                        maxLife,
                        forceDie,
                        syncId,
                        isBoss,
                        replaySpecialHit,
                        hit.DamageHint,
                        hit.KnockbackX));
                }
            }

            session.Registry.LogRejectedPacketGeneration(isHost ? "mobHitOnHost" : "mobHitOnClient", rejectedCount, rejectedGeneration);

            for (int i = 0; i < _pendingRemoteKnockbacksScratch.Count; i++)
            {
                var (kbMob, kbx) = _pendingRemoteKnockbacksScratch[i];
                try
                {
                    if (kbMob != null && !kbMob.destroyed && kbMob.life > 0)
                    {
                        kbMob.bdx += kbx;
                        if (MobSyncTrace.Enabled)
                            Log.Information("[MobSync] host applied remote knockback dbdx={Delta}", kbx);
                    }
                }
                catch (Exception ex)
                {
                    DeadCellsMultiplayerMod.Tools.HookGuard.Report("ApplyRemoteKnockbackOnly", ex);
                }
            }
            _pendingRemoteKnockbacksScratch.Clear();

            FlushGhostDespawnEchoes(net, isHost);

            for (int i = 0; i < _pendingMobHitAppliesScratch.Count; i++)
            {
                var update = _pendingMobHitAppliesScratch[i];
                Mob? mob;
                if (reResolveMobBySyncIdOnApply && update.SyncId >= 0)
                {
                    lock (Sync)
                    {
                        mob = session.Registry.ResolveMobBySyncIdLocked(update.SyncId);
                    }
                }
                else
                {
                    mob = update.Mob;
                }

                if (mob == null)
                    continue;

                // The queue was resolved before ANY native hit ran. Every subsequent
                // hit on the same id must use the result of the previous replay.
                var previousLife = update.PreviousLife;
                var targetLife = update.TargetLife;
                if (isHost)
                {
                    if (SafeDestroyed(mob) || !TryGetMobLifeAndMaxSafe(mob, out previousLife, out _) ||
                        previousLife <= 0)
                        continue;
                    targetLife = update.ReplaySpecialHit ? previousLife : System.Math.Min(previousLife, targetLife);
                    TryWakeMobForForcedSimulation(mob);
                }
                else if (!update.IsBoss)
                {
                    lock (Sync)
                    {
                        // Death packets are consumed before hits. An older hit queued
                        // in the same frame must not revive a sleeping corpse.
                        if (_pendingCulledMobDeaths.Contains(mob) || SafeDestroyed(mob))
                            continue;
                        if (session.Replication.TryGetTargetLocked(mob, out var target))
                            session.Replication.SetTargetLocked(mob, target.WithHealth(targetLife, update.TargetMaxLife));
                    }
                }

                var appliedLife = targetLife;
                if (update.ReplaySpecialHit)
                {
                    // Boss phase scripts remain the one conservative exception: replaying a
                    // reconstructed hit in the middle of a queued boss skill can strand that script.
                    // Normal mobs and elites always use native host damage, even while attacking, so
                    // their armor/invulnerability/elite callbacks stay vanilla-authoritative.
                    if (isHost && update.IsBoss && session.Ai.HasLocalQueuedOrChargingSkill(mob))
                    {
                        // The phase still owns the boss. Do not write a pre-batch HP value.
                        appliedLife = previousLife;
                    }
                    else
                    {
                        TryWakeMobForForcedSimulation(mob);
                        var bdxBeforeReplay = ReadBdx(mob);
                        var previousVictim = s_replayedVictim;
                        try
                        {
                            // A partner's hit below the host's camera isn't a local fall either.
                            if (isHost && !update.IsBoss) s_replayedVictim = mob.HashlinkPointer;
                            TryReplayIncomingSpecialHitReaction(mob, update.DamageHint);
                            if (isHost && !update.IsBoss)
                                ApplyRemoteHitKnockback(mob, update.SourceUserId, bdxBeforeReplay, update.KnockbackX);
                            appliedLife = GetMobLifeOrFallback(mob, targetLife);
                            if (isHost && !update.IsBoss)
                                appliedLife = EnsureRemoteHitLanded(mob, previousLife, appliedLife, update.DamageHint);
                        }
                        finally { s_replayedVictim = previousVictim; }
                        if (MobSyncTrace.Enabled)
                            Log.Information(
                                "[MobSync] remote hit replay syncId={SyncId} life {Before}->{After} hint={Hint} host={IsHost}",
                                update.SyncId, previousLife, appliedLife, update.DamageHint, isHost);
                    }
                }
                else if (update.ForceDie)
                {
                    TryWakeMobForForcedSimulation(mob);
                    if (isHost)
                    {
                        if (update.IsBoss)
                        {
                            TryApplyHostBossFinishingHit(mob, update.TargetMaxLife);
                        }
                        else
                        {
                            try
                            {
                                if (!mob.destroyed)
                                {
                                    mob.life = 0;
                                    mob.onDie();
                                }
                                else
                                {
                                    mob.life = 0;
                                }
                            }
                            catch
                            {
                            }
                        }

                        appliedLife = GetMobLifeOrFallback(mob, 0);
                    }
                    else
                    {
                        ApplyAuthoritativeLifeState(mob, 0, update.TargetMaxLife);
                        appliedLife = 0;
                    }
                }
                else
                {
                    ApplyAuthoritativeLifeState(mob, targetLife, update.TargetMaxLife);
                    appliedLife = GetMobLifeOrFallback(mob, targetLife);
                }

                // A pure HP correction bypasses the native hit callback. Draw sparks only for
                // a new, nonlethal loss. Native hit replay and death already provide their FX.
                if (!update.ReplaySpecialHit && appliedLife > 0 && appliedLife < previousLife)
                {
                    try
                    {
                        if (!mob.destroyed && mob._level?.fx is { } fx)
                        {
                            int sparks = 3, deflections = 0;
                            fx.hitLines(GetWorldX(mob), GetWorldY(mob) - 8, -NormalizeDir(mob.dir),
                                0xffe5a6, true, ref sparks, ref deflections);
                        }
                    }
                    catch (Exception ex) { DeadCellsMultiplayerMod.Tools.HookGuard.Report("Mob.hitLines", ex); }
                }

                if (isHost)
                    session.Ai.TryApplyHostMobHitCombatRefresh(mob, update.SourceUserId, previousLife, appliedLife, update.ReplaySpecialHit);

                if (isHost)
                {
                    var mobStillPresent = false;
                    try { mobStillPresent = !mob.destroyed; } catch { }
                    if (mobStillPresent)
                    {
                        // Publish a reliable fully-typed keyframe immediately after any remote hit.
                        // Besides HP, this carries authoritative affects/elite phase metadata and
                        // repairs a stale binding without waiting for the periodic recovery pass.
                        session.Replication.QueueHostMobDirty(mob, MobReplication.HostMobDirtyFlags.State | MobReplication.HostMobDirtyFlags.ForceState);
                    }
                }

                if (isHost && net != null && update.SyncId >= 0)
                {
                    var destroyed = false;
                    try { destroyed = mob.destroyed; } catch { }
                    // A lethal native replay already emitted the authoritative death/tombstone.
                    // Do not read coordinates from a disposed proxy just to send a redundant HP=0.
                    if (!destroyed && session.Registry.TryGetCurrentLevelIdentityToken(out var identityToken))
                    {
                        var sx = GetWorldX(mob);
                        var sy = GetWorldY(mob);
                        var dir = NormalizeDir(mob.dir);
                        var hitEv = $"hit|{appliedLife.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
                        var mobType = BuildMobStateTypeSignature(mob);
                        var evUpdate = new NetNode.MobEventUpdate(update.SyncId, sx, sy, dir, session.Replication.SingleEvent(hitEv), mobType, identityToken);
                        MobSyncTrace.LogSendMobEvents(MobSyncNetRoleForTrace(net), session.Replication.SingleUpdate(evUpdate));
                        net.SendMobEvents(session.Replication.SingleUpdate(evUpdate));
                    }
                }
            }

            _pendingMobHitAppliesScratch.Clear();
        }

        /// <summary>
        /// Host: makes a remote player's hit on a normal enemy count even when the native replay
        /// did not land it.
        /// </summary>
        /// <remarks>
        /// The client already resolved the hit with its own vanilla rules (shield blocks, armour,
        /// crits, from where that player actually stands) and reports the damage it dealt. The
        /// host's replay is attributed to the HOST's hero, and vanilla regularly refuses it
        /// (measured: a 5-damage hit applied once and then 268 -> 268 on every later hit, and a
        /// 327-damage killing blow ignored outright). The client was left with an enemy it could
        /// hit forever without killing. Bosses are excluded: their invulnerable phases are real
        /// and handled by the boss path.
        /// </remarks>
        private int EnsureRemoteHitLanded(Mob mob, int prevLife, int lifeAfterReplay, double damageHint)
        {
            if (!double.IsFinite(damageHint) || damageHint < 1.0)
                return lifeAfterReplay;

            try
            {
                if (mob.destroyed || lifeAfterReplay <= 0)
                    return lifeAfterReplay;

                var expected = (int)System.Math.Max(0.0, prevLife - System.Math.Round(damageHint));
                if (lifeAfterReplay <= expected)
                    return lifeAfterReplay; // the native hit landed in full

                // Genuinely unhittable right now (spawning, a scripted invulnerable state).
                if (!mob.canBeHit())
                    return lifeAfterReplay;

                if (expected <= 0)
                {
                    mob.life = 0;
                    mob.onDie();
                    return 0;
                }

                mob.life = expected;
                return expected;
            }
            catch (Exception ex)
            {
                DeadCellsMultiplayerMod.Tools.HookGuard.Report("EnsureRemoteHitLanded", ex);
                return lifeAfterReplay;
            }
        }

        private readonly List<(Mob Mob, double KnockbackX)> _pendingRemoteKnockbacksScratch = new();

        /// <summary>
        /// Host: gives a remote player's hit the knockback that player's game gave it.
        /// </summary>
        /// <remarks>
        /// The native replay has to name a hero as the attacker, and the only hero in the host's
        /// game is the host's. Its knockback therefore pushed the enemy away from the HOST: when the
        /// joining player hit an enemy from the other side, the host threw it toward the joiner,
        /// and on the joiner's screen it flew one way and then snapped back the other. The joiner's
        /// game resolved the hit from where that player really stands, so its knockback is used
        /// as is; packets without it (older peers) at least get the direction away from the
        /// attacker's avatar.
        /// </remarks>
        private void ApplyRemoteHitKnockback(Mob mob, int attackerUserId, double bdxBefore, double clientKnockbackX)
        {
            try
            {
                if (mob == null || mob.destroyed || mob.life <= 0)
                    return;

                if (clientKnockbackX != 0.0)
                {
                    mob.bdx = bdxBefore + clientKnockbackX;
                    return;
                }

                var replayDelta = mob.bdx - bdxBefore;
                if (System.Math.Abs(replayDelta) < 1e-6)
                    return;

                var net = LobbySession.NetRef;
                if (net == null || !ModEntry.TryGetClientIndex(net.id, attackerUserId, out var slot))
                    return;
                var attacker = ModEntry.clients[slot];
                if (attacker == null || attacker.destroyed)
                    return;

                var away = System.Math.Sign(GetWorldX(mob) - GetWorldX(attacker));
                if (away != 0 && System.Math.Sign(replayDelta) != away)
                    mob.bdx = bdxBefore - replayDelta;
            }
            catch (Exception ex)
            {
                DeadCellsMultiplayerMod.Tools.HookGuard.Report("ApplyRemoteHitKnockback", ex);
            }
        }

        private void TryApplyHostBossFinishingHit(Mob mob, int targetMaxLife)
        {
            if (mob == null)
                return;

            var replayAttempted = false;
            try
            {
                var damage = System.Math.Max(1.0, targetMaxLife * 8.0);
                Hero? sourceHero = ModEntry.me ?? ModCore.Modules.Game.Instance?.HeroInstance;
                try
                {
                    if (sourceHero != null && sourceHero.destroyed)
                        sourceHero = null;
                }
                catch
                {
                    sourceHero = null;
                }

                var attackUtils = AttackUtils.Class;
                var createFromHeroAndHit = attackUtils?.createFromHeroAndHit;
                if (createFromHeroAndHit != null)
                {
                    replayAttempted = true;
                    _ = createFromHeroAndHit(sourceHero, damage, null, mob);
                    if (TryFinalizeHostMobDeath(mob))
                        return;

                    // A boss that is alive after one valid finishing hit may have entered its next
                    // phase or a temporary invulnerability window. Never immediately hit it again
                    // or force life to zero; that skipped multi-phase vanilla boss logic.
                    if (GetMobLifeOrFallback(mob, 1) > 0)
                        return;
                }

                var createFromHero = attackUtils?.createFromHero;
                var hit = attackUtils?.hit;
                if (!replayAttempted && createFromHero != null && hit != null)
                {
                    var attack = createFromHero(sourceHero, damage, null);
                    if (attack != null)
                    {
                        replayAttempted = true;
                        hit(attack, mob);
                        if (TryFinalizeHostMobDeath(mob))
                            return;

                        if (GetMobLifeOrFallback(mob, 1) > 0)
                            return;
                    }
                }

                if (replayAttempted || TryFinalizeHostMobDeath(mob))
                    return;

                // Last resort only when this game/proxy revision exposes no valid attack helper.
                mob.life = 0;
                TryFinalizeHostMobDeath(mob);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[MobsSync] Host boss finishing hit replay failed");
            }
        }
    }
}
