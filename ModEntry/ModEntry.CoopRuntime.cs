using dc.en;
using DeadCellsMultiplayerMod.Ghost.GhostBase;
using DeadCellsMultiplayerMod.MultiplayerModUI.Connection;

namespace DeadCellsMultiplayerMod
{
    public partial class ModEntry
    {
        // launchGame queues the replacement. The old hero can still tick (and die
        // again) until Game.onDispose, even if the next run uses the same seed.
        private dc.pr.Game? _restartingWorld;

        internal static bool TeamRestartInProgress => Instance is { } mod &&
            (mod._allDownedGameOverShown || mod._allDownedRestartQueued || mod.IsRestartingWorld(mod.game));

        internal bool IsRestartingWorld(dc.pr.Game? world) =>
            _restartingWorld != null && ReferenceEquals(world, _restartingWorld);

        internal void BeginWorldRestart(dc.pr.Game world) => _restartingWorld = world;

        internal void EndWorldRestart(dc.pr.Game? world)
        {
            if (IsRestartingWorld(world)) _restartingWorld = null;
        }

        internal void PrepareForContinueLaunch()
        {
            DisposeCoopGhostRuntime();
            // A saved map reuses the seed, but may have fewer enemies after
            // the last session. Its remaining roster is a new baseline.
            Mobs.MobsSynchronization.MobsSynchronization.ResetForFullGameDispose("continue_launch");
            // Continue keeps the live net session; discard old-world remote combat work
            // before the next load so stale dive/attack packets cannot replay into it.
            DrainRemoteCombatQueuesAfterLevelChange();
            ResetDoorMarkerState();
            FinishRemoteKingLevelTransition();
            s_remoteKingCreationBlockedUntilTicks = 0;
            s_subLevelRenderGuardArmed = false;
            try { _net?.ClearRemoteRoomMarkers(); } catch { }
            me = null!;
            game = null;
            kingInitialized = false;
            ResetHeroCosmeticSendCache();
            GameDataSync.ClearPendingBossRuneReloadState();
        }

        /// <summary>
        /// After Continue/LoadSave (and any path that clears <see cref="_ghost"/>), recreate the
        /// GhostHero factory and wait for remote coords to spawn a fresh GhostKing on the live level.
        /// </summary>
        private void EnsureCoopRuntimeBootstrap()
        {
            if (_netRole == NetRole.None)
                return;

            var net = _net;
            if (net == null || !TryGetReadyLocalHero(out var localGame, out var localHero))
                return;

            me = localHero;
            me._targetable = true;
            game = localGame;

            if (_ghost != null &&
                (_ghostOwnerHero?.HashlinkPointer != me.HashlinkPointer ||
                 _ghostOwnerGame?.HashlinkPointer != localGame.HashlinkPointer))
            {
                DisposeCoopGhostRuntime();
            }

            if (_ghost == null)
            {
                _ghost = new GhostHero(net.id, localGame, me, Logger, this);
                _ghost.SetLabel(me, LobbySession.Username);
                _ghostOwnerHero = me;
                _ghostOwnerGame = localGame;
                _ghostBootstrapNet = null;
                ResetDoorMarkerState();
                FinishRemoteKingLevelTransition();
                s_remoteKingCreationBlockedUntilTicks = 0;
                try { net.ClearRemoteRoomMarkers(); } catch { }
                Logger.Information(
                    "[NetMod] Coop ghost runtime bootstrapped for continue/level hero={HeroUid} level={LevelId}",
                    me.__uid,
                    me._level?.map?.id?.ToString() ?? "?");
            }

            if (ReferenceEquals(_ghostBootstrapNet, net))
                return;

            _ghostBootstrapNet = net;
            EnsureHeroVisibilityAfterRoomChange(me);
            var currentLevelId = GetCurrentLevelId();
            if (!string.IsNullOrWhiteSpace(currentLevelId))
                SendLevel(currentLevelId);
            SendCurrentRoomTarget(force: true);
            ResetLocalHeroPositionSendCache();
            SendHeroCoords();
            if (me.inventory != null)
                SendEquippedWeapons(me.inventory);
            if (net.IsHost)
                GameDataSync.SendBossRune(localGame.user, net);
            GameDataSync.SendCurrentHeroCosmetics(localGame.user, net);
            MarkDiveNetGuardAfterSpawnOrRoomChange();

            // Immediately rebuild remote kings from any already-buffered peer poses so Continue
            // does not wait for the next movement packet after a still-standing player loads in.
            try { ReceiveGhostCoords(); } catch { }
        }

        private bool TryGetReadyLocalHero(out dc.pr.Game localGame, out Hero localHero)
        {
            localGame = null!;
            localHero = null!;

            var candidateGame = game ?? dc.pr.Game.Class.ME;
            var candidateHero = candidateGame?.hero ?? ModCore.Modules.Game.Instance?.HeroInstance ?? me;
            if (candidateGame == null || candidateHero == null)
                return false;

            if (!IsHeroRuntimeReadyForCoop(candidateGame, candidateHero))
                return false;

            localGame = candidateGame;
            localHero = candidateHero;
            return true;
        }

        private bool IsHeroRuntimeReadyForCoop(dc.pr.Game localGame, Hero hero)
        {
            try
            {
                if (localGame == null || IsRestartingWorld(localGame) || hero == null || hero.destroyed)
                    return false;

                if (localGame.user == null || localGame.data == null || localGame.controller == null)
                    return false;

                var gameHero = localGame.hero;
                // Reload can create multiple managed wrappers for one live HashLink object.
                if (gameHero != null && gameHero.HashlinkPointer != hero.HashlinkPointer)
                    return false;

                var level = hero._level;
                if (level == null || level.map == null)
                    return false;

                if (level.game is { } owner && owner.HashlinkPointer != localGame.HashlinkPointer)
                    return false;

                var currentLevel = localGame.curLevel;
                if (currentLevel != null && currentLevel.map != null)
                {
                    var heroLevelId = level.map.id?.ToString();
                    var currentLevelId = currentLevel.map.id?.ToString();
                    if (!string.IsNullOrWhiteSpace(heroLevelId) &&
                        !string.IsNullOrWhiteSpace(currentLevelId) &&
                        !string.Equals(heroLevelId, currentLevelId, StringComparison.Ordinal))
                    {
                        return false;
                    }
                }

                if (!HasHeroEntityRuntimeInitialized(hero))
                    return false;

                var cooldown = hero.cd;
                if (cooldown == null || cooldown.fastCheck == null)
                    return false;

                return localGame.curCine == null;
            }
            catch
            {
                return false;
            }
        }

        internal static bool HasHeroEntityRuntimeInitialized(Hero? hero)
        {
            try
            {
                return hero != null && hero.awake && hero.initDone;
            }
            catch
            {
                return false;
            }
        }
    }
}
