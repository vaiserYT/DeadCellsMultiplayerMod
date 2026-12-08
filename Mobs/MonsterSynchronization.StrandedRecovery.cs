using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using dc.en;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using Serilog;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    /// <summary>
    /// Repairs "lobotomized" enemies: enemies that stop moving and stop taking damage after a
    /// kill elsewhere in the room.
    /// </summary>
    /// <remarks>
    /// Two different broken states look the same to the player:
    ///
    /// 1. A stranded death. The enemy is at 0 HP but its death never ran, so it is no longer
    ///    fighting, ignores hits and never despawns. Most often a host death landed on a different
    ///    local copy and the real copy was then refused its own death.
    ///
    /// 2. An orphan puppet. A client's enemy is driven by the host's copy. If the host's copy is
    ///    gone and its death never reached this client, the puppet keeps its last position and its
    ///    last host HP: it never moves and every hit is undone by the next HP update.
    ///
    /// Both games run a stranded-death watchdog. The client also asks the host about any awake
    /// puppet it has heard nothing about for a while: the host answers with a fresh state when it
    /// still has the enemy and with a death when it does not.
    /// </remarks>
    public partial class MobsSynchronization
    {
        private const double StrandedDeathGraceSeconds = 2.0;
        private const double OrphanQuietSeconds = 4.0;
        private const double OrphanQueryIntervalSeconds = 5.0;
        private const int StrandedScanIntervalFrames = 15;
        private const int MobQueryMaxIdsPerLine = 24;

        private static readonly ConditionalWeakTable<Mob, object> s_vanillaDeathRanMobs = new();
        private static readonly object s_vanillaDeathMarker = new();

        private static readonly Dictionary<Mob, long> s_strandedSinceTicks = new(ReferenceEqualityComparer.Instance);
        private static readonly Dictionary<Mob, (double ReceivedFrame, long SinceTicks)> s_clientHostFreshness = new(ReferenceEqualityComparer.Instance);
        private static readonly Dictionary<int, long> s_clientLastMobQueryTicks = new();
        private static readonly List<Mob> s_strandedScanScratch = new();
        private static readonly List<(int Id, double X, double Y, string Type)> s_mobQueryScratch = new();
        private static readonly ConcurrentQueue<(int SenderId, int Generation, string Payload)> s_hostIncomingMobQueries = new();
        private static readonly List<NetNode.MobStateSnapshot> s_mobQueryEchoScratch = new();

        private static int s_strandedScanFrameCounter;

        internal static int StrandedDeathsCompleted;
        internal static int StrandedLivesRestored;
        internal static int MobQueriesSent;
        internal static int MobQueryOrphansReported;
        internal static int MobQueryRefreshes;

        private static void MarkVanillaDeathRan(Mob? mob)
        {
            if (mob == null)
                return;
            try
            {
                s_vanillaDeathRanMobs.AddOrUpdate(mob, s_vanillaDeathMarker);
            }
            catch
            {
            }
        }

        private static bool HasVanillaDeathRun(Mob? mob) =>
            mob != null && s_vanillaDeathRanMobs.TryGetValue(mob, out _);

        private static void ResetStrandedRecoveryLocked()
        {
            s_strandedSinceTicks.Clear();
            s_clientHostFreshness.Clear();
            s_clientLastMobQueryTicks.Clear();
            s_strandedScanFrameCounter = 0;
            while (s_hostIncomingMobQueries.TryDequeue(out _))
            {
            }
        }

        // ------------------------------------------------------------------ both roles

        /// <summary>Main thread, every frame. Cheap: the scan itself runs every few frames.</summary>
        private static void RunStrandedMobRecovery(NetNode net)
        {
            try
            {
                if (IsHost(net))
                    ProcessHostMobQueries(net);

                if (++s_strandedScanFrameCounter < StrandedScanIntervalFrames)
                    return;
                s_strandedScanFrameCounter = 0;

                if (IsSyncQuiescedForTransition())
                    return;

                ScanForStrandedMobs(net);
            }
            catch (Exception ex)
            {
                Log.Warning("[MobSync] stranded-enemy recovery failed: {Message}", ex.Message);
            }
        }

        private static void ScanForStrandedMobs(NetNode net)
        {
            var isClient = IsClient(net);
            var now = Stopwatch.GetTimestamp();
            var graceTicks = (long)(Stopwatch.Frequency * StrandedDeathGraceSeconds);
            var quietTicks = (long)(Stopwatch.Frequency * OrphanQuietSeconds);
            var queryTicks = (long)(Stopwatch.Frequency * OrphanQueryIntervalSeconds);

            s_strandedScanScratch.Clear();
            lock (Sync)
            {
                for (var i = 0; i < trackedMobs.Count; i++)
                {
                    var mob = trackedMobs[i];
                    if (mob != null)
                        s_strandedScanScratch.Add(mob);
                }

                PruneDeadKeysLocked(s_strandedSinceTicks);
                PruneDeadKeysLocked(s_clientHostFreshness);
            }

            s_mobQueryScratch.Clear();
            for (var i = 0; i < s_strandedScanScratch.Count; i++)
            {
                var mob = s_strandedScanScratch[i];
                bool destroyed;
                int life;
                bool isBoss;
                try
                {
                    destroyed = mob.destroyed || mob._level == null;
                    life = mob.life;
                    isBoss = BossSyncHelpers.IsBossMob(mob);
                }
                catch
                {
                    continue;
                }

                // Bosses have their own death watchdog and their phases legitimately sit at 0 HP.
                if (destroyed || isBoss)
                    continue;

                if (life <= 0 && !HasVanillaDeathRun(mob))
                {
                    HandleStrandedZeroLifeMob(mob, isClient, now, graceTicks);
                }
                else
                {
                    lock (Sync)
                        s_strandedSinceTicks.Remove(mob);
                }

                if (isClient && life > 0)
                    CollectOrphanQueryCandidate(mob, now, quietTicks, queryTicks);
            }

            s_strandedScanScratch.Clear();

            if (isClient && s_mobQueryScratch.Count > 0)
                SendClientMobQueries(net);
        }

        private static void PruneDeadKeysLocked<TValue>(Dictionary<Mob, TValue> map)
        {
            if (map.Count == 0)
                return;

            List<Mob>? remove = null;
            foreach (var key in map.Keys)
            {
                var gone = true;
                try { gone = key.destroyed; } catch { }
                if (gone)
                    (remove ??= new List<Mob>()).Add(key);
            }

            if (remove == null)
                return;
            for (var i = 0; i < remove.Count; i++)
                map.Remove(remove[i]);
        }

        private static void HandleStrandedZeroLifeMob(Mob mob, bool isClient, long now, long graceTicks)
        {
            // A death deferred until a culled enemy wakes is working as designed while it sleeps.
            if (isClient && IsMobCulledLocally(mob))
            {
                lock (Sync)
                {
                    if (s_pendingCulledMobDeaths.Contains(mob))
                    {
                        s_strandedSinceTicks.Remove(mob);
                        return;
                    }
                }
            }

            long since;
            lock (Sync)
            {
                if (!s_strandedSinceTicks.TryGetValue(mob, out since))
                {
                    s_strandedSinceTicks[mob] = now;
                    return;
                }
            }

            if (now - since < graceTicks)
                return;

            lock (Sync)
                s_strandedSinceTicks.Remove(mob);

            var syncId = -1;
            TryGetMobSyncId(mob, out syncId);
            var type = SafeMobType(mob);

            if (isClient)
            {
                // The client parks an enemy at 0 HP after its own lethal hit and waits for the host.
                // If the host's latest word is that the enemy is alive, that wait simply ended
                // without an answer: take the host's HP back instead of killing a living enemy.
                var hostLife = 0;
                var hostFresh = false;
                var idDead = false;
                lock (Sync)
                {
                    // The host already declared this id dead: whatever HP it last streamed is
                    // history, so this copy must die rather than be revived.
                    idDead = syncId > 0 &&
                             TryGetCurrentLevelIdentityTokenLocked(out var generation) &&
                             s_clientMobLifecycle.IsDead(generation, syncId);

                    if (!idDead && clientMobTargets.TryGetValue(mob, out var target) && target.Life > 0)
                    {
                        hostLife = target.Life;
                        hostFresh = s_clientHostFreshness.TryGetValue(mob, out var fresh) &&
                                    Stopwatch.GetElapsedTime(fresh.SinceTicks).TotalSeconds < OrphanQuietSeconds;
                    }
                }

                if (hostLife > 0 && hostFresh && !IsClientLocalAuthority(mob))
                {
                    try { mob.life = hostLife; } catch { }
                    lock (Sync)
                        clientPendingSuppressedMobDies.Remove(mob);
                    TryUnlockClientMobAiAuthority(mob);
                    StrandedLivesRestored++;
                    Log.Information(
                        "[MobSync] enemy syncId={SyncId} type={Type} was stuck at 0 HP waiting for the host; restored host HP {Life}",
                        syncId,
                        type,
                        hostLife);
                    return;
                }
            }

            Log.Warning(
                "[MobSync] enemy syncId={SyncId} type={Type} was stuck at 0 HP without dying; completing its death ({Role})",
                syncId,
                type,
                isClient ? "client" : "host");

            CompleteStrandedDeath(mob, isClient);
        }

        private static void CompleteStrandedDeath(Mob mob, bool isClient)
        {
            try
            {
                if (isClient)
                {
                    // A sleeping enemy dies when it next wakes, through the same deferred path
                    // the host's own deaths use; running vanilla death on it now is unsafe.
                    if (TryDeferCulledClientMobDeath(mob))
                    {
                        StrandedDeathsCompleted++;
                        return;
                    }

                    TryWakeMobForForcedSimulation(mob);
                    RunWithAuthoritativeClientMobDie(mob, () =>
                    {
                        RunWithSuppressedMobDieSend(() =>
                        {
                            mob.life = 0;
                            mob.onDie();
                        });
                    });
                }
                else
                {
                    // Host: the normal death path, so the death is broadcast like any other.
                    TryWakeMobForForcedSimulation(mob);
                    mob.life = 0;
                    mob.onDie();
                }

                StrandedDeathsCompleted++;
            }
            catch (Exception ex)
            {
                Log.Warning("[MobSync] completing a stranded enemy death failed: {Message}", ex.Message);
                try
                {
                    mob.isOutOfGame = true;
                    mob.isOnScreen = false;
                }
                catch
                {
                }
            }
        }

        private static string SafeMobType(Mob mob)
        {
            try { return BuildMobStateTypeSignature(mob); } catch { return string.Empty; }
        }

        // ------------------------------------------------------------------ client: orphan query

        private static void CollectOrphanQueryCandidate(Mob mob, long now, long quietTicks, long queryTicks)
        {
            // Only puppets the host is supposed to be driving, and only ones the player can see:
            // a sleeping enemy far away is quiet because nothing is happening to it.
            if (s_clientHostAbsent || IsClientLocalAuthority(mob))
                return;
            if (!TryGetMobSyncId(mob, out var syncId) || syncId <= 0)
                return;

            bool awake;
            try { awake = mob.isOnScreen && !IsMobCulledLocally(mob); } catch { awake = false; }

            double receivedFrame = double.NaN;
            lock (Sync)
            {
                if (clientMobTargets.TryGetValue(mob, out var target))
                    receivedFrame = target.ReceivedFrame;

                if (!s_clientHostFreshness.TryGetValue(mob, out var fresh) ||
                    !fresh.ReceivedFrame.Equals(receivedFrame))
                {
                    s_clientHostFreshness[mob] = (receivedFrame, now);
                    return;
                }

                if (!awake || now - fresh.SinceTicks < quietTicks)
                    return;
                if (s_clientLastMobQueryTicks.TryGetValue(syncId, out var last) && now - last < queryTicks)
                    return;
                if (s_mobQueryScratch.Count >= MobQueryMaxIdsPerLine * 4)
                    return;

                s_clientLastMobQueryTicks[syncId] = now;
            }

            s_mobQueryScratch.Add((syncId, GetSyncX(mob), GetSyncY(mob), SafeMobType(mob)));
        }

        private static void SendClientMobQueries(NetNode net)
        {
            if (!TryGetCurrentLevelIdentityToken(out var generation))
            {
                s_mobQueryScratch.Clear();
                return;
            }

            var sb = new StringBuilder();
            var inLine = 0;
            for (var i = 0; i < s_mobQueryScratch.Count; i++)
            {
                var q = s_mobQueryScratch[i];
                if (inLine > 0)
                    sb.Append(';');
                sb.Append(q.Id.ToString(CultureInfo.InvariantCulture)).Append(',')
                  .Append(q.X.ToString("0.#", CultureInfo.InvariantCulture)).Append(',')
                  .Append(q.Y.ToString("0.#", CultureInfo.InvariantCulture)).Append(',')
                  .Append(EncodeQueryType(q.Type));
                inLine++;

                if (inLine >= MobQueryMaxIdsPerLine || i == s_mobQueryScratch.Count - 1)
                {
                    net.SendMobQuery(generation, sb.ToString());
                    MobQueriesSent += inLine;
                    sb.Clear();
                    inLine = 0;
                }
            }

            Log.Information("[MobSync] asked the host about {Count} quiet enemies", s_mobQueryScratch.Count);
            s_mobQueryScratch.Clear();
        }

        private static string EncodeQueryType(string type) =>
            (type ?? string.Empty).Replace('|', '~').Replace(',', '_').Replace(';', '_');

        private static string DecodeQueryType(string type) => (type ?? string.Empty).Replace('~', '|');

        // ------------------------------------------------------------------ host: answer queries

        /// <summary>Network thread: a client asks about enemies it has not heard about.</summary>
        internal static void ReceiveClientMobQuery(int senderId, int generation, string payload)
        {
            if (string.IsNullOrEmpty(payload) || s_hostIncomingMobQueries.Count > 64)
                return;
            s_hostIncomingMobQueries.Enqueue((senderId, generation, payload));
        }

        private static void ProcessHostMobQueries(NetNode net)
        {
            if (s_hostIncomingMobQueries.IsEmpty)
                return;
            if (!TryGetCurrentLevelIdentityToken(out var currentGeneration))
            {
                while (s_hostIncomingMobQueries.TryDequeue(out _))
                {
                }
                return;
            }

            s_mobQueryEchoScratch.Clear();
            while (s_hostIncomingMobQueries.TryDequeue(out var query))
            {
                // A query from another level (or the previous one) says nothing about this one.
                if (query.Generation != currentGeneration)
                    continue;

                var entries = query.Payload.Split(';', StringSplitOptions.RemoveEmptyEntries);
                for (var i = 0; i < entries.Length; i++)
                {
                    var f = entries[i].Split(',');
                    if (f.Length < 4 ||
                        !int.TryParse(f[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var syncId) ||
                        syncId <= 0 ||
                        !double.TryParse(f[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var x) ||
                        !double.TryParse(f[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var y))
                    {
                        continue;
                    }

                    Mob? mob;
                    var alive = false;
                    lock (Sync)
                    {
                        mob = ResolveMobBySyncIdLocked(syncId);
                        if (mob != null)
                        {
                            try { alive = !mob.destroyed && mob.life > 0; } catch { alive = false; }
                            if (alive)
                            {
                                RequestAuthoritativeHitReconcileLocked(mob, syncId, "client_quiet_query");
                                MobQueryRefreshes++;
                            }
                        }
                    }

                    if (alive)
                        continue;

                    // Mapped but at 0 HP: the host's own watchdog finishes it and that death is
                    // broadcast normally. Nothing mapped: the client holds an enemy this game no
                    // longer has. Tell it to die, exactly like the ghost-hit despawn echo.
                    if (mob != null)
                        continue;

                    s_mobQueryEchoScratch.Add(new NetNode.MobStateSnapshot(
                        syncId,
                        x,
                        y,
                        0,
                        0,
                        0,
                        string.Empty,
                        DecodeQueryType(f[3]),
                        string.Empty,
                        currentGeneration));
                    MobQueryOrphansReported++;
                    Log.Warning(
                        "[MobSync] client {Sender} still has enemy syncId={SyncId} type={Type} that the host no longer has; telling it to die",
                        query.SenderId,
                        syncId,
                        DecodeQueryType(f[3]));
                }
            }

            if (s_mobQueryEchoScratch.Count > 0)
            {
                try
                {
                    net.SendMobStates(new List<NetNode.MobStateSnapshot>(s_mobQueryEchoScratch));
                }
                catch (Exception ex)
                {
                    Log.Warning("[MobSync] sending orphan despawns failed: {Message}", ex.Message);
                }
                s_mobQueryEchoScratch.Clear();
            }
        }

        internal static string DescribeStrandedRecoveryForDiagnostics() =>
            string.Create(
                CultureInfo.InvariantCulture,
                $"strandedDeaths={StrandedDeathsCompleted} livesRestored={StrandedLivesRestored} queriesSent={MobQueriesSent} " +
                $"orphansReported={MobQueryOrphansReported} refreshes={MobQueryRefreshes}");
    }
}
