using System;
using System.Collections.Generic;
using dc.en;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using DeadCellsMultiplayerMod.Tools;
using Serilog;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    /// <summary>
    /// Who drives the enemies a client can see when the host is not there to do it.
    /// </summary>
    /// <remarks>
    /// The host only simulates the level its own hero stands in. A client's enemies are puppets:
    /// brain locked, moved by the host's stream, killed only on the host's confirmation. That is
    /// right while the host is present and wrong the moment the party splits - one player steps
    /// into a shop, a treasure room or a challenge rift, or one of them is a level ahead - because
    /// the player left behind then faces enemies that nobody is simulating: frozen statues that do
    /// not fight back.
    ///
    /// While the host is confirmed to be outside this client's level context, the client's enemies
    /// are handed to the local game: their AI is unlocked, host position/animation is not applied
    /// to them, and their positions are reported to the host so its sleeping copies follow along.
    /// Damage is still reported to the host as before, so kills stay consistent whenever the host
    /// holds a copy of the enemy. Bosses are deliberately left out: their fights are scripted
    /// around the host and are never meant to be fought without it.
    /// </remarks>
    public partial class MobsSynchronization
    {
        /// <summary>The host always holds network id 1.</summary>
        private const int HostUserId = 1;

        /// <summary>The host must be seen elsewhere for this long before enemies are released.</summary>
        private const double ClientHostAbsentConfirmSeconds = 1.5;

        private const double ClientPositionFeedIntervalFrames = 6.0;
        private const double ClientPositionFeedMinMovePx = 2.0;

        /// <summary>Host is confirmed to be in another level or another sub-room than this client.</summary>
        private static volatile bool s_clientHostAbsent;

        /// <summary>Host is in a different main level entirely, so it holds no copy of these enemies.</summary>
        private static volatile bool s_clientHostInOtherMainLevel;

        private static long s_clientHostAbsentSinceTicks;
        private static double s_clientLastPositionFeedFrame = -99999.0;
        private static readonly Dictionary<int, (double X, double Y, int Dir)> s_clientLastFedPositionBySyncId = new();
        private static readonly List<NetNode.MobMoveSnapshot> s_clientPositionFeedScratch = new();

        /// <summary>Client, once per frame: work out whether the host shares this player's level context.</summary>
        private static void UpdateClientHostPresence(NetNode net)
        {
            var absent = false;
            var otherMainLevel = false;
            try
            {
                if (ModEntry.TryGetLocalLevelContext(out var localLevelId, out var localBranch) &&
                    net.TryGetRemoteRoom(HostUserId, out var hostLevelId, out var hostBranch))
                {
                    otherMainLevel = !string.Equals(localLevelId, hostLevelId, StringComparison.Ordinal);
                    absent = otherMainLevel || localBranch != hostBranch;
                }
            }
            catch
            {
                absent = false;
            }

            if (!absent)
            {
                if (s_clientHostAbsent)
                    Log.Information("[MobSync] host is back in this level context; enemies return to host control");

                s_clientHostAbsentSinceTicks = 0;
                s_clientHostAbsent = false;
                s_clientHostInOtherMainLevel = false;
                return;
            }

            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (s_clientHostAbsentSinceTicks == 0)
            {
                s_clientHostAbsentSinceTicks = now;
                return;
            }

            // Both players report their context independently, so during any door or level change
            // they disagree for a moment. Only a disagreement that persists is a real split.
            if (System.Diagnostics.Stopwatch.GetElapsedTime(s_clientHostAbsentSinceTicks, now).TotalSeconds < ClientHostAbsentConfirmSeconds)
                return;

            if (!s_clientHostAbsent)
            {
                Log.Information(
                    "[MobSync] host is not in this level context (otherMainLevel={OtherMain}); enemies here run locally until it returns",
                    otherMainLevel);
            }

            s_clientHostInOtherMainLevel = otherMainLevel;
            s_clientHostAbsent = true;
        }

        private static void ResetClientHostPresence()
        {
            s_clientHostAbsentSinceTicks = 0;
            s_clientHostAbsent = false;
            s_clientHostInOtherMainLevel = false;
            s_clientLastPositionFeedFrame = -99999.0;
            lock (Sync)
            {
                s_clientLastFedPositionBySyncId.Clear();
            }
        }

        /// <summary>
        /// Client: true when this enemy must be simulated by the local game rather than puppeteered -
        /// either the host is away, or the host has no record of this particular enemy at all.
        /// </summary>
        private static bool IsClientLocalAuthority(Mob? mob)
        {
            if (mob == null)
                return false;

            try
            {
                if (BossSyncHelpers.IsBossMob(mob))
                    return false;
            }
            catch
            {
                return false;
            }

            return s_clientHostAbsent || IsClientMobWithoutHostCounterpart(mob);
        }

        /// <summary>
        /// Client: may this enemy die on the local game's say-so, without the host confirming it?
        /// </summary>
        /// <remarks>
        /// Only when no host copy exists to do the confirming: the host is in another main level, or
        /// it never registered this enemy. When the host merely stepped into a sub-room it still
        /// holds a sleeping copy, and the normal report-then-confirm path keeps both games agreeing
        /// on what is dead.
        /// </remarks>
        private static bool MayClientMobDieLocally(Mob mob)
        {
            if (mob == null)
                return false;

            if (s_clientHostAbsent && s_clientHostInOtherMainLevel)
            {
                try { return !BossSyncHelpers.IsBossMob(mob); } catch { return false; }
            }

            return IsClientMobWithoutHostCounterpart(mob);
        }

        /// <summary>
        /// Client: while the host is in a sub-room of the same level, tell it where its sleeping
        /// copies of these enemies have moved, so they are in the right place when it steps back out
        /// instead of every enemy snapping to where the host last saw it.
        /// </summary>
        private static void FlushClientLocalAuthorityPositions(NetNode net)
        {
            if (!s_clientHostAbsent || s_clientHostInOtherMainLevel || IsSyncQuiescedForTransition())
                return;
            if (!TryGetCurrentLevelIdentityToken(out var identityToken))
                return;

            var frame = GetCurrentFrame(null);
            if (frame - s_clientLastPositionFeedFrame < ClientPositionFeedIntervalFrames)
                return;
            s_clientLastPositionFeedFrame = frame;

            s_batchMobsScratch.Clear();
            lock (Sync)
            {
                for (var i = 0; i < trackedMobs.Count; i++)
                {
                    var mob = trackedMobs[i];
                    if (mob != null && MobToId.ContainsKey(mob))
                        s_batchMobsScratch.Add(mob);
                }
            }

            s_clientPositionFeedScratch.Clear();
            var bytes = GetWireLineBaseBytes("MOBPOS|");
            for (var i = 0; i < s_batchMobsScratch.Count; i++)
            {
                var mob = s_batchMobsScratch[i];
                int syncId;
                double x;
                double y;
                int dir;
                try
                {
                    if (mob.destroyed || mob.life <= 0 || IsMobCulledLocally(mob) || BossSyncHelpers.IsBossMob(mob))
                        continue;

                    lock (Sync)
                    {
                        if (!MobToId.TryGetValue(mob, out syncId) || syncId <= 0)
                            continue;
                    }

                    x = GetWorldX(mob);
                    y = GetWorldY(mob);
                    dir = NormalizeDir(mob.dir);
                }
                catch
                {
                    continue;
                }

                lock (Sync)
                {
                    if (s_clientLastFedPositionBySyncId.TryGetValue(syncId, out var last) &&
                        last.Dir == dir &&
                        Math.Abs(last.X - x) < ClientPositionFeedMinMovePx &&
                        Math.Abs(last.Y - y) < ClientPositionFeedMinMovePx)
                    {
                        continue;
                    }

                    s_clientLastFedPositionBySyncId[syncId] = (x, y, dir);
                }

                var move = new NetNode.MobMoveSnapshot(syncId, x, y, dir, string.Empty, identityToken, frame);
                var entryBytes = MobWireCodec.MeasureMobMoveEntryBytes(move, s_clientPositionFeedScratch.Count > 0);
                if (s_clientPositionFeedScratch.Count > 0 && bytes + entryBytes > MobMoveWirePacketByteBudget)
                {
                    net.SendMobPositionFeed(s_clientPositionFeedScratch);
                    s_clientPositionFeedScratch.Clear();
                    bytes = GetWireLineBaseBytes("MOBPOS|");
                }

                s_clientPositionFeedScratch.Add(move);
                bytes += entryBytes;
            }

            if (s_clientPositionFeedScratch.Count > 0)
            {
                net.SendMobPositionFeed(s_clientPositionFeedScratch);
                s_clientPositionFeedScratch.Clear();
            }

            s_batchMobsScratch.Clear();
        }

        /// <summary>
        /// Host: adopt positions a client reports for enemies the host is NOT simulating.
        /// </summary>
        /// <remarks>
        /// The level check is the whole safety story. An enemy in the level the host's hero occupies
        /// is being simulated here, and nothing a client says may move it; only an enemy in a level
        /// the host has stepped out of - which the game is no longer updating - follows the client.
        /// </remarks>
        private static void ConsumeIncomingClientMobPositions(NetNode net)
        {
            if (!net.TryConsumeMobMoves(out var moves))
                return;

            try
            {
                dc.pr.Level? hostLevel = null;
                try { hostLevel = (ModEntry.me ?? ModCore.Modules.Game.Instance?.HeroInstance)?._level; } catch { }
                if (hostLevel == null)
                    return;

                for (var i = 0; i < moves.Count; i++)
                {
                    var move = moves[i];
                    if (!double.IsFinite(move.X) || !double.IsFinite(move.Y))
                        continue;

                    Mob? mob;
                    lock (Sync)
                    {
                        if (!IsPacketGenerationCurrentLocked(move.Generation))
                            continue;
                        if (!IdToMob.TryGetValue(move.Index, out mob) || mob == null)
                            continue;
                    }

                    try
                    {
                        if (mob.destroyed || mob.life <= 0)
                            continue;

                        var mobLevel = mob._level;
                        if (mobLevel == null || ReferenceEquals(mobLevel, hostLevel))
                            continue;
                        if (BossSyncHelpers.IsBossMob(mob))
                            continue;

                        var cellX = move.X / PixelsPerCase;
                        var cellY = move.Y / PixelsPerCase;
                        var cx = (int)Math.Floor(cellX);
                        var cy = (int)Math.Floor(cellY);
                        mob.setPosCase(cx, cy, cellX - cx, cellY - cy);
                        if (move.Dir != 0)
                            mob.dir = move.Dir;
                    }
                    catch (Exception ex)
                    {
                        HookGuard.Report("MobSync.ApplyClientPositionFeed", ex);
                    }
                }
            }
            finally
            {
                NetNode.ReleaseConsumedList(moves);
            }
        }
    }
}
