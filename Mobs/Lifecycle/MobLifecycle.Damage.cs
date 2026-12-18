using dc;
using dc.en;
using dc.tool.atk;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using DeadCellsMultiplayerMod.Tools;
using Serilog;
using static DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobSyncPrimitives;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    internal sealed partial class MobLifecycle
    {
        private void RunWithSuppressedMobHitSend(Action action)
        {
            if (action == null)
                return;

            suppressMobHitSendDepth++;
            try
            {
                action();
            }
            finally
            {
                suppressMobHitSendDepth--;
            }
        }

        [ThreadStatic] private static int s_clientOnDamageDepth;

        /// <summary>How long a client enemy's own knockback is left alone by host corrections.</summary>
        /// <remarks>
        /// The host learns of the hit one network trip later and its positions come back a trip after
        /// that, so for roughly a round trip plus the knockback itself every host update still shows
        /// the enemy where it stood before the hit. Pulling toward those made a hit enemy fly back,
        /// stop, and fly back again.
        /// </remarks>
        private const long ClientLocalKnockbackGraceMs = 450;

        private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Mob, System.Runtime.CompilerServices.StrongBox<long>> _clientLocalKnockbackUntil = new();

        private void NoteClientLocalKnockback(Mob mob)
        {
            if (mob == null)
                return;
            var until = System.Environment.TickCount64 + ClientLocalKnockbackGraceMs;
            _clientLocalKnockbackUntil.AddOrUpdate(mob, new System.Runtime.CompilerServices.StrongBox<long>(until));
        }

        /// <summary>
        /// How long the joining player's own hit keeps its health bar down while the host's answer
        /// is on its way. Host states sent before the host saw the hit still carry the old life;
        /// applying them made the bar jump back up and drop again ("the HP bar lags behind").
        /// </summary>
        private const int ClientPredictedLifeHoldMs = 1000;

        private sealed class ClientPredictedLife
        {
            public int Life;
            public long UntilMs;
        }

        private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Mob, ClientPredictedLife> _clientPredictedLife = new();

        private void NoteClientPredictedLife(Mob mob, int life)
        {
            if (mob == null || life <= 0 || BossSyncHelpers.IsBossMob(mob))
                return;
            _clientPredictedLife.AddOrUpdate(mob, new ClientPredictedLife
            {
                Life = life,
                UntilMs = System.Environment.TickCount64 + ClientPredictedLifeHoldMs
            });
        }

        /// <summary>
        /// Client: the life to show for a host value. Higher host values are held at this game's
        /// own predicted life until the host catches up or the hold expires; a host kill (0) and
        /// any value at or below the prediction always win.
        /// </summary>
        private int FilterClientPredictedLife(Mob mob, int hostLife)
        {
            if (!_clientPredictedLife.TryGetValue(mob, out var predicted))
                return hostLife;
            if (hostLife <= 0 || hostLife <= predicted.Life || System.Environment.TickCount64 >= predicted.UntilMs)
            {
                _clientPredictedLife.Remove(mob);
                return hostLife;
            }
            return predicted.Life;
        }

        internal bool IsClientLocalKnockbackActive(Mob mob) =>
            mob != null &&
            _clientLocalKnockbackUntil.TryGetValue(mob, out var box) &&
            System.Environment.TickCount64 < box.Value;

        /// <summary>
        /// Called by the Entity.bump/bumpAwayFrom/recoil hooks after vanilla ran. A client enemy
        /// knocked back by this game's own hero (not by a host replay) keeps that motion.
        /// </summary>
        internal void OnEntityKnockedBack(Entity self, double bdxBefore)
        {
            try
            {
                if (self is not Mob mob || System.Threading.Volatile.Read(ref suppressMobHitSendDepth) > 0)
                    return;
                var net = LobbySession.NetRef;
                if (net == null || !IsClient(net))
                    return;
                var delta = ReadBdx(mob) - bdxBefore;
                if (System.Math.Abs(delta) < 1e-4)
                    return;
                NoteClientLocalKnockback(mob);
                if (MobSyncTrace.Enabled)
                    Log.Information("[MobSync] client local knockback dbdx={Delta} inOnDamage={InHit}", delta, s_clientOnDamageDepth > 0);
                // Inside a hit the push already travels with the hit event. Outside one (weapon
                // after-effects such as shield bashes), send it on its own so the host pushes too.
                if (s_clientOnDamageDepth == 0)
                    TrySendClientKnockback(net, mob, delta);
            }
            catch (Exception ex)
            {
                HookGuard.Report("OnEntityKnockedBack", ex);
            }
        }

        /// <summary>Largest distance (cells) from this player's hero at which a push counts as theirs.</summary>
        private const double ClientKnockbackOwnerRangeCells = 10.0;

        private void TrySendClientKnockback(NetNode net, Mob mob, double delta)
        {
            if (!session.Registry.IsSyncMob(mob) || BossSyncHelpers.IsBossMob(mob) || !double.IsFinite(delta) || System.Math.Abs(delta) > 4.0)
                return;
            var hero = ModEntry.me;
            if (hero == null || hero.destroyed)
                return;
            // Only pushes this player's attacks cause: away from this hero and close to it. Local
            // physics nudges (enemies touching walls or each other) also run on the host already.
            var away = GetWorldX(mob) - GetWorldX(hero);
            if (System.Math.Abs(away) > ClientKnockbackOwnerRangeCells * 24.0 || System.Math.Sign(away) != System.Math.Sign(delta))
                return;
            if (!session.Registry.TryGetMobSyncId(mob, out var syncId) || syncId < 0 || !session.Registry.TryGetCurrentLevelIdentityToken(out var identityToken))
                return;
            var ev = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"kb|{delta:R}");
            var update = new NetNode.MobEventUpdate(syncId, GetSyncX(mob), GetSyncY(mob), 0, session.Replication.SingleEvent(ev), BuildMobStateTypeSignature(mob), identityToken);
            MobSyncTrace.LogSendMobEvents(MobSyncNetRoleForTrace(net), session.Replication.SingleUpdate(update));
            net.SendMobEvents(session.Replication.SingleUpdate(update));
        }

        internal void Hook_Mob_onDamage(Hook_Mob.orig_onDamage orig, Mob self, AttackData i)
        {
#if DCMM_BETA
            TestDeaths.Hit(self, i, suppressMobHitSendDepth > 0);
#endif
            // This hook wraps every hit on every enemy, from every weapon, skill, trap and DoT. The
            // bookkeeping around the vanilla call is contained: an attack shape the sync code does
            // not understand must cost one hit report, not the whole game.
            var preDamageLife = 0;
            // Lethal damage runs onDie inside orig, which removes the mob from tracking before this hook resumes.
            // Cache ids before orig so hit|life still sends when the mob is already untracked/destroyed.
            var preSyncOk = false;
            var cachedMobSyncId = -1;
            var attackIntentDamage = 0.0;
            var bdxBeforeHit = 0.0;
            try
            {
                bdxBeforeHit = ReadBdx(self!);
                preDamageLife = GetMobLifeOrFallback(self, 0);
                if (self != null && i != null && LobbySession.NetRef != null && session.Registry.IsSyncMob(self))
                {
                    preSyncOk = session.Registry.TryGetMobSyncId(self, out cachedMobSyncId);
                }

                // Read the attack's construction input before vanilla resolves the hit: resolution
                // rewrites the per-target damage fields, and AttackData instances are recycled.
                attackIntentDamage = ReadAttackIntentDamage(i);
            }
            catch (Exception ex)
            {
                HookGuard.Report("Mob.onDamage.before", ex);
            }

            s_clientOnDamageDepth++;
            try
            {
                orig(self, i);
            }
            finally
            {
                s_clientOnDamageDepth--;
            }

            try
            {
                if (self == null || i == null)
                    return;

                var net = LobbySession.NetRef;
                if (net == null)
                    return;

                if (!session.Registry.IsSyncMob(self) && !preSyncOk)
                    return;

                var isClient = IsClient(net);
                var suppressedClientLethal = isClient && WasClientMobDeathSuppressed(self);
                var tookLifeDelta = self.life < preDamageLife || suppressedClientLethal;
                var becameDead = self.life <= 0 || suppressedClientLethal;
                bool shouldReport = false;
                if (IsHost(net))
                {
                    shouldReport = true;
                }
                else if (isClient)
                {
                    shouldReport = IsDamageFromLocalPlayer(i);
                    // Fallback for damage-source edge cases: never drop a lethal hit report.
                    if (!shouldReport && tookLifeDelta && becameDead)
                        shouldReport = true;
                }

                if (!shouldReport)
                    return;

                if (System.Threading.Volatile.Read(ref suppressMobHitSendDepth) > 0)
                    return;

                if (!session.Registry.TryGetMobSyncId(self, out var mobSyncId))
                {
                    if (!preSyncOk || !shouldReport)
                        return;
                    mobSyncId = cachedMobSyncId;
                }

                // NetId 0 is reserved. Never report damage against it — that is the courtyard
                // syncId=0 thrash vector once the real owner was gone.
                if (mobSyncId <= 0)
                    return;

                // A locally lethal client hit temporarily restores the mob so the client does not
                // run an unsanctioned death. Still report life=0 to the host; reporting the restored
                // value (usually 1) was the source of elites becoming permanently unkillable.
                var life = suppressedClientLethal ? 0 : GetMobLifeOrFallback(self, 0);
                var damageHint = isClient && shouldReport
                    ? EstimateClientAttackDamageHint(attackIntentDamage, preDamageLife, life, suppressedClientLethal)
                    : 0.0;
                var x = GetSyncX(self);
                var y = GetSyncY(self);
                var mobType = BuildMobStateTypeSignature(self);

                if (IsHost(net))
                {
                    var hx = GetWorldX(self);
                    var hy = GetWorldY(self);
                    var hitEvent = $"hit|{life.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
                    if (session.Registry.TryGetCurrentLevelIdentityToken(out var identityToken))
                    {
                        var update = new NetNode.MobEventUpdate(mobSyncId, hx, hy, NormalizeDir(self.dir), session.Replication.SingleEvent(hitEvent), mobType, identityToken);
                        MobSyncTrace.LogSendMobEvents(MobSyncNetRoleForTrace(net), session.Replication.SingleUpdate(update));
                        net.SendMobEvents(session.Replication.SingleUpdate(update));
                    }
                }

                if (IsClient(net))
                {
                    lock (Sync)
                    {
                        if (!session.Replication.TryGetReportedLifeLocked(self, out var lastLife))
                        {
                            // First locally-confirmed hit for this tracked mob: establish baseline and
                            // propagate immediately when damage actually reduced life.
                            session.Replication.ReportLifeLocked(self, life);
                            var maxLife = self.maxLife;
                            if (life >= maxLife && life > 0 && damageHint <= 0.0)
                                return;
                        }
                        else
                        {
                            // Never drop a killing blow: stale lastLife or host sync can make life look non-decreasing.
                            if (life >= lastLife)
                            {
                                var lethalReport = shouldReport && life <= 0 && lastLife > 0 && preDamageLife > 0;
                                var authoritativeProbe = shouldReport && damageHint > 0.0;
                                if (!lethalReport && !authoritativeProbe)
                                    return;
                            }

                            session.Replication.ReportLifeLocked(self, life);
                        }
                    }

                    NoteClientPredictedLife(self, life);

                    // The knockback this game just gave the enemy travels with the hit, so the host
                    // pushes it the same way and as far (see ApplyRemoteHitKnockback).
                    var knockbackX = ReadBdx(self) - bdxBeforeHit;
                    if (System.Math.Abs(knockbackX) < 1e-4)
                        knockbackX = 0.0;
                    else
                        NoteClientLocalKnockback(self);
                    var clientHitEvent = knockbackX != 0.0
                        ? string.Create(
                            System.Globalization.CultureInfo.InvariantCulture,
                            $"hit|{life}|{damageHint:R}|{knockbackX:R}")
                        : string.Create(
                            System.Globalization.CultureInfo.InvariantCulture,
                            $"hit|{life}|{damageHint:R}");
                    if (session.Registry.TryGetCurrentLevelIdentityToken(out var identityToken))
                    {
                        var clientUpdate = new NetNode.MobEventUpdate(mobSyncId, x, y, 0, session.Replication.SingleEvent(clientHitEvent), mobType, identityToken);
                        MobSyncTrace.LogSendMobEvents(MobSyncNetRoleForTrace(net), session.Replication.SingleUpdate(clientUpdate));
                        net.SendMobEvents(session.Replication.SingleUpdate(clientUpdate));
                    }
                }
            }
            catch (Exception ex)
            {
                HookGuard.Report("Mob.onDamage.after", ex);
            }
            finally
            {
                try
                {
                    TryRecoverClientSyncMobLifeAfterLocalDamage(self, preDamageLife);
                    TryRecoverSuppressedClientMobDie(self, preDamageLife);
                    TryRecoverSuppressedClientBossDie(self, preDamageLife);
                }
                catch (Exception ex)
                {
                    HookGuard.Report("Mob.onDamage.recover", ex);
                }
            }
        }

        private void TryRecoverClientSyncMobLifeAfterLocalDamage(Mob? mob, int fallbackLife)
        {
            if (mob == null || mob.destroyed)
                return;

            var net = LobbySession.NetRef;
            if (!IsClient(net) || !session.Registry.IsSyncMob(mob))
                return;

            if (BossSyncHelpers.IsBossMob(mob))
            {
                // Client hits are damage intents. Let native onDamage produce local hit feedback,
                // then restore the last host-owned life immediately so client-only threshold and
                // phase transitions cannot start a second boss timeline before the host responds.
                var authoritativeLife = System.Math.Max(1, fallbackLife);
                lock (Sync)
                {
                    if (session.Replication.TryGetTargetLocked(mob, out var target) && target.Life > 0)
                        authoritativeLife = target.Life;
                }

                try
                {
                    if (!mob.destroyed)
                        mob.life = System.Math.Max(1, authoritativeLife);
                }
                catch
                {
                }
                return;
            }

            try
            {
                if (mob.life <= 0)
                {
                    // Native damage can be subtracted before onDamage, with onDie
                    // checked only after we return. Restoring 1 HP here cancels
                    // that check for a locally owned enemy with no host replica.
                    if (fallbackLife > 0 || session.Ai.MayClientMobDieLocally(mob))
                        return;

                    mob.life = System.Math.Max(1, fallbackLife);
                }
            }
            catch
            {
            }
        }
    }
}
