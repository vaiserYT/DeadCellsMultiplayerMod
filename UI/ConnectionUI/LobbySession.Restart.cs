using DeadCellsMultiplayerMod.MultiplayerModUI.Connection;
using DeadCellsMultiplayerMod.Tools;

namespace DeadCellsMultiplayerMod
{
    internal static partial class LobbySession
    {
        internal static void QueueHostRestartFromDeath(string reason)
        {
            var now = DateTime.UtcNow;
            lock (Sync)
            {
                if (_role != NetRole.Host)
                    return;
                if (now < _deathRestartCooldownUntil)
                    return;
                _deathRestartCooldownUntil = now.AddMilliseconds(DeathRestartCooldownMs);
            }

            MainThreadPump.EnqueueCriticalMainThreadCoalesced("game:host-restart", () =>
            {
                var game = ModEntry.Instance?.game;
                if (game?.user == null)
                {
                    _log?.Warning("[NetMod] Skipping host restart ({Reason}): game not ready", reason);
                    return;
                }

                _log?.Information("[NetMod] Host restarting run ({Reason})", reason);
                GameDataSync.ClearPendingBossRuneReloadState();
                GameDataSync.SendBossRune(game.user, NetRef);

                // Drop old generated-level cache before announcing the restart. Otherwise a client
                // revisiting PrisonStart could consume the PREVIOUS run's cached LSEED/LGRAPH while
                // the host was still generating the replacement.
                try { NetRef?.ClearCachedGeneratedLevelStateForRestart(); } catch { }
                GameDataSync.ResetGeneratedLevelSyncForRestart();
                // LoadSave has no launch descriptor and does not initialize the
                // NewGame seed cache. Use the loaded world's seed in that case.
                var seed = RunLaunchCoordinator.GetCurrentHostDescriptor() == null && game.data != null
                    ? game.data.gameSeed
                    : GameDataSync.Seed;
                GameDataSync.BeginSameRunRestart(seed);
                try { NetRef?.SendRunRestart(seed); } catch { }

                var restartLaunch = GameDataSync.BuildSameRunRestartLaunchMode();
                try
                {
                    // Use Dead Cells' normal loading path on the host too. Manually destroying the
                    // Game and immediately calling User.newGame left skin/cine/runtime objects alive
                    // during teardown and was a major source of restart/quit crashes.
                    RestartCurrentWorldWithLoading(game, restartLaunch);
                }
                catch (Exception ex)
                {
                    GameDataSync.CancelSameRunRestart();
                    _log?.Warning("[NetMod] Host loading restart failed: {Message}", ex.Message);
                }
            });
        }

        internal static void RestartCurrentWorldWithLoading(dc.pr.Game game, dc.LaunchMode launchMode)
        {
            var main = dc.Main.Class.ME;
            if (main == null)
                throw new InvalidOperationException("Main is unavailable for restart launch.");

            var mod = ModEntry.Instance;
            mod?.BeginWorldRestart(game);
            try
            {
                ModEntry.ResetDownedPlayersForRestart();
                PrepareCurrentWorldForRestartTransition(game);
                main.launchGame(launchMode, null, null);
            }
            catch
            {
                mod?.EndWorldRestart(game);
                throw;
            }
        }

        internal static void PrepareCurrentWorldForRestartTransition(dc.pr.Game game)
        {
            // A restart tears the world down exactly like a biome transition does, so it needs the
            // same fence: freeze mob sync mutation before the old registries are destroyed, and let
            // the new level's registry commit reopen it. Without this, packets addressed to the
            // run being discarded were still applied while it was being disposed.
            try { DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.QuiesceForLevelTransition(); } catch { }

            try { ModEntry.Instance?.DisposeCoopGhostRuntimeForWorldTeardown(game); } catch { }

            // Client same-run restart tears down PrisonStart via Level.onDispose. Pre-dispose
            // Homunculi / heal hero.controller here so the later native GC pass cannot hit
            // Homunculus.dispose's unconditional hero.controller.manualLock write.
            try { ModEntry.PrepareLevelProcessTeardown(game.curLevel, "client_restart_prepare"); } catch { }

            try
            {
                var cine = game.curCine;
                if (cine != null)
                {
                    try { ModEntry.TryAssignProcessController(cine, game); } catch { }
                    try { cine.destroyed = true; } catch { }
                    try { cine.disposeImmediately(); } catch { }
                    if (ReferenceEquals(game.curCine, cine))
                        game.curCine = null;
                }
            }
            catch
            {
            }

            try
            {
                if (game.controller != null)
                    game.controller.manualLock = false;
            }
            catch
            {
            }
        }

        internal static void QueueClientRestartFromHostSeed(int seed, string reason)
        {
            var connection = NetRef;
            MarkClientRestartPending();
            MainThreadPump.EnqueueCriticalMainThreadCoalesced("game:client-restart", () =>
            {
                if (connection == null || !ReferenceEquals(NetRef, connection) ||
                    !connection.IsAlive || _role != NetRole.Client)
                    return;
                var game = ModEntry.Instance?.game;
                if (game?.user == null)
                {
                    _log?.Warning("[NetMod] Skipping client restart ({Reason}): game not ready", reason);
                    ClearClientRestartPending();
                    lock (Sync)
                    {
                        _seedArrived = true;
                        _autoStartTriggered = false;
                        SignalClientLaunchProgressLocked();
                    }
                    return;
                }

                _log?.Information("[NetMod] Client restarting run from host seed {Seed} ({Reason})", seed, reason);
                GameDataSync.ClearPendingBossRuneReloadState();
                GameDataSync.RestoreRemoteUserData(game.user);
                GameDataSync.ResetGeneratedLevelSyncForRestart();
                GameDataSync.BeginSameRunRestart(seed);
                var restartLaunch = GameDataSync.BuildSameRunRestartLaunchMode();
                try
                {
                    RestartCurrentWorldWithLoading(game, restartLaunch);
                }
                catch (Exception ex)
                {
                    GameDataSync.CancelSameRunRestart();
                    ClearClientRestartPending();
                    _log?.Warning("[NetMod] Client loading restart failed: {Message}", ex.Message);
                }
            });
        }

        internal static void TryProcessPendingClientRestart()
        {
            int seed;
            string reason;
            lock (Sync)
            {
                if (_role != NetRole.Client || !_pendingClientRestartSeed.HasValue)
                    return;

                if (!IsRemoteRunSyncReadyForLaunchLocked())
                    return;

                seed = _pendingClientRestartSeed.Value;
                reason = string.IsNullOrWhiteSpace(_pendingClientRestartReason)
                    ? "host_restart"
                    : _pendingClientRestartReason;
                // TickMenu runs the lobby auto-start check immediately after this method.
                // Keep the restart claim until the replacement hero is ready.
                MarkClientRestartPending();
                _pendingClientRestartSeed = null;
                _pendingClientRestartReason = string.Empty;
                _pendingAutoStart = false;
                _autoStartTriggered = false;
            }

            QueueClientRestartFromHostSeed(seed, reason);
        }
    }
}
