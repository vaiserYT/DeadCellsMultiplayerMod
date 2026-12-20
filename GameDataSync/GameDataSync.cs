using DeadCellsMultiplayerMod.Interface.ModuleInitializing;
using ModCore.Events;
using dc;
using dc.level;
using dc.pr;
using dc.tool;
using Hashlink.Virtuals;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Threading;
using dc.haxe;
using Rand = dc.libs.Rand;

namespace DeadCellsMultiplayerMod
{
    internal partial class GameDataSync : IEventReceiver, IOnAdvancedModuleInitializing
    {
        static Serilog.ILogger? _log;
        static public int Seed;

        /// <summary>Counts run starts, so a restart on the same seed is still a new world.</summary>
        internal static int RunStartCount { get; private set; }

        static public virtual_baseLootLevel_biome_bonusTripleScrollAfterBC_cellBonus_dlc_doubleUps_eliteRoomChance_eliteWanderChance_flagsProps_group_icon_id_index_loreDescriptions_mapDepth_minGold_mobDensity_mobs_name_nextLevels_parallax_props_quarterUpsBC3_quarterUpsBC4_specificLoots_specificSubBiome_transitionTo_tripleUps_worldDepth_ _isTwitch = default!;
        static public bool _isCustom;
        static public bool _mode;

        static public LaunchMode _launch = default!;
        private static readonly object _sameRunRestartSync = new();
        private static bool _sameRunRestartPending;
        private static int _sameRunRestartSeed;
        private static readonly object _bossRuneLock = new();
        private static int? _remoteBossRune;
        private static int? _hostBossRune;
        private static readonly object _bossRuneHudRefreshLock = new();
        private static int? _pendingBossRuneHudValue;
        private static long _bossRuneHudRefreshUntilTickMs;
        private static long _nextBossRuneHudRefreshTickMs;
        private const long BossRuneHudRefreshDurationMs = 3000;
        private const long BossRuneHudRefreshIntervalMs = 150;
        private static bool _origHeroCosmeticsCaptured;
        private static string? _origHeroSkin;
        private static string? _origHeroHeadSkin;
        private static NetNode? _lastHeroSkinSyncNet;
        private static string? _lastHeroSkinSyncPayload;
        private static NetNode? _lastHeroHeadSkinSyncNet;
        private static string? _lastHeroHeadSkinSyncPayload;

        private static double? _remoteMobsHpMult;
        private static double? _remoteBossesHpMult;
        private static bool _origHpMultipliersSaved;
        private static double _origMobsHpMult;
        private static double _origBossesHpMult;
        private static bool _origBossRuneCaptured;
        private static int _origBossRune;
        private static bool _hasRemoteBossRune;
        private static bool _suppressDeathBroadcast;
        private static readonly object _levelSeedLock = new();
        /// <summary>
        /// Authoritative per-level generation seeds, keyed by level id.
        /// </summary>
        /// <remarks>
        /// This was a single (id, seed) pair, so it could only ever hold the most recent level the
        /// host generated. One run generates several — a biome plus its challenge rooms and
        /// sublevels — and the host's late-join replay sends all of them, so a single pair kept only
        /// the last and the joiner had no seed for the level it was actually loading. Keyed by level
        /// id, each level keeps its own seed and consumption stays per level.
        /// </remarks>
        /// <param name="Level">What the host passed to LevelGen.generate; places rooms, mobs and altars.</param>
        /// <param name="Game">The host's run seed at that moment; a re-rolled level replaces it.</param>
        /// <param name="Curses">Run-wide curse selection, including the next possible destinations.</param>
        public readonly record struct LevelGenerationSeeds(int Level, int Game, CursedBiomes Curses);

        private sealed class RemoteLevelSeedSync
        {
            public double Seed { get; init; }
            public long Seq { get; init; }
            /// <summary>The seed the host passed to LevelGen.generate; places rooms, mobs and altars.</summary>
            public LevelGenerationSeeds? Generation { get; init; }
        }

        private static readonly Dictionary<string, RemoteLevelSeedSync> _remoteLevelSeedsByLevelId = new(StringComparer.Ordinal);
        private static readonly Dictionary<string, long> _lastReceivedLevelSeedSequenceByLevelId = new(StringComparer.Ordinal);
        private static readonly Dictionary<string, long> _lastAppliedLevelSeedSequenceByLevelId = new(StringComparer.Ordinal);
        private const int MaxRemoteLevelSeeds = PortableCore.LevelHistory.Limit;
        private static readonly object _serializerSyncLock = new();
        private static int _remoteSerializerSeq;
        private static int _remoteSerializerUid;
        private static bool _hasRemoteSerializerSync;
        private static bool _hasRemoteSerializerValues;
        private static bool _localSerializerCaptured;
        private static int _localSerializerSeq;
        private static int _localSerializerUid;

        public GameDataSync(Serilog.ILogger log)
        {
            _log = log;
            EventSystem.AddReceiver(this);
        }

        // GameDataSync is used primarily through static hook methods; the historical receiver
        // instance is not constructed by the current bootstrap. Configure its logger explicitly so
        // level-graph capture/send failures are visible instead of becoming silent world desyncs.
        internal static void ConfigureLogger(Serilog.ILogger log)
        {
            _log = log;
        }

        void IOnAdvancedModuleInitializing.OnAdvancedModuleInitializing(ModEntry entry)
        {
            entry.Logger.Information("\x1b[32m[[ModEntry.GameDataSync] Initializing GameDataSync...]\x1b[0m ");
        }


        

        public static void user_hook_new_game(Hook_User.orig_newGame orig,
        User self,
        int lvl,
        virtual_baseLootLevel_biome_bonusTripleScrollAfterBC_cellBonus_dlc_doubleUps_eliteRoomChance_eliteWanderChance_flagsProps_group_icon_id_index_loreDescriptions_mapDepth_minGold_mobDensity_mobs_name_nextLevels_parallax_props_quarterUpsBC3_quarterUpsBC4_specificLoots_specificSubBiome_transitionTo_tripleUps_worldDepth_ isTwitch,
        bool isCustom,
        bool mode,
        LaunchMode gdata)
        {
            var sameRunRestart = TryPeekSameRunRestartSeed(out var restartSeed);

            // User.newGame is also used by a few vanilla in-run paths.  Two cases must never be
            // mistaken for a brand-new multiplayer launch:
            //   1) nested sublevel/Giant-door re-entry while the current world is still live;
            //   2) the native Restart flow after the old world has already been disposed.
            //
            // Case (2) is the important restart crash guard: by the time User.newGame is called,
            // LobbySession._inActualRun may already be false even though RunLaunchCoordinator still
            // owns the committed run in LoadingLevel/Playing.  Generating a fresh seed there used
            // to attempt a second RUNCOMMIT and throw "Cannot commit a host launch while session
            // phase is LoadingLevel", taking down the host and force-disconnecting the client.
            var currentNet = LobbySession.NetRef;

            // A Boss Rush entry is ALSO a newGame raised from inside a live run, so it looks
            // identical to a nested/sublevel re-entry to the checks below. It is not: the door
            // precommits an authoritative seed that both peers must adopt. Letting the bypass
            // swallow it means neither side commits or syncs, each generates its own seed, and the
            // door never progresses because the peers are on different runs.
            var bossRushLaunchPending =
                IsBossRushLaunchKind(GetLaunchKind(gdata)) ||
                (currentNet?.IsHost == true && LobbySession.HasPrecommittedHostBossRushLaunch()) ||
                (currentNet != null && !currentNet.IsHost && LobbySession.HasPendingRemoteBossRushLaunch());

            if (!sameRunRestart &&
                !bossRushLaunchPending &&
                currentNet != null &&
                currentNet.IsAlive &&
                gdata is LaunchMode.NewGame)
            {
                if (LobbySession.IsInActualRun())
                {
                    _log?.Information(
                        "[NetMod][RunLaunch] Bypassing nested User.newGame launch sync inside active run seed={Seed}",
                        lvl);
                    orig(self, lvl, isTwitch, isCustom, mode, gdata);
                    return;
                }

                if (RunLaunchCoordinator.TryGetActiveRunSeedForNativeRestart(out var committedSeed, out var activePhase))
                {
                    restartSeed = committedSeed;
                    BeginSameRunRestart(committedSeed);
                    sameRunRestart = true;

                    _log?.Information(
                        "[NetMod][RunLaunch] Native same-run restart detected from phase={Phase}; reusing committed seed={Seed}",
                        activePhase,
                        committedSeed);

                    // The host is authoritative for restart timing.  This also covers the manual
                    // Restart button, which can bypass QueueHostRestartFromDeath.  A client that
                    // has independently entered the same native restart simply reuses the same
                    // seed; ReceiveHostRunRestart is idempotent with the pending restart state.
                    if (currentNet.IsHost)
                    {
                        try
                        {
                            // Manual/native Restart can bypass LobbySession.QueueHostRestartFromDeath.
                            // Fence the old generated world here as well so the same level id cannot
                            // replay the previous run's seed/graph to a client during the restart.
                            currentNet.ClearCachedGeneratedLevelStateForRestart();
                            ResetGeneratedLevelSyncForRestart();
                            currentNet.SendRunRestart(committedSeed);
                        }
                        catch (Exception ex)
                        {
                            _log?.Warning("[NetMod][RunLaunch] Failed to broadcast native same-run restart: {Message}", ex.Message);
                        }
                    }
                }
            }

            var effectiveStreamEnabled = isCustom;
            var effectiveCustomMode = mode;
            var effectiveLaunch = gdata;
            if (gdata is LaunchMode.NewGame newGame)
            {
                if (sameRunRestart)
                {
                    effectiveCustomMode = ResolveCurrentRunIsCustom();
                    effectiveStreamEnabled = ResolveCurrentRunStreamEnabled();
                    effectiveLaunch = new LaunchMode.NewGame(effectiveCustomMode, effectiveStreamEnabled);
                }
                else if (LobbySession.TryGetAuthoritativePendingNewGameLaunch(out var selectedCustom, out var selectedStreamEnabled))
                {
                    effectiveCustomMode = selectedCustom;
                    effectiveStreamEnabled = selectedStreamEnabled;
                    effectiveLaunch = new LaunchMode.NewGame(selectedCustom, selectedStreamEnabled);
                }
                else
                {
                    // Keep Normal Mode multiplayer runs deterministic unless Custom Mode
                    // explicitly authored a pending launch.
                    effectiveCustomMode = false;
                    effectiveStreamEnabled = false;
                }
            }

            isCustom = effectiveStreamEnabled;
            mode = effectiveCustomMode;
            gdata = effectiveLaunch;

            RunStartCount++;
            Seed = sameRunRestart ? restartSeed : lvl;
            ModEntry.me = null!;
            ModEntry.ResetClientSlots();
            ModEntry.kingInitialized = false;
            ModEntry._ghost = null!;
            ModEntry.ResetHeroCosmeticSendCache();
            ClearPendingBossRuneReloadState();
            _lastHeroSkinSyncNet = null;
            _lastHeroSkinSyncPayload = null;
            _lastHeroHeadSkinSyncNet = null;
            _lastHeroHeadSkinSyncPayload = null;
            var net = LobbySession.NetRef;
            var launchKind = GetLaunchKind(gdata);
            var nativeBossRushLaunch = IsBossRushLaunchKind(launchKind);
            var expectedBossRushLaunch = !sameRunRestart &&
                                         (nativeBossRushLaunch ||
                                          (net?.IsHost == true && LobbySession.HasPrecommittedHostBossRushLaunch()) ||
                                          (net != null && !net.IsHost && LobbySession.HasPendingRemoteBossRushLaunch()));
            if (expectedBossRushLaunch && !nativeBossRushLaunch)
            {
                // Some generated bindings expose the Boss Rush launch variant with a runtime name
                // that does not contain the expected token. The synchronized door precommit is a
                // stronger signal than the local type name, so normalize the wire identity here.
                launchKind = "dc.LaunchMode+BossRush";
            }
            var shouldSynchronizeSeed = !sameRunRestart && (gdata is LaunchMode.NewGame || expectedBossRushLaunch);
            if (net == null || !net.IsAlive)
                RestoreOriginalUserState(self, true);

            if (net != null && net.IsHost)
            {
                var reusedPrecommittedSeed = false;
                var seedSequence = 0;
                if (sameRunRestart)
                {
                    Seed = restartSeed;
                }
                else if (shouldSynchronizeSeed &&
                    LobbySession.TryConsumePrecommittedHostRunSeed(launchKind, out var precommittedSeed, out var precommittedSequence))
                {
                    Seed = precommittedSeed;
                    seedSequence = precommittedSequence;
                    reusedPrecommittedSeed = true;
                    _log?.Information(
                        "[NetMod] Reusing precommitted host seed seq={Sequence} seed={Seed} launch={LaunchKind}",
                        seedSequence,
                        Seed,
                        launchKind);
                }
                else if (shouldSynchronizeSeed && ShouldGenerateFreshHostSeed(gdata))
                {
                    Seed = LobbySession.ForceGenerateServerSeed("NewGame_hook");
                }
                else
                {
                    Seed = lvl;
                }

                SendBossRune(self, net);
                SendSerializerSync(net);
                if (shouldSynchronizeSeed)
                {
                    if (!reusedPrecommittedSeed)
                        seedSequence = LobbySession.RegisterHostRunSeed(Seed, launchKind, "user.newGame");

                    // Commit/ACK/execute is now the authoritative launch barrier. The legacy seed
                    // remains as a migration/debug packet, but cannot make a v0.8.90 client load by itself.
                    //
                    // This runs inside Dead Cells' native User.newGame. Nothing above us catches, so
                    // an exception here does not "fail the co-op launch" - it kills the host process
                    // in the middle of starting or restarting a run, which also force-drops the
                    // client. Degrade to an un-synchronized local launch and say so loudly instead.
                    try
                    {
                        LobbySession.CommitHostRunLaunchFromHook(Seed, seedSequence, launchKind);
                    }
                    catch (Exception ex)
                    {
                        _log?.Error(
                            "[NetMod][RunLaunch] Host launch commit failed seq={Sequence} seed={Seed} launch={LaunchKind}: {Message}",
                            seedSequence,
                            Seed,
                            launchKind,
                            ex.Message);
                        DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI.PushSystemMessage(
                            LobbySession.Localize("Run failed to synchronize with your friend. Please return to the menu and retry."),
                            8.0,
                            1.0);
                    }

                    // Resending the same precommitted sequence is intentional: it refreshes the
                    // host cache and covers a client that completed its handshake during the intro.
                    net.SendSeed(seedSequence, Seed, launchKind);
                    LobbySession.MarkRunLaunchLoading(seedSequence, $"host_user.newGame:{launchKind}");
                }
            }
            else if (net != null)
            {
                if (sameRunRestart)
                {
                    Seed = restartSeed;
                }
                else if (shouldSynchronizeSeed &&
                    LobbySession.TryConsumeNextRemoteRunSeed(out var remoteSeed, out var remoteSequence, out var remoteLaunchKind))
                {
                    Seed = remoteSeed;
                    LobbySession.MarkRunLaunchLoading(remoteSequence, $"client_user.newGame:{remoteLaunchKind}");
                    if (!string.IsNullOrWhiteSpace(remoteLaunchKind) &&
                        !string.Equals(remoteLaunchKind, launchKind, StringComparison.Ordinal))
                    {
                        _log?.Warning(
                            "[NetMod] Host/client launch kind differs for seed seq={Sequence}: host={HostLaunch} client={ClientLaunch}",
                            remoteSequence,
                            remoteLaunchKind,
                            launchKind);
                    }
                }
                else if (LobbySession.TryGetPendingRemoteBossRushSeed(out var authoritativeBossRushSeed))
                {
                    // Authoritative host seed already received but not consumed via the coordinator
                    // (e.g. arrived a frame late). This is still the host's seed, not a local one.
                    Seed = authoritativeBossRushSeed;
                    _log?.Warning(
                        "[NetMod][BossRushSeed] Using already-received authoritative host Boss Rush seed {Seed} (coordinator consume missed)",
                        authoritativeBossRushSeed);
                }
                else if (shouldSynchronizeSeed)
                {
                    // Protocol 17: never silently generate a local Boss Rush / run on the client. The
                    // launch gate (LobbySession.TryBeginLocalBossRushLoad / structured auto-start) is meant
                    // to guarantee the authoritative seed is present before newGame runs, so reaching
                    // here is a hard desync. Keep the native seed only as an unavoidable last resort and
                    // surface it loudly instead of quietly diverging.
                    Seed = lvl;
                    _log?.Error(
                        "[NetMod][BossRushSeed] CRITICAL desync: no authoritative host seed available at newGame (bossRush={BossRush}); refusing to hide the failure. localSeed={LocalSeed}",
                        expectedBossRushLaunch,
                        lvl);
                    DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI.PushSystemMessage(
                        LobbySession.Localize("Run failed to synchronize with your friend. Please return to the menu and retry."),
                        8.0,
                        1.0);
                }
                else
                {
                    // Non-synchronized nested launches (challenge rooms, daily, etc.) are intentionally local.
                    Seed = lvl;
                }
                if (TryGetRemoteBossRune(out var bossRune))
                {
                    ApplyRemoteBossRune(self, bossRune);
                }
                else
                {
                    _log?.Warning("[NetMod] Remote boss rune not received yet");
                }

                CaptureOriginalUserData(self, allowReplaceWhenBetter: true);
            }

            if (expectedBossRushLaunch)
            {
                _log?.Information(
                    "[NetMod][BossRushSeed] Applying authoritative seed role={Role} localSeed={LocalSeed} chosenSeed={ChosenSeed} launch={LaunchKind}",
                    net?.IsHost == true ? "host" : "client",
                    lvl,
                    Seed,
                    launchKind);
                BossSyncDiag.Trace(
                    "bossrush seed applied role={Role} chosenSeed={Seed} localSeed={LocalSeed} launch={Kind}",
                    BossSyncDiag.Role(net),
                    Seed,
                    lvl,
                    launchKind);
            }
            lvl = Seed;
            _isTwitch = isTwitch;
            _isCustom = isCustom;
            _mode = mode;
            _launch = gdata;
            if (net != null) LobbySession.ApplySlotProgress(self);
            self.pickDeathItem();
            SendHeroSkin(self, net);
            SendHeroHeadSkin(self, net);
            if (mode)
            {
                // Custom Mode GameData ctor calls CustomGameData.checkIntegrity(user) which
                // immediately touches user.itemMeta. Main.getGame loads User via Save.tryLoad,
                // so TitleScreen prep alone is not enough on the client auto-start path.
                if (!LobbySession.PrepareUserForCustomModeLaunch(self))
                {
                    _log?.Warning(
                        "[NetMod] Custom Mode newGame: User.itemMeta could not be prepared (role={Role})",
                        net?.IsHost == true ? "host" : "client");
                }
            }

            try
            {
                orig(self, lvl, isTwitch, isCustom, mode, gdata);
            }
            finally
            {
                LobbySession.ClearAuthoritativePendingNewGameLaunch();
                if (sameRunRestart)
                    ClearSameRunRestart();
            }

        }

        private static bool ShouldSynchronizeRunSeed(LaunchMode? launch)
        {
            // The initial full run needs a seed barrier. Boss Rush also needs one: the boss
            // sequence, modifiers and arena order all derive from the launch seed, so without a
            // shared seed each side fights different encounters. The historical double-load race
            // this gate used to prevent came from the client-side reconcile restart firing on an
            // unconsumed nested seed; that restart is now suppressed for Boss Rush kinds in
            // RunLaunchFlow.ReceiveHostRunSeed, so sharing the seed is safe. Challenge rooms, daily
            // modes and other nested launches stay local.
            lock (_sameRunRestartSync)
            {
                if (_sameRunRestartPending)
                    return false;
            }

            return launch is LaunchMode.NewGame || IsBossRushLaunch(launch);
        }

        private static bool ShouldGenerateFreshHostSeed(LaunchMode? launch)
        {
            return launch is LaunchMode.NewGame || IsBossRushLaunch(launch);
        }

        internal static bool IsBossRushLaunch(LaunchMode? launch)
        {
            return IsBossRushLaunchKind(GetLaunchKind(launch));
        }

        /// <summary>
        /// Launch kinds travel on the wire as the runtime type name of the LaunchMode variant
        /// (e.g. "dc.LaunchMode+BossRush"), so a substring check identifies the mode without a
        /// compile-time dependency on the generated binding shape.
        /// </summary>
        internal static bool IsBossRushLaunchKind(string? launchKind)
        {
            return !string.IsNullOrEmpty(launchKind) &&
                   launchKind.Contains("BossRush", StringComparison.OrdinalIgnoreCase);
        }

        private static string GetLaunchKind(LaunchMode? launch)
        {
            if (launch == null)
                return "unknown";

            try
            {
                return launch.GetType().FullName ?? launch.GetType().Name ?? "unknown";
            }
            catch
            {
                return "unknown";
            }
        }

        internal static void BeginSameRunRestart(int seed)
        {
            lock (_sameRunRestartSync)
            {
                _sameRunRestartPending = true;
                _sameRunRestartSeed = seed;
            }
        }

        private static bool TryPeekSameRunRestartSeed(out int seed)
        {
            lock (_sameRunRestartSync)
            {
                if (_sameRunRestartPending)
                {
                    seed = _sameRunRestartSeed;
                    return true;
                }
            }

            seed = 0;
            return false;
        }

        private static void ClearSameRunRestart()
        {
            lock (_sameRunRestartSync)
            {
                _sameRunRestartPending = false;
                _sameRunRestartSeed = 0;
            }
        }

        internal static void CancelSameRunRestart()
        {
            ClearSameRunRestart();
        }

        internal static bool ResolveCurrentRunIsCustom()
        {
            try
            {
                var currentCustomGame = dc.pr.Game.Class.ME?.data?.cgData;
                if (currentCustomGame != null)
                    return true;
            }
            catch
            {
            }

            try
            {
                var mainGameData = dc.Main.Class.ME?.user?.mainGameData;
                if (mainGameData != null)
                    return mainGameData.isCustom;
            }
            catch
            {
            }

            return _isCustom;
        }

        internal static bool ResolveCurrentRunStreamEnabled()
        {
            try
            {
                var game = dc.pr.Game.Class.ME;
                if (game?.data != null)
                    return game.data._twitchMode;
            }
            catch
            {
            }

            if (_launch is LaunchMode.NewGame storedNewGame)
                return storedNewGame.Param1;

            return false;
        }

        internal static LaunchMode BuildSameRunRestartLaunchMode()
        {
            return new LaunchMode.NewGame(ResolveCurrentRunIsCustom(), ResolveCurrentRunStreamEnabled());
        }

        public static bool SwapToOriginalUserData(User user)
        {
            var swapped = false;
            if (_hasRemoteBossRune && _origBossRuneCaptured)
            {
                user.bossRuneActivated = _origBossRune;
                swapped = true;
            }

            return swapped;
        }

        public static bool RestoreOriginalUserState(User user, bool clearRemote)
        {
            var restored = false;
            if (_origBossRuneCaptured)
            {
                user.bossRuneActivated = _origBossRune;
                restored = true;
            }

            ApplyHeroCosmetics(user, _origHeroSkin, _origHeroHeadSkin);

            if (clearRemote)
            {
                _hasRemoteBossRune = false;
                ClearRemoteSerializerState(restoreLocal: true, "restore_original_user");
                lock (_bossRuneLock)
                {
                    _remoteBossRune = null;
                }
                ClearPendingBossRuneReloadState();
                RestoreLocalSerializerSyncIfCaptured();
                _origHeroCosmeticsCaptured = false;
                _origHeroSkin = null;
                _origHeroHeadSkin = null;
                _origBossRuneCaptured = false;
                _origBossRune = 0;
                _lastHeroSkinSyncNet = null;
                _lastHeroSkinSyncPayload = null;
                _lastHeroHeadSkinSyncNet = null;
                _lastHeroHeadSkinSyncPayload = null;
            }

            return restored;
        }

        public static void CaptureOriginalUserData(User user, bool allowReplaceWhenBetter = false)
        {
            if (user != null &&
                (!_origHeroCosmeticsCaptured ||
                 (allowReplaceWhenBetter &&
                  (string.IsNullOrWhiteSpace(_origHeroSkin) || string.IsNullOrWhiteSpace(_origHeroHeadSkin)))))
            {
                _origHeroCosmeticsCaptured = true;
                _origHeroSkin = CleanSkin(user.heroSkin?.ToString());
                _origHeroHeadSkin = CleanSkin(user.heroHeadSkin?.ToString());
            }

            if (user != null && !_origBossRuneCaptured)
            {
                _origBossRuneCaptured = true;
                _origBossRune = user.bossRuneActivated;
            }
        }

        public static void RestoreRemoteUserData(User user)
        {
            if (TryGetRemoteBossRune(out var bossRune))
                ApplyRemoteBossRune(user, bossRune);
        }

        public static void TriggerRemoteDeath()
        {
            MainThreadPump.EnqueueCriticalMainThreadCoalesced("game:remote-death", () =>
            {
                if (ModEntry.IsLocalPlayerDowned())
                    return;

                _suppressDeathBroadcast = true;
                try
                {
                    ModEntry.me?.kill();
                }
                catch
                {
                }
                finally
                {
                    // kill()/onHeroDie normally consumes this synchronously. Never leave a stale
                    // suppression flag behind if the hero vanished or native death handling threw.
                    _suppressDeathBroadcast = false;
                }
            });
        }

        public static bool ConsumeSuppressDeathBroadcast()
        {
            if (!_suppressDeathBroadcast)
                return false;
            _suppressDeathBroadcast = false;
            return true;
        }

        public static void ReceiveLevelSeed(string payload)
        {
            if (string.IsNullOrWhiteSpace(payload))
                return;

            var parts = payload.Split('|');
            if (parts.Length < 2)
                return;

            var levelId = parts[0];
            if (string.IsNullOrWhiteSpace(levelId) || levelId.Length > 128)
                return;

            long sequence = 0;
            string seedText;
            if (parts.Length >= 3 &&
                long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedSequence))
            {
                sequence = parsedSequence;
                seedText = parts[2];
            }
            else
            {
                // Legacy shape: levelId|seed. Protocol 19 peers always send a sequence.
                seedText = parts[1];
            }

            if (!double.TryParse(seedText, NumberStyles.Float, CultureInfo.InvariantCulture, out var seed) ||
                double.IsNaN(seed) || double.IsInfinity(seed))
                return;

            LevelGenerationSeeds? generation = null;
            if (parts.Length > 3)
            {
                if (parts.Length != 8 ||
                    !int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var levelSeed) ||
                    !int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var gameSeed) ||
                    !CursedBiomes.TryParse(parts[5], parts[6], parts[7], out var curses))
                    return;
                generation = new LevelGenerationSeeds(levelSeed, gameSeed, curses);
            }

            lock (_levelSeedLock)
            {
                if (sequence > 0)
                {
                    if (_lastAppliedLevelSeedSequenceByLevelId.TryGetValue(levelId, out var appliedSeq) && sequence <= appliedSeq)
                        return;
                    if (_lastReceivedLevelSeedSequenceByLevelId.TryGetValue(levelId, out var receivedSeq) &&
                        PortableCore.LevelHistory.IsStale(sequence, receivedSeq, _remoteLevelSeedsByLevelId.ContainsKey(levelId)))
                        return;
                    _lastReceivedLevelSeedSequenceByLevelId[levelId] = sequence;
                }

                _remoteLevelSeedsByLevelId[levelId] = new RemoteLevelSeedSync { Seed = seed, Seq = sequence, Generation = generation };
                while (_remoteLevelSeedsByLevelId.Count > MaxRemoteLevelSeeds)
                {
                    var oldest = default(string);
                    foreach (var key in _remoteLevelSeedsByLevelId.Keys)
                    {
                        oldest = key;
                        break;
                    }

                    if (oldest == null)
                        break;
                    _remoteLevelSeedsByLevelId.Remove(oldest);
                }

                Monitor.PulseAll(_levelSeedLock);
            }
        }

        private static bool TryConsumeRemoteLevelSeedLocked(string levelId, Rand rng)
        {
            if (!_remoteLevelSeedsByLevelId.TryGetValue(levelId, out var state) || state == null)
                return false;

            rng.seed = state.Seed;
            _remoteLevelSeedsByLevelId.Remove(levelId);
            if (state.Seq > 0)
                _lastAppliedLevelSeedSequenceByLevelId[levelId] = state.Seq;
            return true;
        }

        public static bool TryApplyRemoteLevelSeed(string levelId, Rand rng)
        {
            if (rng == null || string.IsNullOrWhiteSpace(levelId))
                return false;

            lock (_levelSeedLock)
                return TryConsumeRemoteLevelSeedLocked(levelId, rng);
        }

        /// <summary>
        /// Applies the host-authored level RNG seed, waiting for it when a real network/transition
        /// has not delivered it yet. Protocol-19 seeds carry a monotonic generation sequence so a
        /// delayed packet from a previous visit/restart cannot win the race.
        /// </summary>
        public static bool TryWaitApplyRemoteLevelSeed(string levelId, Rand rng, int timeoutMs)
            => rng != null && !string.IsNullOrWhiteSpace(levelId) &&
               WaitForRemoteLevelSeed(levelId, timeoutMs, () => TryConsumeRemoteLevelSeedLocked(levelId, rng));

        /// <summary>
        /// The seed the host generated this level from. It is read before generation starts and
        /// leaves the level seed in place for the generator's own step.
        /// </summary>
        public static bool TryWaitRemoteGenerationSeeds(string levelId, int timeoutMs, out LevelGenerationSeeds seeds)
        {
            LevelGenerationSeeds? found = null;
            if (!string.IsNullOrWhiteSpace(levelId))
            {
                WaitForRemoteLevelSeed(levelId, timeoutMs, () =>
                {
                    if (!_remoteLevelSeedsByLevelId.TryGetValue(levelId, out var state))
                        return false;
                    found = state.Generation;
                    return true;
                });
            }

            seeds = found ?? default;
            return found.HasValue;
        }

        /// <summary>Runs <paramref name="take"/> under the seed lock until it succeeds or time runs out.</summary>
        private static bool WaitForRemoteLevelSeed(string levelId, int timeoutMs, Func<bool> take)
        {
            var deadline = Environment.TickCount64 + System.Math.Max(0, timeoutMs);
            var nextRequestAt = 0L;

            while (true)
            {
                lock (_levelSeedLock)
                {
                    if (take())
                        return true;
                }

                var now = Environment.TickCount64;
                var remaining = deadline - now;
                if (timeoutMs <= 0 || remaining <= 0)
                    return false;

                if (now >= nextRequestAt)
                {
                    try { LobbySession.NetRef?.RequestLevelSeed(levelId); } catch { }
                    nextRequestAt = now + 1000;
                }

                lock (_levelSeedLock)
                {
                    if (take())
                        return true;
                    Monitor.Wait(_levelSeedLock, (int)System.Math.Min(System.Math.Max(1, remaining), 250));
                }
            }
        }

        public static void SendLevelSeed(string levelId, Rand rng, LevelGenerationSeeds? generation, NetNode? net)
        {
            if (net == null || !net.IsAlive || rng == null || string.IsNullOrWhiteSpace(levelId))
                return;

            LobbySession.PublishInitialLevelSeed(levelId, rng.seed, net);
            SendSerializerSync(net);
            net.SendLevelSeed(levelId, rng.seed, generation);
        }

        public static void ReceiveSerializerSync(string payload)
        {
            if (string.IsNullOrWhiteSpace(payload))
                return;

            var parts = payload.Split('|');
            if (parts.Length < 2)
                return;

            if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var seq))
                return;
            if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var uid))
                return;

            lock (_serializerSyncLock)
            {
                _remoteSerializerSeq = seq;
                _remoteSerializerUid = uid;
                _hasRemoteSerializerSync = true;
                // This flag means the remote identity is LIVE in dc.hxbit.Serializer.Class.
                // Receiving a packet does not install it yet; setting the flag here caused save
                // guards and disconnect cleanup to reason about state that was never applied.
            }
        }

        public static bool TryApplyRemoteSerializerSync()
        {
            int seq;
            int uid;
            lock (_serializerSyncLock)
            {
                if (!_hasRemoteSerializerSync)
                    return false;

                seq = _remoteSerializerSeq;
                uid = _remoteSerializerUid;
            }

            try
            {
                var serializerClass = dc.hxbit.Serializer.Class;
                if (serializerClass == null)
                    return false;

                lock (_serializerSyncLock)
                {
                    if (!_localSerializerCaptured)
                    {
                        _localSerializerSeq = serializerClass.SEQ;
                        _localSerializerUid = serializerClass.UID;
                        _localSerializerCaptured = true;
                    }

                    serializerClass.SEQ = seq;
                    serializerClass.UID = uid;
                    _hasRemoteSerializerValues = true;

                    // Consume only the packet that was actually applied. If a newer packet arrived
                    // while the serializer class was being resolved, leave it pending for the next
                    // level-generation pass instead of silently dropping it.
                    if (_hasRemoteSerializerSync &&
                        _remoteSerializerSeq == seq &&
                        _remoteSerializerUid == uid)
                    {
                        _hasRemoteSerializerSync = false;
                    }
                }

                return true;
            }
            catch
            {
                // Keep the packet pending. Serializer.Class can be temporarily unavailable during
                // startup/teardown and the next safe generation point may still apply it.
                return false;
            }
        }

        public static bool SwapToLocalSerializerSync()
        {
            if (!_localSerializerCaptured)
                return false;

            try
            {
                var serializerClass = dc.hxbit.Serializer.Class;
                if (serializerClass == null)
                    return false;

                if (serializerClass.SEQ == _localSerializerSeq &&
                    serializerClass.UID == _localSerializerUid)
                {
                    return false;
                }

                serializerClass.SEQ = _localSerializerSeq;
                serializerClass.UID = _localSerializerUid;
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Scope that forces the global hxbit serializer identity to THIS machine's captured local
        /// SEQ/UID for the duration of a local persistent save, then restores exactly whatever was
        /// active before - including after an exception, a cancelled launch, a death or a failed
        /// level load, because the restore runs from <see cref="Dispose"/>.
        /// </summary>
        /// <remarks>
        /// Supersedes the manual SwapToLocal/RestoreRemote pair. That pair was correct in itself, but
        /// its callers gated it on the session ROLE, while the remote SEQ/UID installed by
        /// <c>TryApplyRemoteSerializerSync</c> is global and outlives any role bookkeeping. Whenever
        /// role state and serializer state diverge - a disconnect, a kicked host, a failed launch, a
        /// swap that returned false because the serializer class was unavailable, or an exception
        /// during a role transition - the save fell through to the unguarded path and was written
        /// with the host's object-id space.
        ///
        /// This scope keys off the LIVE serializer values instead of role, so it cannot be bypassed
        /// by stale role state, and it is completely inert when the local identity is already active
        /// (host and single-player pay nothing). The previous values are read back from the
        /// serializer itself, so restore is exact regardless of what was installed, and nesting is
        /// harmless.
        /// </remarks>
        public readonly struct LocalSerializerSaveScope : IDisposable
        {
            private readonly bool _applied;
            private readonly int _previousSeq;
            private readonly int _previousUid;
            private readonly bool _restorePrevious;
            private readonly string _reason;

            internal LocalSerializerSaveScope(
                bool applied,
                int previousSeq,
                int previousUid,
                bool restorePrevious,
                string reason)
            {
                _applied = applied;
                _previousSeq = previousSeq;
                _previousUid = previousUid;
                _restorePrevious = restorePrevious;
                _reason = reason ?? string.Empty;
            }

            public void Dispose()
            {
                if (!_applied)
                    return;

                try
                {
                    var serializerClass = dc.hxbit.Serializer.Class;
                    if (serializerClass == null)
                        return;

                    var net = LobbySession.NetRef;
                    var canRestorePrevious =
                        _restorePrevious &&
                        LobbySession.CurrentRole == NetRole.Client &&
                        net != null &&
                        net.IsAlive &&
                        !net.IsHost &&
                        _hasRemoteSerializerValues;

                    if (canRestorePrevious)
                    {
                        serializerClass.SEQ = _previousSeq;
                        serializerClass.UID = _previousUid;
                        _log?.Information(
                            "[NetMod][Save] serializer scope end reason={Reason} action=restore_remote seq={Seq} uid={Uid}",
                            _reason,
                            _previousSeq,
                            _previousUid);
                    }
                    else
                    {
                        // The session ended while the save was running (or stale remote values were
                        // found outside a live client session). Never reinstall those values after a
                        // persistent write; make local identity the permanent post-save state.
                        serializerClass.SEQ = _localSerializerSeq;
                        serializerClass.UID = _localSerializerUid;
                        lock (_serializerSyncLock)
                        {
                            _hasRemoteSerializerSync = false;
                            _hasRemoteSerializerValues = false;
                            _remoteSerializerSeq = 0;
                            _remoteSerializerUid = 0;
                        }
                        _log?.Information(
                            "[NetMod][Save] serializer scope end reason={Reason} action=keep_local seq={Seq} uid={Uid}",
                            _reason,
                            _localSerializerSeq,
                            _localSerializerUid);
                    }
                }
                catch
                {
                }
            }
        }

        /// <summary>
        /// Enters a <see cref="LocalSerializerSaveScope"/>. Returns an inert scope when there is
        /// nothing to correct (no remote identity was ever installed, or the local identity is
        /// already active), so the common single-player and host paths cost nothing.
        /// </summary>
        public static LocalSerializerSaveScope BeginLocalSerializerSaveScope(string reason)
        {
            if (!_localSerializerCaptured)
                return default;

            try
            {
                var serializerClass = dc.hxbit.Serializer.Class;
                if (serializerClass == null)
                    return default;

                var previousSeq = serializerClass.SEQ;
                var previousUid = serializerClass.UID;
                if (previousSeq == _localSerializerSeq && previousUid == _localSerializerUid)
                    return default;

                var net = LobbySession.NetRef;
                var restorePrevious =
                    LobbySession.CurrentRole == NetRole.Client &&
                    net != null &&
                    net.IsAlive &&
                    !net.IsHost &&
                    _hasRemoteSerializerValues;

                serializerClass.SEQ = _localSerializerSeq;
                serializerClass.UID = _localSerializerUid;
                _log?.Information(
                    "[NetMod][Save] serializer scope begin reason={Reason} role={Role} fromSeq={FromSeq} fromUid={FromUid} toSeq={ToSeq} toUid={ToUid}",
                    reason,
                    LobbySession.CurrentRole,
                    previousSeq,
                    previousUid,
                    _localSerializerSeq,
                    _localSerializerUid);
                return new LocalSerializerSaveScope(
                    true,
                    previousSeq,
                    previousUid,
                    restorePrevious,
                    reason);
            }
            catch
            {
                return default;
            }
        }

        /// <summary>
        /// Clears all remote serializer bookkeeping and optionally restores the captured local
        /// identity. This is called by every network/session reset, not only by user-data restore,
        /// because level-graph state can be discarded when no User object is available.
        /// </summary>
        internal static void ClearRemoteSerializerState(bool restoreLocal, string reason)
        {
            if (restoreLocal)
                RestoreLocalSerializerSyncIfCaptured();

            lock (_serializerSyncLock)
            {
                _hasRemoteSerializerSync = false;
                _hasRemoteSerializerValues = false;
                _remoteSerializerSeq = 0;
                _remoteSerializerUid = 0;
            }

            _log?.Information(
                "[NetMod][Serializer] cleared remote state reason={Reason} restoreLocal={RestoreLocal}",
                reason ?? string.Empty,
                restoreLocal);
        }

        public static void SendSerializerSync(NetNode? net)
        {
            if (net == null || !net.IsAlive || !net.IsHost)
                return;

            try
            {
                var serializerClass = dc.hxbit.Serializer.Class;
                if (serializerClass == null)
                    return;

                net.SendSerializerSync(serializerClass.SEQ, serializerClass.UID);
            }
            catch
            {
            }
        }

        internal static int GetBossRuneInt(User? user)
        {
            return user == null ? 0 : GetEffectiveBossRune(user);
        }

        public static void SendBossRune(User self, NetNode? net)
        {
            if (self == null)
                return;

            var bossRune = GetEffectiveBossRune(self);
            lock (_bossRuneLock)
            {
                _hostBossRune = bossRune;
            }

            if (net == null || !net.IsAlive)
                return;

            net.SendBossRune(bossRune);
        }

        public static void ReceiveBossRune(string payload)
        {
            if (string.IsNullOrWhiteSpace(payload))
                return;

            if (!int.TryParse(payload, NumberStyles.Integer, CultureInfo.InvariantCulture, out var bossRune))
            {
                return;
            }

            int? previousRemote;
            lock (_bossRuneLock)
            {
                previousRemote = _remoteBossRune;
                _remoteBossRune = bossRune;
            }
            _hasRemoteBossRune = true;

            var net = LobbySession.NetRef;
            if (net != null && net.IsHost)
                return;

            // Lobby auto-start waits on HasRemoteBossRune; re-arm if seed/exec already arrived.
            LobbySession.NotifyClientLaunchPrerequisiteProgress();

            RequestBossRuneHudRefresh(bossRune);

            // The client must rebuild only when an established remote boss-rune value changes.
            // Treating the first sync as a change causes a redundant startup reload; skipping a real
            // change lets the client load the host graph against stale boss-cell state.
            if (previousRemote.HasValue && previousRemote.Value != bossRune)
                MarkPendingBossRuneReload(bossRune);
            // _log?.Information("[NetMod] Received remote boss rune {BossRune}", bossRune);

            MainThreadPump.EnqueueCriticalMainThreadCoalesced("game:boss-rune-apply", () =>
            {
                try
                {
                    var user = dc.Main.Class.ME?.user;
                    if (user != null)
                    {
                        ApplyRemoteBossRune(user, bossRune);
                        PumpBossRuneHudRefresh();
                    }
                }
                catch
                {
                }

                // The level graph and BOSSRUNE packets may arrive in either order. Re-evaluate after
                // applying the value so the coalesced, throttled reload path can run once both exist.
                try
                {
                    var n = LobbySession.NetRef;
                    if (n != null && n.IsAlive && !n.IsHost)
                        TryScheduleBossRuneReloadForCurrentLevel();
                }
                catch
                {
                }
            });

        }

        public static bool TryGetHostBossRune(out int bossRune)
        {
            lock (_bossRuneLock)
            {
                if (_hostBossRune.HasValue)
                {
                    bossRune = _hostBossRune.Value;
                    return true;
                }
            }

            bossRune = 0;
            return false;
        }

        public static bool TryGetRemoteBossRune(out int bossRune)
        {
            lock (_bossRuneLock)
            {
                if (_remoteBossRune.HasValue)
                {
                    bossRune = _remoteBossRune.Value;
                    return true;
                }
            }

            bossRune = 0;
            return false;
        }

        internal static bool HasRemoteBossRune()
        {
            lock (_bossRuneLock)
            {
                return _remoteBossRune.HasValue;
            }
        }

        internal static void SendCurrentHeroCosmetics(User? user, NetNode? net, bool force = false)
        {
            if (user == null || net == null || !net.IsAlive)
                return;

            if (force)
            {
                _lastHeroSkinSyncNet = null;
                _lastHeroSkinSyncPayload = null;
                _lastHeroHeadSkinSyncNet = null;
                _lastHeroHeadSkinSyncPayload = null;
            }

            SendHeroSkin(user, net);
            SendHeroHeadSkin(user, net);
        }

        public static void SaveOrigHpMultipliers()
        {
            if (_origHpMultipliersSaved)
                return;
            _origMobsHpMult = MultiplayerSettingsStorage.MobsHpMultiplier;
            _origBossesHpMult = MultiplayerSettingsStorage.BossesHpMultiplier;
            _origHpMultipliersSaved = true;
        }

        public static void RestoreOrigHpMultipliers()
        {
            if (!_origHpMultipliersSaved)
                return;
            MultiplayerSettingsStorage.MobsHpMultiplier = _origMobsHpMult;
            MultiplayerSettingsStorage.BossesHpMultiplier = _origBossesHpMult;
            _remoteMobsHpMult = null;
            _remoteBossesHpMult = null;
            _origHpMultipliersSaved = false;
        }

        public static void ReceiveHpMultipliers(string payload)
        {
            if (string.IsNullOrWhiteSpace(payload))
                return;

            var parts = payload.Split('|');
            if (parts.Length < 2)
                return;

            if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var mobsMult))
                return;
            if (!double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var bossesMult))
                return;

            SaveOrigHpMultipliers();
            _remoteMobsHpMult = mobsMult;
            _remoteBossesHpMult = bossesMult;
            MultiplayerSettingsStorage.MobsHpMultiplier = mobsMult;
            MultiplayerSettingsStorage.BossesHpMultiplier = bossesMult;
        }

        public static void ReceiveHeroSkin(string skin)
        {
            
            var cleaned = CleanSkin(skin);
            if (string.IsNullOrWhiteSpace(cleaned))
                cleaned = "PrisonerDefault";

            ModEntry.SetRemoteSkin(cleaned);
            
        }


        public static void ReceiveHeroHeadSkin(string skin)
        {
            var cleaned = CleanSkin(skin);
            if (string.IsNullOrWhiteSpace(cleaned))
                cleaned = "BaseFlame";

            ModEntry.SetRemoteHeadSkin(cleaned);
        }

        private static void SendHeroSkin(User user, NetNode? net)
        {
            if (net == null || !net.IsAlive)
                return;

            try
            {
                var skin = CleanSkin(user?.heroSkin?.ToString());
                if (string.IsNullOrWhiteSpace(skin))
                    skin = "PrisonerDefault";

                if (ReferenceEquals(_lastHeroSkinSyncNet, net) &&
                    string.Equals(_lastHeroSkinSyncPayload, skin, StringComparison.Ordinal))
                {
                    return;
                }

                net.SendHeroSkin(skin);
                _lastHeroSkinSyncNet = net;
                _lastHeroSkinSyncPayload = skin;
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] Failed to send hero skin: {Message}", ex.Message);
            }
        }


        private static void SendHeroHeadSkin(User user, NetNode? net)
        {
            if (net == null || !net.IsAlive)
                return;

            try
            {
                var skin = CleanSkin(user?.heroHeadSkin?.ToString());
                if (string.IsNullOrWhiteSpace(skin))
                    skin = "BaseFlame";

                if (ReferenceEquals(_lastHeroHeadSkinSyncNet, net) &&
                    string.Equals(_lastHeroHeadSkinSyncPayload, skin, StringComparison.Ordinal))
                {
                    return;
                }

                net.SendHeroHeadSkin(skin);
                _lastHeroHeadSkinSyncNet = net;
                _lastHeroHeadSkinSyncPayload = skin;
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] Failed to send hero skin: {Message}", ex.Message);
            }
        }

        private static string CleanSkin(string? skin)
        {
            if (string.IsNullOrEmpty(skin))
                return string.Empty;

            return skin.Replace("|", "/").Replace("\r", string.Empty).Replace("\n", string.Empty);
        }

        private static void ApplyRemoteBossRune(User user, int bossRune)
        {
            CaptureOriginalUserData(user);

            try
            {
                user.br_setActivated(bossRune);
            }
            catch
            {
                user.bossRuneActivated = bossRune;
            }

            try
            {
                var gameData = user.game?.data;
                if (gameData?.cgData != null)
                    gameData.cgData.numBossCells = bossRune;
            }
            catch
            {
            }

            _hasRemoteBossRune = true;
            RequestBossRuneHudRefresh(bossRune);
        }

        internal static void RequestBossRuneHudRefreshFromRemoteState()
        {
            if (TryGetRemoteBossRune(out var bossRune))
                RequestBossRuneHudRefresh(bossRune);
        }

        private static void RequestBossRuneHudRefresh(int bossRune)
        {
            var net = LobbySession.NetRef;
            if (net == null || !net.IsAlive || net.IsHost)
                return;

            var now = Environment.TickCount64;
            lock (_bossRuneHudRefreshLock)
            {
                _pendingBossRuneHudValue = bossRune;
                _bossRuneHudRefreshUntilTickMs = now + BossRuneHudRefreshDurationMs;
                _nextBossRuneHudRefreshTickMs = 0;
            }
        }

        internal static void PumpBossRuneHudRefresh()
        {
            var net = LobbySession.NetRef;
            if (net == null || !net.IsAlive || net.IsHost)
            {
                ClearBossRuneHudRefresh();
                return;
            }

            int bossRune;
            var now = Environment.TickCount64;
            lock (_bossRuneHudRefreshLock)
            {
                if (!_pendingBossRuneHudValue.HasValue)
                    return;
                if (now > _bossRuneHudRefreshUntilTickMs)
                {
                    _pendingBossRuneHudValue = null;
                    return;
                }
                if (_nextBossRuneHudRefreshTickMs != 0 && now < _nextBossRuneHudRefreshTickMs)
                    return;

                bossRune = _pendingBossRuneHudValue.Value;
                _nextBossRuneHudRefreshTickMs = now + BossRuneHudRefreshIntervalMs;
            }

            var user = dc.Main.Class.ME?.user ?? ModEntry.me?._level?.game?.user;
            if (user != null)
            {
                try { user.br_setActivated(bossRune); }
                catch
                {
                    try { user.bossRuneActivated = bossRune; } catch { }
                }

                try
                {
                    var gameData = user.game?.data;
                    if (gameData?.cgData != null)
                        gameData.cgData.numBossCells = bossRune;
                }
                catch
                {
                }
            }

            TryRefreshBossRuneHud(bossRune);
        }

        private static void ClearBossRuneHudRefresh()
        {
            lock (_bossRuneHudRefreshLock)
            {
                _pendingBossRuneHudValue = null;
                _bossRuneHudRefreshUntilTickMs = 0;
                _nextBossRuneHudRefreshTickMs = 0;
            }
        }

        private static void TryRefreshBossRuneHud(int bossRune)
        {
            object? hud = null;
            try { hud = dc.pr.Game.Class.ME?.hud; } catch { }
            if (hud == null)
                return;

            // Re-showing is harmless and makes the vanilla HUD re-evaluate visibility after the
            // boss-cell selector closes. The reflection pass below only touches members whose names
            // explicitly identify the boss-rune/cell display, avoiding a full HUD teardown/rebuild.
            try { dc.pr.Game.Class.ME?.hud?.show(null); } catch { }

            var visited = new HashSet<object>(ReferenceEqualityComparer.Instance);
            RefreshBossRuneHudObject(hud, bossRune, depth: 0, visited);
        }

        private static void RefreshBossRuneHudObject(
            object target,
            int bossRune,
            int depth,
            HashSet<object> visited)
        {
            if (target == null || depth > 2 || !visited.Add(target))
                return;

            var type = target.GetType();
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            foreach (var methodName in BossRuneHudRefreshMethodNames)
            {
                MethodInfo[] methods;
                try
                {
                    methods = type.GetMethods(flags)
                        .Where(m => string.Equals(m.Name, methodName, StringComparison.OrdinalIgnoreCase))
                        .ToArray();
                }
                catch
                {
                    continue;
                }

                foreach (var method in methods)
                {
                    try
                    {
                        var parameters = method.GetParameters();
                        if (parameters.Length == 0)
                        {
                            method.Invoke(target, null);
                            break;
                        }
                        if (parameters.Length == 1 && TryConvertBossRuneValue(bossRune, parameters[0].ParameterType, out var value))
                        {
                            method.Invoke(target, new[] { value });
                            break;
                        }
                    }
                    catch
                    {
                    }
                }
            }

            try
            {
                foreach (var field in type.GetFields(flags))
                {
                    if (!IsBossRuneHudMemberName(field.Name))
                        continue;

                    object? value = null;
                    try { value = field.GetValue(target); } catch { }
                    if (TryConvertBossRuneValue(bossRune, field.FieldType, out var converted))
                    {
                        try { field.SetValue(target, converted); } catch { }
                        continue;
                    }

                    if (value != null && !IsSimpleBossRuneValueType(value.GetType()))
                        RefreshBossRuneHudObject(value, bossRune, depth + 1, visited);
                }
            }
            catch
            {
            }

            try
            {
                foreach (var property in type.GetProperties(flags))
                {
                    if (!IsBossRuneHudMemberName(property.Name) || property.GetIndexParameters().Length != 0)
                        continue;

                    if (property.CanWrite && TryConvertBossRuneValue(bossRune, property.PropertyType, out var converted))
                    {
                        try { property.SetValue(target, converted); } catch { }
                        continue;
                    }

                    if (!property.CanRead)
                        continue;

                    object? value = null;
                    try { value = property.GetValue(target); } catch { }
                    if (value != null && !IsSimpleBossRuneValueType(value.GetType()))
                        RefreshBossRuneHudObject(value, bossRune, depth + 1, visited);
                }
            }
            catch
            {
            }
        }

        private static readonly string[] BossRuneHudRefreshMethodNames =
        {
            "updateBossRune",
            "updateBossRunes",
            "updateBossCells",
            "refreshBossRune",
            "refreshBossRunes",
            "refreshBossCells",
            "updateBossCellDisplay",
            "refreshBossCellDisplay",
            "setBossRune",
            "setBossRunes",
            "setBossCells",
            "setNumBossCells",
            "setBossRuneActivated"
        };

        private static bool IsBossRuneHudMemberName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return false;

            var normalized = name.Replace("_", string.Empty, StringComparison.Ordinal).ToLowerInvariant();
            return normalized.Contains("boss", StringComparison.Ordinal) &&
                   (normalized.Contains("rune", StringComparison.Ordinal) ||
                    normalized.Contains("cell", StringComparison.Ordinal));
        }

        private static bool IsSimpleBossRuneValueType(System.Type type)
        {
            var underlying = Nullable.GetUnderlyingType(type) ?? type;
            return underlying.IsPrimitive || underlying.IsEnum || underlying == typeof(string) || underlying == typeof(decimal);
        }

        private static bool TryConvertBossRuneValue(int bossRune, System.Type targetType, out object? value)
        {
            value = null;
            var underlying = Nullable.GetUnderlyingType(targetType) ?? targetType;
            try
            {
                if (underlying == typeof(int)) value = bossRune;
                else if (underlying == typeof(long)) value = (long)bossRune;
                else if (underlying == typeof(short)) value = (short)bossRune;
                else if (underlying == typeof(byte)) value = (byte)System.Math.Clamp(bossRune, byte.MinValue, byte.MaxValue);
                else if (underlying == typeof(uint)) value = (uint)System.Math.Max(0, bossRune);
                else if (underlying == typeof(ulong)) value = (ulong)System.Math.Max(0, bossRune);
                else if (underlying == typeof(ushort)) value = (ushort)System.Math.Clamp(bossRune, ushort.MinValue, ushort.MaxValue);
                else return false;
                return true;
            }
            catch
            {
                value = null;
                return false;
            }
        }

        private static int GetEffectiveBossRune(User user)
        {
            if (user == null)
                return 0;

            var fallback = ToInt(user.bossRuneActivated);

            // During active runs the currently selected BC is mirrored in cgData.numBossCells (>=0).
            // Prefer that when available so decreases are propagated too.
            try
            {
                var gameData = user.game?.data;
                if (gameData?.cgData != null)
                {
                    var cgBossRune = ToInt(gameData.cgData.numBossCells);
                    if (cgBossRune >= 0)
                        return cgBossRune;
                }
            }
            catch
            {
            }

            try
            {
                var activated = user.br_numActivated();
                // br_numActivated() can return 0 in scoring contexts when cgData is unavailable.
                if (activated == 0 && fallback > 0)
                    return fallback;
                return activated;
            }
            catch
            {
                return fallback;
            }
        }

        private static void RestoreLocalSerializerSyncIfCaptured()
        {
            if (!_localSerializerCaptured)
                return;

            try
            {
                var serializerClass = dc.hxbit.Serializer.Class;
                if (serializerClass == null)
                    return;

                serializerClass.SEQ = _localSerializerSeq;
                serializerClass.UID = _localSerializerUid;
            }
            catch
            {
            }
        }

        private static void ApplyHeroCosmetics(User? user, string? heroSkin, string? heroHeadSkin)
        {
            if (user == null)
                return;

            if (!string.IsNullOrWhiteSpace(heroSkin))
                user.heroSkin = heroSkin.AsHaxeString();

            if (!string.IsNullOrWhiteSpace(heroHeadSkin))
                user.heroHeadSkin = heroHeadSkin.AsHaxeString();
        }

        private static int ToInt(object? value)
        {
            if (value == null)
                return 0;

            if (value is int i)
                return i;

            if (value is bool b)
                return b ? 1 : 0;

            if (value is IConvertible conv)
            {
                try
                {
                    return conv.ToInt32(CultureInfo.InvariantCulture);
                }
                catch { }
            }

            return 0;
        }
    }
}
