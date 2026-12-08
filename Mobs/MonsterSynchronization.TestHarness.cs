using dc.en;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    /// <summary>Read-only views of the mob registry for Tools/TestHarness.</summary>
    public partial class MobsSynchronization
    {
        internal static int GetSyncIdForDiagnostics(Mob mob)
        {
            if (mob == null)
                return -1;

            lock (Sync)
            {
                return MobToId.TryGetValue(mob, out var id) ? id : -1;
            }
        }

        internal static bool IsClientLocalAuthorityForDiagnostics(Mob mob)
        {
            try
            {
                return IsClient(LobbySession.NetRef) && IsClientLocalAuthority(mob);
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
                mob = ResolveMobBySyncIdLocked(syncId);
            if (mob == null)
                return "ERR no host enemy with that id";
            RunWithSuppressedMobDieSend(() =>
            {
                mob.life = 0;
                mob.onDie();
            });
            lock (Sync)
                RemoveTrackedMobLocked(mob, "test_silent_kill");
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
                mob = ResolveTrackedMobBySyncIdLocked(syncId);
                if (mob == null)
                    return "ERR no client enemy with that id";
                if (!TryGetCurrentLevelIdentityTokenLocked(out var generation))
                    return "ERR no level identity";
                s_clientMobLifecycle.MarkDead(generation, syncId);
                if (hostSaidZero && clientMobTargets.TryGetValue(mob, out var t))
                {
                    // The host's last streamed state for this enemy said 0 HP.
                    clientMobTargets[mob] = new ClientMobState(
                        t.X, t.Y, t.Dir, 0, t.MaxLife, t.AnimPayload, t.StatePayload, t.Time, t.Dx, t.Dy, t.ReceivedFrame);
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
        internal static string TestClientHit(int syncId, int damage)
        {
            var net = LobbySession.NetRef;
            if (net == null || !IsClient(net))
                return "ERR client only";
            Mob? mob;
            lock (Sync)
                mob = ResolveTrackedMobBySyncIdLocked(syncId);
            if (mob == null)
                return "ERR no client enemy with that id";

            var before = GetMobLifeOrFallback(mob, 0);
            var life = System.Math.Max(0, before - System.Math.Max(1, damage));
            // Like a locally lethal hit, the client never runs the death itself: the host decides.
            mob.life = System.Math.Max(1, life);
            lock (Sync)
                clientLastReportedMobLife[mob] = life;

            if (!TryGetCurrentLevelIdentityToken(out var identityToken))
                return "ERR no level identity";
            var hitEvent = string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"hit|{life}|{(double)(before - life):R}");
            var update = new NetNode.MobEventUpdate(
                syncId, GetSyncX(mob), GetSyncY(mob), 0, SingleEvent(hitEvent), BuildMobStateTypeSignature(mob), identityToken);
            net.SendMobEvents(SingleUpdate(update));
            return $"OK hit id={syncId} life {before} -> {life}";
        }

        internal static string DescribeStrandedForDiagnostics() => DescribeStrandedRecoveryForDiagnostics();

        private static bool SafeDestroyed(Mob mob)
        {
            try { return mob.destroyed; } catch { return true; }
        }

        internal static string DescribeRegistryForDiagnostics()
        {
            lock (Sync)
            {
                return string.Create(
                    System.Globalization.CultureInfo.InvariantCulture,
                    $"tracked={trackedMobs.Count} withId={MobToId.Count} hostAbsent={(s_clientHostAbsent ? 1 : 0)} hostInOtherLevel={(s_clientHostInOtherMainLevel ? 1 : 0)}");
            }
        }
    }
}
