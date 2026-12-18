using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DeadCellsMultiplayerMod.LocalCoop;

// Shared by the in-game guest and the optional two-profile launcher.
// No renderer, Haxe or mod APIs may be used on the preparation thread.
internal sealed class LocalProfile(string game, string mod, string profiles, Action<int>? report = null)
{
    internal const string Startup = @"coremod\core\host\startup\DeadCellsModding.exe";
    private const string ModPath = @"coremod\mods\DeadCellsMultiplayerMod";
    internal static string DefaultRoot => Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "DeadCellsMultiplayerMod", "LocalCoop");

    internal FileStream Acquire(bool menuHostOnly = false)
    {
        var prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(profiles)) + @"\";
        var gameDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(game)) + @"\";
        if (prefix.StartsWith(gameDir, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Local profiles must be outside the game directory.");
        foreach (var file in new[] { "res.pak", Startup, @"coremod\ModCoreVersion.txt" })
            if (!File.Exists(Path.Combine(game, file))) throw new FileNotFoundException($"Missing {file}. Check the DCCM installation.");
        EnsureDirectory(profiles);
        var path = Path.Combine(profiles, menuHostOnly ? "menu-host.lock" : "session.lock");
        CheckPrivate(path);
        var lease = File.Open(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            // The previous host may have exited while its guest was still saving.
            foreach (var process in Process.GetProcessesByName("DeadCellsModding"))
            {
                using (process)
                {
                    if (process.Id == Environment.ProcessId) continue;
                    try
                    {
                        if (process.MainModule?.FileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) == true)
                            throw new IOException("A local game is still running. Wait for it to close.");
                    }
                    catch (InvalidOperationException) when (process.HasExited) { }
                    catch (System.ComponentModel.Win32Exception) when (process.HasExited) { }
                }
            }
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }

    internal string Prepare(int seat, int slot, string? store = null)
    {
        if (seat is not (0 or 1) || slot is < 0 or >= LocalControls.SlotCount || (store != null && seat != 1))
            throw new ArgumentOutOfRangeException(nameof(slot));
        var root = Path.Combine(profiles, store != null ? "LobbyGuest" : $"Player{seat + 1}");
        var marker = Path.Combine(root, ".dcmm-local");
        var identity = $"dcmm-seat-{seat}";
        if (Directory.Exists(root))
        {
            CheckPrivate(root);
            CheckPrivate(marker);
            if (!File.Exists(marker) || File.ReadAllText(marker) != identity)
                throw new IOException($"Unrecognized profile {root}");
        }
        else
        {
            EnsureDirectory(root);
            File.WriteAllText(marker, identity);
        }

        foreach (var sub in new[] { "save", "temp", "coremod", @"coremod\config", @"coremod\mods", @"coremod\plugins", ModPath })
            EnsureDirectory(Path.Combine(root, sub));

        foreach (var file in new DirectoryInfo(game).EnumerateFiles())
        {
            if (file.Extension.ToLowerInvariant() is ".dll" or ".hdll" or ".exe" or ".pak" ||
                file.Name.Equals("steam_appid.txt", StringComparison.OrdinalIgnoreCase))
                Copy(file, Path.Combine(root, file.Name), file.Name.Equals("res.pak", StringComparison.OrdinalIgnoreCase));
        }
        report?.Invoke(102);
        const string core = @"coremod\core";
        CopyTree(new DirectoryInfo(Path.Combine(game, core)), Path.Combine(root, core));

        // DCCM can ship the default loader inside ModCore.dll. Only older
        // layouts need a separate plugin copied into the guest profile.
        foreach (var tree in new[] { "lang", @"coremod\plugins\ModCore.ModLoader.Default" })
        {
            var source = new DirectoryInfo(Path.Combine(game, tree));
            if (source.Exists) CopyTree(source, Path.Combine(root, tree));
        }
        foreach (var path in new[] { @"coremod\ModCoreVersion.txt", @"coremod\config\modcore.json" })
        {
            var file = new FileInfo(Path.Combine(game, path));
            if (file.Exists) Copy(file, Path.Combine(root, path));
        }
        foreach (var name in new[] { "DeadCellsMultiplayerMod.dll", "res.pak", "modinfo.json", "steam_api64.dll" })
            Copy(new FileInfo(Path.Combine(mod, name)), Path.Combine(root, ModPath, name));

        WriteOptions(Path.Combine(root, "save", "dc_options.json"), seat, slot, store);
        return root;
    }

    private static void CheckPrivate(string path)
    {
        try
        {
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException($"Refusing linked profile path {path}");
        }
        catch (FileNotFoundException) { }
    }

    private static void EnsureDirectory(string path)
    {
        Directory.CreateDirectory(path);
        CheckPrivate(path);
    }

    private void CopyTree(DirectoryInfo source, string destination)
    {
        CheckPrivate(source.FullName);
        EnsureDirectory(destination);
        foreach (var item in source.EnumerateFileSystemInfos())
        {
            if (item.Name.ToLowerInvariant() is "last_error.txt" or "logs" or "crashdumps" ||
                item.Extension.ToLowerInvariant() is ".log" or ".dmp") continue;
            var target = Path.Combine(destination, item.Name);
            if (item is DirectoryInfo dir) CopyTree(dir, target);
            else Copy((FileInfo)item, target);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool CreateHardLinkW(string link, string existing, nint security);

    private void Copy(FileInfo source, string path, bool archive = false)
    {
        report?.Invoke(archive ? 1 : 0);
        if (!source.Exists) throw new FileNotFoundException($"Missing {source.FullName}");
        if (source.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException($"Refusing linked resource {source.FullName}");
        CheckPrivate(path);
        var old = new FileInfo(path);
        if (old.Exists && source.Length == old.Length && source.LastWriteTimeUtc == old.LastWriteTimeUtc) return;

        // Only the immutable game archive may share storage. Never overwrite an
        // old hard link in place, even if the game was updated between sessions.
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            if (!archive) File.Copy(source.FullName, temp);
            else if (!CreateHardLinkW(temp, source.FullName, 0))
            {
                using (var input = source.OpenRead())
                using (var output = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    var buffer = new byte[4 * 1024 * 1024];
                    int n;
                    while ((n = input.Read(buffer)) != 0)
                    {
                        output.Write(buffer, 0, n);
                        report?.Invoke(1 + (int)(100 * input.Position / input.Length));
                    }
                }
                File.SetLastWriteTimeUtc(temp, source.LastWriteTimeUtc);
            }
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }

    private void WriteOptions(string path, int seat, int slot, string? store)
    {
        CheckPrivate(path);
        var host = store == null ? null : Path.Combine(Path.GetDirectoryName(store)!, "dc_options.json");
        JsonObject options = new();
        foreach (var candidate in new[] { path, host, Path.Combine(game, "save", "dc_options.json") })
        {
            if (!File.Exists(candidate)) continue;
            try
            {
                if (JsonNode.Parse(File.ReadAllText(candidate)) is not JsonObject template) continue;
                options = template;
                break;
            }
            catch (JsonException) { } // Missing or incomplete templates use game defaults.
        }
        options["displayMode"] = 0;
        options["curSlot"] = slot;
        options["captureMouse"] = false;
        options["isEditingCustomBindings"] = false;
        if (seat == 1)
            foreach (var channel in new[] { "masterVolume", "musicVolume", "sfxVolume", "ambientVolume" })
                options[channel] = 0;
        foreach (var name in new[] { "keyboard_normal", "keyboard_custom" })
        {
            if (options[name] is not JsonObject keys) options[name] = keys = new JsonObject();
            foreach (var (action, key) in Bindings)
                keys[action] = new JsonArray(key, null, null, null);
            keys["validate"] = new JsonArray(32, 13, null, null);
            keys["cancel"] = new JsonArray(27, 16, null, null);
        }
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temp, options.ToJsonString());
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }

    private static readonly (string, int)[] Bindings =
    [
        ("left",65), ("right",68), ("up",87), ("down",83), ("jump",32), ("dodge",16),
        ("main_weapon",49), ("side_weapon",50), ("left_skill",81), ("right_skill",69),
        ("activate",82), ("heal",70), ("homunculus",86), ("map",9), ("menu",27),
        ("menu_secondary",9), ("ui_prev",81), ("ui_next",69), ("ui_swap",88), ("ui_swap_alt",89),
        ("ui_swap_bp",82), ("map_zoom_in",69), ("map_zoom_out",81), ("map_switch",49), ("map_focus",70),
        ("map_left",74), ("map_right",76), ("map_up",73), ("map_down",75),
        ("cam_left",74), ("cam_right",76), ("cam_up",73), ("cam_down",75)
    ];
}
