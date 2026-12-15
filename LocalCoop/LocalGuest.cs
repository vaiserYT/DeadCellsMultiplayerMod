using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Serilog;

namespace DeadCellsMultiplayerMod.LocalCoop;

internal static class LocalGuest
{
    internal static int PickPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    // Profile preparation can copy several GB. Keep it off the render thread.
    // Only the guest starts here. P1 is already running in the current process.
    internal static Process Start(Guid pair, int port, string controls, string guestName, int hostSlot, int guestSlot)
    {
        if (!LocalControls.ValidSlots(hostSlot, guestSlot)) throw new ArgumentException("Different player slots required");
        LobbySession.EnsureMultiplayerSaveFolderExists();
        string mod = Path.GetDirectoryName(ModEntry.Instance!.Info.ModRoot!.GetFilePath("res.pak"))!;
        string game = Path.GetFullPath(Path.Combine(mod, "..", "..", ".."));
        string script = Path.Combine(mod, "Start-LocalCoop.ps1");
        if (!File.Exists(script)) throw new FileNotFoundException("Missing local co-op launcher", script);
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = game,
            RedirectStandardOutput = true, RedirectStandardError = true, WindowStyle = ProcessWindowStyle.Hidden
        };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script,
            "-GameRoot", game, "-GuestPair", pair.ToString(), "-HostPort", port.ToString(),
            "-HostProcessId", Environment.ProcessId.ToString(), "-Controls", controls,
            "-HostSlot", hostSlot.ToString(), "-GuestSlot", guestSlot.ToString(),
            "-SharedStore", LobbySession.GetAbsoluteSavePath(LobbySession.MultiplayerSaveFolderName) })
            start.ArgumentList.Add(arg);
        start.Environment["DCMM_GUEST_NAME"] = guestName;
        if (Tools.TestHarness.Enabled && Environment.GetEnvironmentVariable("DCMM_TEST_PROFILE_ROOT") is { Length: > 0 } root)
        {
            start.ArgumentList.Add("-TestHarness");
            start.ArgumentList.Add("-ProfileRoot");
            start.ArgumentList.Add(root);
        }
        var worker = Process.Start(start) ?? throw new InvalidOperationException("Cannot start local guest");
        worker.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data) && !e.Data.Contains("SteamID") && !e.Data.StartsWith("[DCCMLOGLATEST]")) Log.Warning("[LocalCoop] {Line}", e.Data); };
        // Steam's launcher may own the parent console. Drain the guest stream
        // independently and keep only startup milestones in the host log.
        worker.OutputDataReceived += (_, e) =>
        {
            if (e.Data is { } line && (line.StartsWith("Player 2 ") || line.StartsWith("[DCMM] ")))
                Log.Information("[LocalCoop] {Line}", line);
        };
        worker.BeginOutputReadLine();
        worker.BeginErrorReadLine();
        return worker;
    }
}
