using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace DeadCellsMultiplayerMod.LocalCoop;

internal static class LocalLaunch
{
    internal static int PickPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    internal static ProcessStartInfo Build(string root, Guid pair, int port, string controls, string name,
        int seat, int slot, bool test, string layout = "single", string run = "lobby", int? hostSlot = null)
    {
        if (hostSlot.HasValue && (seat != 1 || !LocalControls.ValidSlots(hostSlot.Value, slot)))
            throw new ArgumentException("Different player slots required");
        var device = controls switch
        {
            "keyboard" => seat == 0 ? Device.KeyboardLeft : Device.KeyboardRight,
            "mixed" => seat == 0 ? Device.KeyboardLeft : Device.Pad1,
            "pads" => seat == 0 ? Device.Pad1 : Device.Pad2,
            _ => throw new ArgumentException("Unknown local controls")
        };
        var info = new ProcessStartInfo(Path.Combine(root, LocalProfile.Startup))
        {
            WorkingDirectory = root, UseShellExecute = false,
            CreateNoWindow = hostSlot.HasValue || test,
            WindowStyle = hostSlot.HasValue || test ? ProcessWindowStyle.Hidden : ProcessWindowStyle.Normal,
            RedirectStandardOutput = hostSlot.HasValue, RedirectStandardError = hostSlot.HasValue
        };
        var env = info.Environment;
        env["DCCM_MDK_ROOT"] = Path.Combine(root, @"coremod\core\mdk");
        env["DCCM_MDK_BIN_ROOT"] = Path.Combine(root, @"coremod\core\mdk\tools\");
        env["_DCCM_Core_Host_Root"] = Path.Combine(root, @"coremod\core\host\");
        env["DEAD_CELLS_GAME_PATH"] = root;
        env["DCCM_ROOT"] = Path.Combine(root, "coremod");
        env["TEMP"] = env["TMP"] = Path.Combine(root, "temp");
        env["DCCM_SAVE_SLOT"] = slot.ToString();
        env["DCMM_LOCAL_PAIR"] = pair.ToString();
        env["DCMM_LOCAL_PORT"] = port.ToString();
        env["DCMM_LOCAL_DEVICE"] = device.ToString();
        env["DCMM_LOCAL_SEAT"] = seat.ToString();
        env["DCMM_LOCAL_NAME"] = name;
        env["DCMM_LOCAL_LAYOUT"] = layout;
        env["DCMM_LOCAL_RUN"] = run;
        env.Remove("DCMM_TEST_PROFILE_ROOT");
        env.Remove("DCMM_PARENT_PID");
        env.Remove("DCMM_HOST_SLOT");
        if (hostSlot.HasValue)
        {
            env["DCMM_PARENT_PID"] = Environment.ProcessId.ToString();
            env["DCMM_HOST_SLOT"] = hostSlot.Value.ToString();
        }
        env["DCCM_TEST_HARNESS"] = env["DCCM_CONTROL_API"] = test ? "1" : "0";
        env["DCCM_CONTROL_API_BIND_ANY"] = "0";
        env["DCCM_CONTROL_API_PORT"] = (8790 + seat).ToString();
        env["DCCM_TEST_STEAM"] = "0";
        env["DCCM_NET_SIM"] = "";
        return info;
    }
}
