using System.Text.Json.Nodes;
using DeadCellsMultiplayerMod.LocalCoop;
using Xunit;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public sealed class LocalProfileTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("dcmm local ").FullName;
    private readonly string _game, _mod, _store, _profiles, _options;
    private readonly LocalProfile _profile;

    public LocalProfileTests()
    {
        _game = Path.Combine(_temp, "Dead Cells");
        _mod = Path.Combine(_game, @"coremod\mods\DeadCellsMultiplayerMod");
        _store = Directory.CreateDirectory(Path.Combine(_temp, @"Мои слоты\MSave")).FullName;
        _profiles = Path.Combine(_temp, "Local Profiles");
        _options = Path.Combine(_game, @"save\dc_options.json");
        foreach (var file in new[] { LocalProfile.Startup, @"coremod\ModCoreVersion.txt", "res.pak",
                     @"coremod\core\logs\skip.log" })
            Write(Path.Combine(_game, file), "stub");
        foreach (var name in new[] { "DeadCellsMultiplayerMod.dll", "res.pak", "modinfo.json", "steam_api64.dll" })
            Write(Path.Combine(_mod, name), "mod");
        _profile = new LocalProfile(_game, _mod, _profiles);
    }

    private static void Write(string path, string contents)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, contents);
    }

    private static string Options(string root) => Path.Combine(root, @"save\dc_options.json");
    private static JsonNode Read(string root) => JsonNode.Parse(File.ReadAllText(Options(root)))!;
    public void Dispose() => Directory.Delete(_temp, recursive: true);

    [Fact]
    public void FirstLaunchCreatesBothLayoutsAndRetryKeepsGuestPreferences()
    {
        Write(Path.Combine(_game, @"lang\en\test"), "test");
        using var lease = _profile.Acquire();
        string root = _profile.Prepare(1, 3, _store);
        Assert.True(File.Exists(Path.Combine(root, @"lang\en\test")));
        Assert.False(Directory.Exists(Path.Combine(root, @"coremod\core\logs")));
        var options = Read(root);
        Assert.Equal(3, (int)options["curSlot"]!);
        foreach (var channel in new[] { "masterVolume", "musicVolume", "sfxVolume", "ambientVolume" })
            Assert.Equal(0, (int)options[channel]!);
        Assert.Equal(0, (int)options["displayMode"]!);
        foreach (var layout in new[] { "keyboard_custom", "keyboard_normal" })
        {
            Assert.Equal("[49,null,null,null]", options[layout]!["main_weapon"]!.ToJsonString());
            Assert.Equal("[32,13,null,null]", options[layout]!["validate"]!.ToJsonString());
        }
        options["lang"] = "fr";
        Write(Options(root), options.ToJsonString());
        var updated = Read(_profile.Prepare(1, 4, _store));
        Assert.Equal("fr", (string?)updated["lang"]);
        Assert.Equal(4, (int)updated["curSlot"]!);
        Assert.False(File.Exists(_options));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BuiltInLoaderDoesNotRequireAnExternalPlugin(bool hasPluginsDirectory)
    {
        if (hasPluginsDirectory)
            Directory.CreateDirectory(Path.Combine(_game, @"coremod\plugins"));
        using var lease = _profile.Acquire();
        string root = _profile.Prepare(1, 3, _store);
        Assert.True(File.Exists(Path.Combine(root, LocalProfile.Startup)));
        Assert.True(File.Exists(Path.Combine(root, @"coremod\mods\DeadCellsMultiplayerMod\modinfo.json")));
        Assert.False(Directory.Exists(Path.Combine(root, @"coremod\plugins\ModCore.ModLoader.Default")));
    }

    [Fact]
    public void LegacyInstallStillCopiesOnlyTheDefaultLoader()
    {
        const string loader = @"coremod\plugins\ModCore.ModLoader.Default\ModCore.ModLoader.Default.dll";
        const string unrelated = @"coremod\plugins\OtherPlugin\OtherPlugin.dll";
        Write(Path.Combine(_game, loader), "loader");
        Write(Path.Combine(_game, unrelated), "unrelated");
        string root = _profile.Prepare(1, 3, _store);
        Assert.Equal("loader", File.ReadAllText(Path.Combine(root, loader)));
        Assert.False(File.Exists(Path.Combine(root, unrelated)));
    }

    [Fact]
    public void GogDoesNotRequireLooseLanguages()
    {
        Write(_options, """{"lang":"fr"}""");
        string root = _profile.Prepare(1, 3, _store);
        Assert.Equal("fr", (string?)Read(root)["lang"]);
        Assert.False(Directory.Exists(Path.Combine(root, "lang")));
    }

    [Fact]
    public void RedirectedStoreSharesOnlyMultiplayerSaves()
    {
        Write(_options, """{"lang":"en"}""");
        string template = Path.Combine(Path.GetDirectoryName(_store)!, "dc_options.json");
        const string original = """{"lang":"ru","keyboard_normal":{"extra":[3]},"curSlot":8}""";
        Write(template, original);
        Write(Path.Combine(_store, "user_3.dat"), "untouched");
        string root = _profile.Prepare(1, 3, _store);
        string link = Path.Combine(root, @"save\MSave");
        var options = Read(root);
        Assert.Equal("ru", (string?)options["lang"]);
        Assert.Equal("[3]", options["keyboard_normal"]!["extra"]!.ToJsonString());
        Assert.Equal(original, File.ReadAllText(template));
        using (new LocalSaveLink(root, _store))
        {
            Assert.Equal("untouched", File.ReadAllText(Path.Combine(link, "user_3.dat")));
            Assert.Throws<IOException>(() => new LocalSaveLink(root, Directory.CreateDirectory(
                Path.Combine(_temp, @"other\MSave")).FullName));
        }
        Assert.False(Path.Exists(link));
        Assert.Equal("untouched", File.ReadAllText(Path.Combine(_store, "user_3.dat")));
    }

    [Fact]
    public void ExistingOrdinarySaveFolderCannotBeReplaced()
    {
        string root = _profile.Prepare(1, 3, _store);
        string save = Path.Combine(root, @"save\MSave\user_1.dat");
        Write(save, "private");
        Assert.Throws<IOException>(() => new LocalSaveLink(root, _store));
        Assert.Equal("private", File.ReadAllText(save));
    }

    [Fact]
    public void StandaloneUsesTwoIsolatedProfilesWithMalformedTemplate()
    {
        Write(_options, "{");
        for (int i = 0; i < 2; i++)
        {
            var options = Read(_profile.Prepare(i, i));
            Assert.Equal(i, (int)options["curSlot"]!);
            Assert.Equal("[27,16,null,null]", options["keyboard_custom"]!["cancel"]!.ToJsonString());
        }
        Assert.Equal("{", File.ReadAllText(_options));
    }

    [Fact]
    public void BusyOrUnknownProfileCannotBeReused()
    {
        using var lease = _profile.Acquire();
        Assert.Throws<IOException>(() => _profile.Acquire());
        Directory.CreateDirectory(Path.Combine(_profiles, "LobbyGuest"));
        Assert.Throws<IOException>(() => _profile.Prepare(1, 1, _store));
        Assert.Throws<IOException>(() => new LocalProfile(_game, _mod, _game).Acquire());
    }

    [Fact]
    public void CancellationReleasesProfileForRetryAndArchiveRefreshDoesNotOverwriteSource()
    {
        var cancelled = new LocalProfile(_game, _mod, _profiles, stage =>
        {
            if (stage == 102) throw new OperationCanceledException();
        });
        Assert.Throws<OperationCanceledException>(() =>
        {
            using var lease = cancelled.Acquire();
            cancelled.Prepare(1, 1, _store);
        });
        using var retry = _profile.Acquire();
        string archive = Path.Combine(_game, "res.pak");
        File.Move(archive, archive + ".old");
        Write(archive, "updated");
        string root = _profile.Prepare(1, 1, _store);
        Assert.Equal("updated", File.ReadAllText(Path.Combine(root, "res.pak")));
        Assert.Equal("stub", File.ReadAllText(archive + ".old"));
        Write(Path.Combine(root, @"coremod\mods\DeadCellsMultiplayerMod\res.pak"), "private");
        Assert.Equal("mod", File.ReadAllText(Path.Combine(_mod, "res.pak")));
    }

    [Theory]
    [InlineData("keyboard", "KeyboardRight")]
    [InlineData("mixed", "Pad1")]
    [InlineData("pads", "Pad2")]
    public void MenuStartsDccmDirectlyWithIsolatedEnvironment(string controls, string device)
    {
        var info = LocalLaunch.Build(_game, Guid.NewGuid(), 12345, controls, "Игрок 2", 1, 7, false, hostSlot: 5);
        Assert.Equal(Path.Combine(_game, LocalProfile.Startup), info.FileName);
        Assert.False(info.UseShellExecute);
        Assert.Empty(info.Arguments);
        Assert.Equal(device, info.Environment["DCMM_LOCAL_DEVICE"]);
        Assert.Equal("Игрок 2", info.Environment["DCMM_LOCAL_NAME"]);
        Assert.Equal("7", info.Environment["DCCM_SAVE_SLOT"]);
        Assert.Equal("5", info.Environment["DCMM_HOST_SLOT"]);
        Assert.Equal("0", info.Environment["DCCM_CONTROL_API"]);
        Assert.Equal("0", info.Environment["DCCM_TEST_HARNESS"]);
        Assert.Throws<ArgumentException>(() => LocalLaunch.Build(_game, Guid.NewGuid(), 12345,
            controls, "Player", 1, 5, false, hostSlot: 5));
    }
}
