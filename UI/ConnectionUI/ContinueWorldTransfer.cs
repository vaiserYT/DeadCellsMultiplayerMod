using System.Runtime.CompilerServices;
using Marshal = System.Runtime.InteropServices.Marshal;

namespace DeadCellsMultiplayerMod
{
    /// <summary>
    /// "Continue" in co-op: the joining player loads the HOST's saved world.
    /// </summary>
    /// <remarks>
    /// Continue used to make every player load their own multiplayer save file, on the assumption
    /// that all of them held the same run. They cannot: a joining player is never allowed to write
    /// the co-op world to disk (it is a reconstruction of the host's state, and saving it is what
    /// used to corrupt saves), so their file is always some older, unrelated run. A live session
    /// showed the result plainly - after Continue the host stood in one level layout with one set
    /// of enemies and the other player in a different layout with a different set, no enemy was
    /// linked between the two games, and the next level rebuild froze the joining player for forty
    /// seconds and dropped the session.
    ///
    /// The host's save file is the only real copy of the run, so the host sends it. The joining
    /// player writes it to a scratch file, the game's own loader is pointed at that file for the
    /// duration of the load, and the resulting player data is marked as foreign so that nothing
    /// can ever save it into one of the joining player's own slots.
    ///
    /// The save holds just the host's character. ClientCharacterResume overlays the joining
    /// player's local inventory and stats while activating the game, before the first tick.
    /// </remarks>
    internal static partial class LobbySession
    {
        internal const string HostWorldScratchRelativePath = MultiplayerSaveFolderName + "/host_world.tmp";
        private const int ContinueWorldChunkChars = 8000;
        private const int ContinueWorldMaxBytes = 8 * 1024 * 1024;
        private const long ClientHostWorldLoadMaxMs = 120_000;

        private static readonly object s_continueWorldLock = new();
        private static string? s_incomingWorldId;
        private static string?[]? s_incomingWorldChunks;
        private static int s_incomingWorldReceived;
        private static byte[]? s_hostWorldBytes;
        private static bool s_clientHostWorldLoadActive;
        private static bool s_hostWorldScratchWritten;
        private static long s_clientHostWorldLoadStartedMs;

        private static readonly ConditionalWeakTable<dc.User, object> s_foreignWorldUsers = new();
        private static readonly object s_foreignWorldTag = new();
        // Native gameplay may outlive an unrooted managed User proxy. Keep the
        // deserialized proxy alive through game disposal, including disconnect saves.
        private static dc.User? s_loadedForeignUser;

        // ---------------------------------------------------------------- host

        internal static bool TryResumePeer(Action<string> send)
        {
            // Run only on the game thread. Never load an older save when the game
            // refuses a checkpoint, e.g. while changing biomes.
            try
            {
                var game = dc.pr.Game.Class.ME;
                var id = MUser.GetCurrentCoopId();
                if (game?.curLevel == null || ModEntry.TeamRestartInProgress ||
                    string.IsNullOrWhiteSpace(id) || !dc.Main.Class.ME.writeSave())
                {
                    _log?.Warning("[NetMod][Continue] Current world cannot be saved yet. Toggle ready to retry.");
                    return false;
                }
                if (!TrySendContinueWorldToClients(out var reason, send))
                {
                    _log?.Warning("[NetMod][Continue] Rejoin snapshot failed: {Reason}", reason);
                    return false;
                }
                var intent = RunLaunchCoordinator.GetPendingLaunchIntent();
                var json = Newtonsoft.Json.JsonConvert.SerializeObject(new
                {
                    levelDesc = GetCachedLevelDescSync() ?? new LevelDescSync(),
                    launchAction = PendingLaunchAction.LoadSave.ToString(),
                    launchCustom = intent.Custom, launchStreamEnabled = intent.StreamEnabled,
                    newCoopWorldPrepared = false, coopId = id, hostHasContinueSave = true
                });
                send("GEN|" + json + "\n");
                _log?.Information("[NetMod][Continue] Sent live rejoin snapshot for {Level}", game.curLevel.map.id.ToString());
                return true;
            }
            catch (Exception ex)
            {
                _log?.Warning(ex, "[NetMod][Continue] Rejoin snapshot failed");
                return false;
            }
        }

        /// <summary>
        /// Host: send the selected multiplayer slot's save to every joining player. Must be called
        /// before the launch intent goes out, so the world is complete when they act on it.
        /// </summary>
        internal static bool TrySendContinueWorldToClients(out string reason, Action<string>? target = null)
        {
            reason = string.Empty;
            var net = NetRef;
            if (net == null || !net.IsAlive || !net.IsHost)
                return true; // nobody to send to

            try
            {
                var relativePath = GetMultiplayerSaveRelativeFilePath(null);
                var hlPath = MakeHLString(relativePath);
                if (!dc.tool.File.Class.exists.Invoke(hlPath))
                {
                    reason = "the multiplayer save file does not exist";
                    return false;
                }

                var bytes = dc.tool.File.Class.getBytes.Invoke(hlPath);
                var length = bytes?.length ?? 0;
                if (bytes == null || length <= 0 || length > ContinueWorldMaxBytes)
                {
                    reason = $"the multiplayer save could not be read ({length} bytes)";
                    return false;
                }

                var buffer = new byte[length];
                Marshal.Copy(bytes.b, buffer, 0, length);

                var id = Guid.NewGuid().ToString("N");
                var text = Convert.ToBase64String(buffer);
                var count = (text.Length + ContinueWorldChunkChars - 1) / ContinueWorldChunkChars;
                for (var i = 0; i < count; i++)
                {
                    var start = i * ContinueWorldChunkChars;
                    var size = Math.Min(ContinueWorldChunkChars, text.Length - start);
                    var chunk = text.Substring(start, size);
                    if (target == null) net.SendContinueWorldChunk(id, i, count, chunk);
                    else target(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                        $"CWORLD|{id}|{i}|{count}|{chunk}\n"));
                }

                _log?.Information(
                    "[NetMod][Continue] Sent the host's saved world to joining players ({Bytes} bytes, {Chunks} parts)",
                    length,
                    count);
                return true;
            }
            catch (Exception ex)
            {
                reason = ex.Message;
                return false;
            }
        }

        // -------------------------------------------------------------- client

        internal static void ReceiveContinueWorldChunk(string id, int index, int count, string chunk)
        {
            if (string.IsNullOrEmpty(id) || count <= 0 || count > 4096 || index < 0 || index >= count)
                return;

            lock (s_continueWorldLock)
            {
                if (!string.Equals(s_incomingWorldId, id, StringComparison.Ordinal) ||
                    s_incomingWorldChunks == null ||
                    s_incomingWorldChunks.Length != count)
                {
                    // A new transfer supersedes whatever was held, complete or not.
                    s_incomingWorldId = id;
                    s_incomingWorldChunks = new string?[count];
                    s_incomingWorldReceived = 0;
                    s_hostWorldBytes = null;
                }

                if (s_incomingWorldChunks[index] != null)
                    return;

                s_incomingWorldChunks[index] = chunk ?? string.Empty;
                s_incomingWorldReceived++;
                if (s_incomingWorldReceived < count)
                    return;

                try
                {
                    var bytes = Convert.FromBase64String(string.Concat(s_incomingWorldChunks));
                    if (bytes.Length == 0 || bytes.Length > ContinueWorldMaxBytes)
                        throw new InvalidDataException($"unexpected size {bytes.Length}");

                    s_hostWorldBytes = bytes;
                    _log?.Information(
                        "[NetMod][Continue] Received the host's saved world ({Bytes} bytes)",
                        bytes.Length);
                }
                catch (Exception ex)
                {
                    s_hostWorldBytes = null;
                    _log?.Warning("[NetMod][Continue] The host's saved world did not arrive intact: {Message}", ex.Message);
                }
                finally
                {
                    s_incomingWorldChunks = null;
                    s_incomingWorldReceived = 0;
                }
            }

            lock (Sync)
            {
                SignalClientLaunchProgressLocked();
            }
        }

        internal static bool HasCompleteHostContinueWorld()
        {
            lock (s_continueWorldLock)
            {
                return s_hostWorldBytes != null;
            }
        }

        /// <summary>
        /// Client, just before the loader runs: put the host's world where the loader will read it.
        /// Returns false when there is no host world - the caller must then NOT load anything,
        /// because the only thing left to load is this player's own unrelated save.
        /// </summary>
        internal static bool TryBeginClientHostWorldLoad(out string reason)
        {
            reason = string.Empty;
            byte[]? world;
            lock (s_continueWorldLock)
            {
                world = s_hostWorldBytes;
            }

            if (world == null)
            {
                reason = "the host's saved world has not been received";
                return false;
            }

            try
            {
                EnsureMultiplayerSaveFolderExists();
                var hlBytes = dc.haxe.io.Bytes.Class.alloc.Invoke(world.Length);
                Marshal.Copy(world, 0, hlBytes.b, world.Length);
                dc.tool.File.Class.saveBytes.Invoke(MakeHLString(HostWorldScratchRelativePath), hlBytes);

                lock (s_continueWorldLock)
                {
                    s_clientHostWorldLoadActive = true;
                    s_hostWorldScratchWritten = true;
                    s_clientHostWorldLoadStartedMs = Environment.TickCount64;
                }

                _log?.Information("[NetMod][Continue] Loading the host's saved world instead of the local save");
                return true;
            }
            catch (Exception ex)
            {
                reason = ex.Message;
                return false;
            }
        }

        /// <summary>
        /// True while this client's loader must read the host's world. Self-expiring, so a load
        /// that never completes cannot leave save reads pointed at the scratch file.
        /// </summary>
        internal static bool IsClientHostWorldLoadActive
        {
            get
            {
                lock (s_continueWorldLock)
                {
                    if (!s_clientHostWorldLoadActive)
                        return false;
                    if (Environment.TickCount64 - s_clientHostWorldLoadStartedMs <= ClientHostWorldLoadMaxMs)
                        return true;

                    s_clientHostWorldLoadActive = false;
                    return false;
                }
            }
        }

        internal static void EndClientHostWorldLoad(string why)
        {
            bool wasActive;
            bool scratchWritten;
            lock (s_continueWorldLock)
            {
                wasActive = s_clientHostWorldLoadActive;
                scratchWritten = s_hostWorldScratchWritten;
                s_clientHostWorldLoadActive = false;
                s_hostWorldScratchWritten = false;
                if (wasActive)
                {
                    // Spent: a later Continue gets a fresh copy from the host.
                    s_hostWorldBytes = null;
                }
            }

            // Also covers a load window that ran out on its own timer: the redirect is already
            // off by then, but the scratch copy of the host's save is still on disk.
            if (!wasActive && !scratchWritten)
                return;

            try
            {
                var hlPath = MakeHLString(HostWorldScratchRelativePath);
                if (dc.tool.File.Class.exists.Invoke(hlPath))
                    dc.tool.File.Class.delete.Invoke(hlPath);
            }
            catch
            {
            }

            _log?.Information("[NetMod][Continue] Host world load finished ({Why})", why);
        }

        internal static void ResetContinueWorldTransfer()
        {
            bool loadActive;
            lock (s_continueWorldLock)
            {
                s_incomingWorldId = null;
                s_incomingWorldChunks = null;
                s_incomingWorldReceived = 0;
                s_hostWorldBytes = null;
                loadActive = s_clientHostWorldLoadActive;
            }

            // A scratch copy left behind by a session that ended abruptly (a crash mid-load) would
            // otherwise sit in the save folder for good. Nothing reads it outside a load.
            if (loadActive)
                return;

            try
            {
                var hlPath = MakeHLString(HostWorldScratchRelativePath);
                if (dc.tool.File.Class.exists.Invoke(hlPath))
                    dc.tool.File.Class.delete.Invoke(hlPath);
            }
            catch
            {
            }
        }

        // ------------------------------------------------------- foreign data

        /// <summary>
        /// Player data that came out of another player's save. It may be played with for the
        /// session; it must never be written into one of this player's own save slots.
        /// </summary>
        internal static void MarkForeignWorldUser(dc.User? user)
        {
            if (user == null)
                return;

            try
            {
                s_loadedForeignUser = user;
                s_foreignWorldUsers.AddOrUpdate(user, s_foreignWorldTag);
            }
            catch
            {
            }
        }

        internal static bool IsForeignWorldUser(dc.User? user)
        {
            if (user == null) return false;
            if (s_foreignWorldUsers.TryGetValue(user, out _)) return true;
            var loaded = s_loadedForeignUser;
            if (loaded == null || loaded.HashlinkPointer == 0 ||
                loaded.HashlinkPointer != user.HashlinkPointer) return false;
            s_foreignWorldUsers.AddOrUpdate(user, s_foreignWorldTag);
            return true;
        }

        internal static void ReleaseForeignWorldUser(dc.User? user)
        {
            if (user != null && s_loadedForeignUser is { } loaded &&
                (ReferenceEquals(user, loaded) || user.HashlinkPointer == loaded.HashlinkPointer))
                s_loadedForeignUser = null;
        }
    }
}
