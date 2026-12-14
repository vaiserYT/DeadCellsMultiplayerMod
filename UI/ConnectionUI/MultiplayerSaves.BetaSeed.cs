namespace DeadCellsMultiplayerMod
{
    /// <summary>
    /// Gives a Beta build the player's existing co-op progress without letting it touch it.
    /// </summary>
    /// <remarks>
    /// Beta builds keep co-op saves in MSave-beta so a test build can never damage a Stable co-op
    /// world. An empty MSave-beta, though, means every tester starts from a blank profile: no
    /// unlocks, no blueprints, no boss cells. So the first time a Beta build reaches the title
    /// screen, each Stable co-op slot is COPIED into the same Beta slot. Stable files are only
    /// read; a Beta slot that already exists is never overwritten. Stable builds do nothing here.
    /// </remarks>
    internal static partial class LobbySession
    {
        private const int SeedSlotCount = 10;
        private static bool s_betaSavesSeeded;
        private static string s_betaSeedReport = string.Empty;

        private static dc.haxe.io.Bytes? TryReadSaveBytes(dc.String path)
        {
            try
            {
                return dc.tool.File.Class.getBytes.Invoke(path);
            }
            catch
            {
                return null;
            }
        }

        internal static string SeedBetaSavesFromStableOnce()
        {
            if (!string.Equals(BuildInfo.Channel, "beta", StringComparison.Ordinal))
                return "separate saves disabled";
            if (s_betaSavesSeeded)
                return "already done: " + s_betaSeedReport;

            var copied = 0;
            var seen = 0;
            var report = new System.Text.StringBuilder();
            for (var slot = 0; slot < SeedSlotCount; slot++)
            {
                try
                {
                    var stable = MakeHLString($"MSave/user_{slot}.dat");
                    var beta = MakeHLString($"{MultiplayerSaveFolderName}/user_{slot}.dat");
                    // File.exists answers true for paths that do not exist (observed: every slot of
                    // both folders), so presence is decided by actually reading the file.
                    var bytes = TryReadSaveBytes(stable);
                    var betaLength = TryReadSaveBytes(beta)?.length ?? 0;
                    report.Append(slot + 1).Append(':').Append(bytes?.length ?? 0).Append('/').Append(betaLength).Append(' ');
                    if (bytes == null || bytes.length <= 0)
                        continue;
                    seen++;
                    if (betaLength > 0)
                        continue;

                    EnsureMultiplayerSaveFolderExists();
                    dc.tool.File.Class.saveBytes.Invoke(beta, bytes);
                    copied++;
                }
                catch (Exception ex)
                {
                    _log?.Warning("[NetMod][Saves] Could not copy co-op slot {Slot} into separate saves: {Message}", slot + 1, ex.Message);
                }
            }

            // Nothing readable yet (save storage not ready this early): try again on the next menu.
            if (seen > 0 || copied > 0)
                s_betaSavesSeeded = true;

            if (copied > 0)
            {
                _log?.Information(
                    "[NetMod][Saves] Copied {Count} Stable co-op slot(s) into {Folder}; the Stable files were only read",
                    copied,
                    MultiplayerSaveFolderName);
            }

            s_betaSeedReport = $"copied={copied} slots: {report}";
            _log?.Information("[NetMod][Saves] Save copy check: {Report}", s_betaSeedReport);
            return s_betaSeedReport;
        }
    }
}
