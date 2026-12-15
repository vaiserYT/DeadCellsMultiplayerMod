using dc.en;
using Serilog;
using static DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobSyncConstants;
using static DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobSyncPrimitives;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    internal sealed partial class MobLifecycle
    {
        private void RememberHostDeathTombstoneLocked(Mob mob, int syncId, double x, double y, int generation)
        {
            if (mob == null || syncId < 0 || generation <= 0)
                return;

            var dir = 0;
            try { dir = NormalizeDir(mob.dir); } catch { }

            var type = string.Empty;
            try { type = BuildMobStateTypeSignature(mob); } catch { }

            var statePayload = string.Empty;
            try { statePayload = session.Replication.BuildHostMobStatePayload(mob); } catch { }

            var tombstone = new HostDeathTombstone
            {
                SyncId = syncId,
                Generation = generation,
                X = x,
                Y = y,
                Dir = dir,
                MaxLife = Math.Max(1, SafeMobMaxLife(mob)),
                Type = type,
                StatePayload = statePayload,
                CreatedFrame = session.Registry.GetCurrentFrame(mob),
                LastSentFrame = -99999.0,
                SendsRemaining = HostAuthoritativeDeathTombstoneResendCount
            };

            _hostDeathTombstonesBySyncId[syncId] = tombstone;
        }

        internal void FlushHostDeathTombstoneResends(NetNode net)
        {
            if (!IsHost(net))
                return;
            if (!session.Registry.TryGetCurrentLevelIdentityToken(out var identityToken))
                return;

            _hostDeathTombstoneScratch.Clear();
            _hostDeathTombstoneRemoveScratch.Clear();
            var frame = session.Registry.GetCurrentFrame(null);
            lock (Sync)
            {
                if (_hostDeathTombstonesBySyncId.Count == 0)
                    return;

                foreach (var pair in _hostDeathTombstonesBySyncId)
                {
                    var t = pair.Value;
                    if (t == null)
                        continue;

                    var expired = t.Generation != identityToken ||
                                  frame - t.CreatedFrame >= HostAuthoritativeDeathTombstoneRetainFrames;
                    if (expired)
                    {
                        _hostDeathTombstoneRemoveScratch.Add(pair.Key);
                        continue;
                    }

                    // Keep the death fence after the retransmission budget runs out.
                    if (t.SendsRemaining > 0 &&
                        frame - t.LastSentFrame >= HostAuthoritativeDeathTombstoneResendIntervalFrames)
                    {
                        t.LastSentFrame = frame;
                        t.SendsRemaining--;
                        _hostDeathTombstoneScratch.Add(t);
                    }
                }

                if (_hostDeathTombstoneRemoveScratch.Count > 0)
                {
                    for (int i = 0; i < _hostDeathTombstoneRemoveScratch.Count; i++)
                        _hostDeathTombstonesBySyncId.Remove(_hostDeathTombstoneRemoveScratch[i]);
                    _hostDeathTombstoneRemoveScratch.Clear();
                }
            }

            if (_hostDeathTombstoneScratch.Count == 0)
                return;

            _hostDeathTombstoneStateScratch.Clear();
            for (int i = 0; i < _hostDeathTombstoneScratch.Count; i++)
            {
                var t = _hostDeathTombstoneScratch[i];
                if (t == null)
                    continue;

                try
                {
                    net.SendMobDie(t.SyncId, t.X, t.Y, t.Generation, t.Type);
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "[MobSync] host tombstone MOBDIE resend failed syncId={SyncId}", t.SyncId);
                }

                _hostDeathTombstoneStateScratch.Add(new NetNode.MobStateSnapshot(
                    t.SyncId,
                    t.X,
                    t.Y,
                    t.Dir,
                    0,
                    t.MaxLife,
                    string.Empty,
                    t.Type,
                    session.Replication.EncodeStatePayloadForWire(t.StatePayload),
                    t.Generation,
                    frame,
                    0.0,
                    0.0));

                if (_hostDeathTombstoneStateScratch.Count >= 32)
                {
                    session.Replication.TrySendHostStatesBatchAsync(net, _hostDeathTombstoneStateScratch);
                    _hostDeathTombstoneStateScratch.Clear();
                }
            }

            if (_hostDeathTombstoneStateScratch.Count > 0)
            {
                session.Replication.TrySendHostStatesBatchAsync(net, _hostDeathTombstoneStateScratch);
                _hostDeathTombstoneStateScratch.Clear();
            }

            _hostDeathTombstoneScratch.Clear();
        }

        internal void FlushPendingClientAuthoritativeDeaths()
        {
            if (!IsClient(LobbySession.NetRef))
                return;

            lock (Sync)
            {
                if (_pendingCulledMobDeaths.Count == 0)
                    return;

                _pendingCulledMobDeathsScratch.Clear();
                _pendingCulledMobDeathsScratch.AddRange(_pendingCulledMobDeaths);
            }

            // A sleeping mob is already hidden. Keep its death pending until wake-up
            // so recovery cannot mistake it for an unhandled zero-life mob.
            foreach (var mob in _pendingCulledMobDeathsScratch)
                TryRunPendingCulledMobDeath(mob);
            _pendingCulledMobDeathsScratch.Clear();
        }

        private void RunAuthoritativeClientDeathNow(Mob mob)
        {
            if (mob == null)
                return;

            try
            {
                if (mob.destroyed)
                    return;
            }
            catch
            {
                return;
            }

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

                var animManager = session.Replication.GetMobAnimManager(mob);
                if (animManager?.stack != null)
                {
                    while (animManager.stack.length > 0)
                        animManager.stack.pop();
                }
            }
            catch
            {
                HideClientDeadGhost(mob);
            }
        }

        private void HideClientDeadGhost(Mob mob)
        {
            if (mob == null)
                return;

            try { mob.life = 0; } catch { }
            try { mob.isOnScreen = false; } catch { }
            try { mob.isOutOfGame = true; } catch { }
            try { mob.lastOutOfGame = true; } catch { }
        }
    }
}
