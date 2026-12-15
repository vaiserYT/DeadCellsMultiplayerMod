using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using Serilog;

namespace DeadCellsMultiplayerMod.LocalCoop;

internal static class LocalGuest
{
    internal static Task Start(Guid pair, int port, string controls, string guestName, int hostSlot, int guestSlot)
    {
        if (!LocalControls.ValidSlots(hostSlot, guestSlot)) throw new ArgumentException("Different player slots required");
        LobbySession.EnsureMultiplayerSaveFolderExists();
        string store = LobbySession.GetAbsoluteSavePath(LobbySession.MultiplayerSaveFolderName);
        string mod = Path.GetDirectoryName(ModEntry.Instance!.Info.ModRoot!.GetFilePath("res.pak"))!;
        string game = Path.GetFullPath(Path.Combine(mod, "..", "..", ".."));
        var testRoot = Tools.TestHarness.Enabled ? Environment.GetEnvironmentVariable("DCMM_TEST_PROFILE_ROOT") : null;
        bool test = !string.IsNullOrEmpty(testRoot);
        string profiles = test ? Path.GetFullPath(testRoot!) : LocalProfile.DefaultRoot;

        // Keep a separate view until the guest exits. Stop() signals cancellation
        // before disposing the render thread's view, even during a large copy.
        return Task.Run(async () =>
        {
            try
            {
                using var page = MemoryMappedFile.OpenExisting(@"Local\DCMM-" + pair.ToString("N"));
                using var view = page.CreateViewAccessor();
                void Progress(int stage)
                {
                    if (view.ReadInt32(0) != Environment.ProcessId || view.ReadInt32(12) != 0)
                        throw new OperationCanceledException();
                    if (stage > 0) view.Write(SharedWindow.GuestProgress, stage);
                }
                Progress(0);
                var profile = new LocalProfile(game, mod, profiles, Progress);
                using var lease = profile.Acquire();
                var root = profile.Prepare(1, guestSlot, store);
                using var link = new LocalSaveLink(root, store);
                var info = LocalLaunch.Build(root, pair, port, controls, guestName, 1, guestSlot, test, hostSlot: hostSlot);
                Progress(103);
                using var guest = Process.Start(info) ?? throw new InvalidOperationException("Cannot start Player 2");
                Log.Information("[LocalCoop] Player 2 PID {PID}", guest.Id);
                // Drain both pipes independently when Steam owns the host console.
                guest.ErrorDataReceived += (_, e) =>
                {
                    if (!string.IsNullOrWhiteSpace(e.Data) && !e.Data.Contains("SteamID") && !e.Data.StartsWith("[DCCMLOGLATEST]"))
                        Log.Warning("[LocalCoop] {Line}", e.Data);
                };
                guest.BeginOutputReadLine();
                guest.BeginErrorReadLine();
                await guest.WaitForExitAsync().ConfigureAwait(false);
                if (guest.ExitCode != 0) Log.Warning("[LocalCoop] Player 2 exited with code {Code}", guest.ExitCode);
            }
            catch (OperationCanceledException) { Log.Information("[LocalCoop] Preparation cancelled"); }
            catch (Exception ex) { Log.Error(ex, "[LocalCoop] Player 2 launch failed"); }
        });
    }
}
