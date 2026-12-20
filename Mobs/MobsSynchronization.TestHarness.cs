using dc.en;
using static DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobSyncPrimitives;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    /// <summary>Read-only views of the mob registry for Tools/TestHarness.</summary>
    public partial class MobsSynchronization
    {
        internal static object WorldProbe()
        {
            lock (Sync) return session.Registry.WorldProbeLocked();
        }

        // Compare the fast path to the native accessor on a real level, outside timing runs.
        internal static string TestMobBuckets()
        {
            int checkedBuckets = 0, occupied = 0, mismatches = 0;
            lock (Sync)
            {
                foreach (var mob in session.Registry.Mobs)
                {
                    if (mob == null || mob.destroyed) continue;
                    var affects = mob.getAllAffects();
                    if (affects == null) continue;
                    var buckets = new MobAffectBuckets(affects);
                    for (int i = 0; i < affects.length; i++)
                    {
                        int expected = (affects.getDyn(i) as dc.hl.types.ArrayObj)?.length ?? 0;
                        if (expected != buckets.LengthAt(i)) mismatches++;
                        if (expected > 0) occupied++;
                        checkedBuckets++;
                    }
                }
            }
            return $"{(mismatches == 0 && checkedBuckets > 0 ? "OK" : "ERR")} buckets={checkedBuckets} occupied={occupied} mismatches={mismatches}";
        }

        internal static string TestDeathState(int id)
        {
            var net = LobbySession.NetRef;
            lock (Sync)
            {
                if (id <= 0 || net == null || !session.Registry.TryGetCurrentLevelIdentityTokenLocked(out var generation))
                    return "ERR no active registry";
                if (!net.IsHost && session.Registry.TryGetMappedMobLocked(id, out var mob) && session.Lifecycle.HasDeferredDeathLocked(mob))
                    return $"{generation}:deferred";
                var dead = net.IsHost
                    ? session.Lifecycle.HasHostDeathLocked(id, generation)
                    : session.Lifecycle.IsDeadLocked(generation, id);
                return $"{generation}:{(dead ? "dead" : "unconfirmed")}";
            }
        }

        internal static int GetSyncIdForDiagnostics(Mob mob)
        {
            if (mob == null)
                return -1;

            lock (Sync)
            {
                return session.Registry.ReadNativeMobIdLocked(mob);
            }
        }

        internal static bool IsClientLocalAuthorityForDiagnostics(Mob mob)
        {
            try
            {
                return IsClient(LobbySession.NetRef) && session.Ai.IsClientLocalAuthority(mob);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Host test: kill an enemy on the host only, sending no death and leaving no tombstone,
        /// exactly what a lost death packet leaves behind on the client (an orphan puppet).
        /// </summary>
        internal static string TestSilentHostKill(int syncId)
        {
            if (!IsHost(LobbySession.NetRef))
                return "ERR host only";
            Mob? mob;
            lock (Sync)
                mob = session.Registry.ResolveMobBySyncIdLocked(syncId);
            if (mob == null)
                return "ERR no host enemy with that id";
            session.Lifecycle.RunWithSuppressedMobDieSend(() =>
            {
                mob.life = 0;
                mob.onDie();
            });
            lock (Sync)
                session.Registry.RemoveTrackedMobLocked(mob, "test_silent_kill");
            return $"OK silently killed syncId={syncId} destroyed={(SafeDestroyed(mob) ? 1 : 0)}";
        }

        /// <summary>
        /// Client test: reproduce the "death landed on the wrong copy" state - the id is recorded
        /// as dead and the enemy is parked at 0 HP without its death having run.
        /// </summary>
        internal static string TestStrandClientMob(int syncId, bool hostSaidZero = false)
        {
            if (!IsClient(LobbySession.NetRef))
                return "ERR client only";
            Mob? mob;
            lock (Sync)
            {
                mob = session.Registry.ResolveTrackedMobBySyncIdLocked(syncId);
                if (mob == null)
                    return "ERR no client enemy with that id";
                if (!session.Registry.TryGetCurrentLevelIdentityTokenLocked(out var generation))
                    return "ERR no level identity";
                session.Lifecycle.MarkDeadLocked(generation, syncId);
                if (hostSaidZero && session.Replication.TryGetTargetLocked(mob, out var t))
                {
                    // The host's last streamed state for this enemy said 0 HP.
                    session.Replication.SetTargetLocked(mob, new ClientMobState(
                        t.X, t.Y, t.Dir, 0, t.MaxLife, t.AnimPayload, t.StatePayload, t.Time, t.Dx, t.Dy, t.ReceivedFrame));
                }
            }
            mob.life = 0;
            return $"OK stranded syncId={syncId} (id marked dead, life=0, death not run)";
        }

        /// <summary>
        /// Client test: a player hit of <paramref name="damage"/> on an enemy, reported to the host
        /// with the same "hit|life|damage" event the damage hook sends after a real weapon hit.
        /// The host applies it (phases, death) and streams the result back.
        /// </summary>
        internal static string TestClientHit(int syncId, int damage, bool burst = false)
        {
            var net = LobbySession.NetRef;
            if (net == null || !IsClient(net))
                return "ERR client only";
            Mob? mob;
            lock (Sync)
                mob = session.Registry.ResolveTrackedMobBySyncIdLocked(syncId);
            if (mob == null)
                return "ERR no client enemy with that id";

            var before = GetMobLifeOrFallback(mob, 0);
            if (!session.Registry.TryGetCurrentLevelIdentityToken(out var identityToken))
                return "ERR no level identity";
            if (burst && (before <= 15 || Bosses.BossSyncHelpers.IsBossMob(mob)))
                return "ERR need a non-boss with more than 15 HP";

            // One ordered MOBEVENT forces the host to consume all three hits in one frame.
            var events = new string[burst ? 3 : 1];
            var life = before;
            for (var i = 0; i < events.Length; i++)
            {
                var amount = System.Math.Min(life, System.Math.Max(1, damage));
                life -= amount;
                events[i] = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"hit|{life}|{amount}");
            }
            // Like a locally lethal hit, the client never runs the death itself: the host decides.
            mob.life = System.Math.Max(1, life);
            lock (Sync)
                session.Replication.ReportLifeLocked(mob, life);

            var update = new NetNode.MobEventUpdate(
                syncId, GetSyncX(mob), GetSyncY(mob), 0, events, BuildMobStateTypeSignature(mob), identityToken);
            net.SendMobEvents(session.Replication.SingleUpdate(update));
            if (life == 0)
            {
                s_testKillMob = mob;
                s_testKillStart = System.Diagnostics.Stopwatch.GetTimestamp();
                s_testKillResult = $"pending id={syncId}";
            }
            return $"OK hit id={syncId} life {before} -> {life}";
        }

        /// <summary>Test: how a client would resolve each player id as this enemy's attack target.</summary>
        internal static string DescribeTargetResolution(int syncId)
        {
            Mob? mob;
            lock (Sync)
                mob = session.Registry.ResolveTrackedMobBySyncIdLocked(syncId);
            if (mob == null)
                return "ERR no enemy with that id";
            var sb = new System.Text.StringBuilder();
            var localId = LobbySession.NetRef?.id ?? 0;
            sb.Append("localId=").Append(localId);
            for (var uid = 1; uid <= 4; uid++)
            {
                sb.Append(" | uid").Append(uid).Append(':');
                dc.Entity? e = null;
                if (uid == localId)
                    e = ModEntry.me;
                else if (ModEntry.TryGetClientIndex(localId, uid, out var index))
                    e = ModEntry.clients[index];
                if (e == null) { sb.Append("none"); continue; }
                bool opp = false, pres = false, direct = false;
                try { opp = mob.isOpponent(e); } catch { }
                try { pres = session.Ai.IsPreservablePlayerCombatTargetEntity(e); } catch { }
                try { direct = session.Ai.TryResolveClientDirectPlayerCombatTarget(mob, uid, out _); } catch { }
                sb.Append(e.GetType().Name).Append(" opp=").Append(opp ? 1 : 0).Append(" pres=").Append(pres ? 1 : 0).Append(" direct=").Append(direct ? 1 : 0);
            }
            return sb.ToString();
        }

        private static Mob? s_testKillMob;
        private static long s_testKillStart;
        private static string s_testKillResult = "none";

        /// <summary>
        /// Client test: after a lethal <see cref="TestClientHit"/>, checks every frame for the
        /// host's confirmed death (the client never runs it on its own) and records how long the
        /// player saw the enemy alive at 1 HP. Read with the "killtime" harness command.
        /// </summary>
        internal static void TestKillTimerFrame()
        {
            var mob = s_testKillMob;
            if (mob == null)
                return;
            var ms = (System.Diagnostics.Stopwatch.GetTimestamp() - s_testKillStart) * 1000.0 /
                     System.Diagnostics.Stopwatch.Frequency;
            bool dead;
            try { dead = mob.destroyed || mob.life <= 0; } catch { dead = true; }
            if (dead || ms > 5000)
            {
                s_testKillResult = string.Create(System.Globalization.CultureInfo.InvariantCulture,
                    $"{(dead ? "confirmed" : "TIMEOUT")} after {ms:0} ms");
                s_testKillMob = null;
            }
        }

        internal static string TestKillTime() => s_testKillResult;
        internal static string DescribeStrandedForDiagnostics() => session.Lifecycle.DescribeStrandedRecoveryForDiagnostics();

        internal static string DescribeRegistryForDiagnostics()
        {
            lock (Sync)
            {
                return string.Create(
                    System.Globalization.CultureInfo.InvariantCulture,
                    $"tracked={session.Registry.Count} withId={session.Registry.MappedCount} hostAbsent={(session.Ai.HostAbsent ? 1 : 0)} hostInOtherLevel={(session.Ai.HostInOtherLevel ? 1 : 0)}");
            }
        }
    }
}
