using DeadCellsMultiplayerMod.LocalCoop;
using DeadCellsMultiplayerMod.Mobs.MobsSynchronization;
using System.Runtime.InteropServices;
using SDL = SDL3.SDL;
using Xunit;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public sealed class LocalControlsTests
{
    [Fact]
    public void NativePadCodesDistinguishTriggersShouldersAndBackpack()
    {
        uint Report(ushort buttons = 0, byte lt = 0, byte rt = 0) =>
            LocalControls.Pad(buttons, lt, rt, 0, 0, 0, 0);
        var guest = new LocalBindings();
        Assert.Equal(new[] { 11, 10, 9, 8 }, guest.Pad[8..12]);
        Assert.True(LocalControls.PadButton(Report(lt: 255), 6));
        Assert.True(LocalControls.PadButton(Report(rt: 255), 7));
        Assert.True(LocalControls.PadButton(Report(0x100), 8));
        Assert.True(LocalControls.PadButton(Report(0x200), 9));
        Assert.False(LocalControls.PadButton(Report(0x300), 6));
        Assert.False(LocalControls.PadButton(Report(0x300), 7));
        guest.AssignPad(7, 6);
        Assert.Equal(2, LocalControls.PadCodes[guest.Pad[7]]);
        Assert.True(LocalControls.PadButton(Report(0x8000), 3));
        Assert.False(LocalControls.PadButton(Report(0x4000), 3));
        Assert.False(LocalControls.PadButton(0xffffffff, -1));
    }

    [Fact]
    public void MenuRequiresTwoDistinctSlotsInTheSharedStore()
    {
        for (int host = -1; host <= 10; host++)
            for (int guest = -1; guest <= 10; guest++)
                Assert.Equal(host >= 0 && host < 10 && guest >= 0 && guest < 10 && host != guest,
                    LocalControls.ValidSlots(host, guest));
    }

    [Fact]
    public void TwoDisplaysKeepSwapAcrossModes()
    {
        var mode = SplitLayout.Monitors;
        mode = SharedWindow.NextLayout(mode, SplitLayout.Swapped, true);
        Assert.Equal(SplitLayout.Monitors | SplitLayout.Swapped, mode);
        mode = SharedWindow.NextLayout(mode, SplitLayout.Stacked, true);
        Assert.Equal(SplitLayout.Swapped, mode);
        mode = SharedWindow.NextLayout(mode, SplitLayout.Stacked, true);
        Assert.Equal(SplitLayout.Stacked | SplitLayout.Swapped, mode);
        Assert.Equal(SplitLayout.Monitors | SplitLayout.Swapped, SharedWindow.NextLayout(mode, SplitLayout.Stacked, true));
        Assert.Equal(SplitLayout.Swapped, SharedWindow.NextLayout(mode, SplitLayout.Stacked, false));
        Assert.Equal(0, SharedWindow.DisplayIndex(0, SplitLayout.Monitors));
        Assert.Equal(1, SharedWindow.DisplayIndex(1, SplitLayout.Monitors));
        Assert.Equal(1, SharedWindow.DisplayIndex(0, SplitLayout.Monitors | SplitLayout.Swapped));
        Assert.Equal(0, SharedWindow.DisplayIndex(1, SplitLayout.Monitors | SplitLayout.Swapped));
    }

    [Fact]
    public void IndependentWindowsStayInsideEachDisplaysWorkArea()
    {
        Assert.Equal((192, 104, 1536, 832), SharedWindow.WindowedBounds(0, 0, 1920, 1040));
        Assert.Equal((-2304, -366, 2048, 1232), SharedWindow.WindowedBounds(-2560, -520, 0, 1020));
        Assert.Equal((2176, 214, 2048, 1232), SharedWindow.WindowedBounds(1920, 60, 4480, 1600));
    }

    [Fact]
    public void DisplayEdgesAllowDpiRoundingButNotClippingOrWrongOrigins()
    {
        var right = (1920, 0, 4480, 1600);
        Assert.True(SharedWindow.FitsDisplay((1920, 0, 4481, 1601), right));
        Assert.False(SharedWindow.FitsDisplay((1920, 0, 3627, 1067), right));
        Assert.False(SharedWindow.FitsDisplay((0, -360, 1920, 720), (0, 0, 1920, 1080)));
        Assert.True(SharedWindow.FitsDisplay((-2561, -521, 0, 1080), (-2560, -520, 0, 1080)));
    }

    [Fact]
    public void PlayerTwoCanRebindLettersWithoutStealingPlayerOneOrDuplicatingAliases()
    {
        var settings = new LocalBindings();
        Assert.All(settings.Keys, k => Assert.True(LocalBindings.Allowed(k)));
        uint Press(int key) => LocalControls.Keyboard(Device.KeyboardRight, settings.Keys, k => k == key);
        settings.Assign(6, 'U');
        Assert.Equal(64u, Press('U'));
        Assert.Equal(0u, Press('1'));
        Assert.Equal(0u, Press(97));
        settings.Assign(7, 'U');
        Assert.Equal(128u, Press('U'));
        Assert.Equal(64u, Press(98));
        settings.Assign(7, '0');
        Assert.Equal(128u, Press('0'));
        Assert.Equal(16u, Press(96));
        Assert.Equal(settings.Keys.Length, settings.Keys.Distinct().Count());
        foreach (int reserved in new[] { 119,120,121,27,65,74,113 })
            Assert.Throws<ArgumentOutOfRangeException>(() => settings.Assign(6, reserved));
    }

    [Theory]
    [InlineData(false, 8, 1, 4, 2)]
    [InlineData(true, 1, 8, 2, 4)]
    public void LegacyPadAttacksAreSeparateFromJumpAndRoll(bool squareFirst, int square, int triangle, int cross, int circle)
    {
        uint Press(int mask) => LegacyPad.Translate((uint)mask, 32768, 32768, 65535, squareFirst);
        Assert.Equal(1u << 6, Press(square));
        Assert.Equal(1u << 7, Press(triangle));
        Assert.Equal(1u << 4, Press(cross));
        Assert.Equal(1u << 5, Press(circle));
        Assert.Equal(0u, Press(0));
        Assert.Equal(6u, LegacyPad.Translate(0, 32768, 32768, 4500, squareFirst));
    }

    [Fact]
    public void HostOnlyPlaysRecentNearbyActionSounds()
    {
        var sound = new LocalAudioQueue.Cue(1000, 10, 2, .7, 1.1, "PrisonStart", "sfx/weapon/bow_shot1.wav");
        double Gain(int x, int y, long time = 1020, string level = "PrisonStart") =>
            LocalAudioQueue.Gain(sound, time, level, x, y);
        Assert.Equal(1, Gain(11, 3));
        Assert.Equal(.5, Gain(23, 2));
        Assert.Equal(0, Gain(28, 2));
        Assert.Equal(0, Gain(10, 30));
        Assert.Equal(0, Gain(10, 2, 1500));
        Assert.Equal(0, Gain(10, 2, level: "T_PrisonStart"));
        Assert.False(LocalAudioQueue.Allowed("sfx/enm/attack.wav"));
        Assert.False(LocalAudioQueue.Allowed("sfx/hero/../music.wav"));
        using var page = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateNew(null, SharedWindow.PageSize);
        using var sender = page.CreateViewAccessor();
        using var receiver = page.CreateViewAccessor();
        var guest = new LocalAudioQueue(sender);
        var host = new LocalAudioQueue(receiver);
        for (int i = 0; i < 96; i++)
        {
            guest.Push(sound);
            Assert.True(host.Pop(out var received));
            Assert.Equal(sound, received);
            Assert.False(host.Pop(out _));
        }
    }

    [Fact]
    public void TwoPs2AdaptersSkipDisconnectedWindowsDeviceIds()
    {
        uint Poll(uint id, ref LegacyPad.State state)
        {
            if (id != 1 && id != 3) return 167;
            state.Buttons = id == 1 ? 8u : 1u;
            return 0;
        }
        Assert.Equal(64u, LegacyPad.Read(0, false, 4, Poll));
        Assert.Equal(128u, LegacyPad.Read(1, false, 4, Poll));
        Assert.Equal(128u, LegacyPad.Read(0, true, 4, Poll));
        Assert.Equal(64u, LegacyPad.Read(1, true, 4, Poll));
        Assert.Equal(0u, LegacyPad.Read(1, true, 3, Poll));
    }

    [Fact]
    public void GuestKeyboardAndPadSurviveRestartAndResetIndependently()
    {
        var path = Path.GetTempFileName();
        try
        {
            // Older lobby profiles had no gamepad section.
            var keys = LocalControls.Right.ToArray();
            keys[6] = 'U';
            File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(new { Keys = keys, AdapterMode = 2 }));
            var current = LocalBindings.Load(path);
            Assert.Equal('U', current.Keys[6]);
            Assert.Equal(64u, current.MapPad(64));
            current.AssignPad(6, 7);
            Assert.True(current.Save(path));
            var after = LocalBindings.Load(path);
            Assert.Equal(128u, after.MapPad(64));
            Assert.Equal(64u, after.MapPad(128));
            Assert.Equal(129u, after.MapPad(65));
            Assert.Equal(2, after.AdapterMode);
            Assert.Equal('U', after.Keys[6]);
            Assert.Equal(64u, LocalControls.Keyboard(Device.KeyboardRight, after.Keys, k => k == 'U'));
            Assert.Equal(64u, LocalControls.Pad(0x4000, 0, 0, 0, 0, 0, 0));
            after.Keys = LocalControls.Right.ToArray();
            Assert.True(after.Save(path));
            Assert.Equal(128u, LocalBindings.Load(path).MapPad(64));
            Assert.Equal(97, LocalBindings.Load(path).Keys[6]);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void MalformedPadDoesNotLoseGuestKeyboard()
    {
        var path = Path.GetTempFileName();
        try
        {
            var input = new LocalBindings();
            input.Assign(7, 'P');
            input.Pad[7] = 6;
            Assert.True(input.Save(path));
            var restored = LocalBindings.Load(path);
            Assert.Equal('P', restored.Keys[7]);
            Assert.Equal(128u, restored.MapPad(128));
            Assert.Throws<ArgumentOutOfRangeException>(() => restored.AssignPad(6, 1));
        }
        finally { File.Delete(path); }
    }

    [DllImport("user32")] private static extern nint GetParent(nint hwnd);
    private const uint Video = 0x20, Hidden = 8;
    [DllImport("SDL2.dll")] private static extern int SDL_InitSubSystem(uint flags);
    [DllImport("SDL2.dll")] private static extern void SDL_QuitSubSystem(uint flags);
    [DllImport("SDL2.dll")] private static extern nint SDL_CreateWindow(string title, int x, int y, int width, int height, uint flags);
    [DllImport("SDL2.dll")] private static extern void SDL_DestroyWindow(nint window);
    [DllImport("SDL2.dll")] private static extern uint SDL_GetWindowFlags(nint window);

    [Theory]
    [InlineData(2, 2)]
    [InlineData(3, 3)]
    [InlineData(3, 2)]
    [InlineData(2, 3)]
    public void GuestAttachesTheCorrectSdlWindow(int hostApi, int guestApi)
    {
        // Use a hidden stand-in for the host frame so this exercises the native
        // attachment path without starting the game or taking desktop focus.
        using var page = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateNew(null, SharedWindow.PageSize);
        using var view = page.CreateViewAccessor();
        bool use2 = hostApi == 2 || guestApi == 2, use3 = hostApi == 3 || guestApi == 3;
        static nint Create(int api, string title) => api == 3
            ? SDL.CreateWindow(title, 640, 480, SDL.WindowFlags.Hidden)
            : SDL_CreateWindow(title, 0, 0, 640, 480, Hidden);
        static void Destroy(int api, nint handle)
        {
            if (handle == 0) return;
            if (api == 3) SDL.DestroyWindow(handle);
            else SDL_DestroyWindow(handle);
        }
        static bool IsBorderless(int api, nint handle) => api == 3
            ? SDL.GetWindowFlags(handle).HasFlag(SDL.WindowFlags.Borderless)
            : (SDL_GetWindowFlags(handle) & 16) != 0;
        nint owner = 0, guest = 0, secondary = 0;
        bool registered = false, video2 = false, video3 = false;
        try
        {
            // The game uses two processes. Our single-process test must give
            // SDL3 its own Win32 class to avoid SDL2's default "SDL_app".
            if (use2 && use3) Assert.True(registered = SDL.RegisterApp("DCMMTestSDL3", 0, 0), SDL.GetError());
            if (use3) Assert.True(video3 = SDL.InitSubSystem(SDL.InitFlags.Video), SDL.GetError());
            if (use2) Assert.True(video2 = SDL_InitSubSystem(Video) == 0);
            owner = Create(hostApi, "Host");
            guest = Create(guestApi, "Guest");
            Assert.NotEqual(0, owner);
            Assert.NotEqual(0, guest);
            var hostWindow = SdlWindow.Resolve(owner);
            var guestWindow = SdlWindow.Resolve(guest);
            if (hostApi == 3) Assert.Equal(3, hostWindow.Major);
            if (guestApi == 3) Assert.Equal(3, guestWindow.Major);
            var hwnd = hostWindow.Hwnd;
            Assert.NotEqual(0, hwnd);
            Assert.NotEqual(hwnd, guestWindow.Hwnd);
            var left = hostWindow.ScreenArea(0, false);
            var second = guestWindow.ScreenArea(1, false);
            Assert.Equal(left.X + left.W, second.X);
            Assert.True(left.W > 0 && second.H > 0);
            Assert.True(guestWindow.ScreenArea(1, true).W > 0);
            Assert.True(guestWindow.ReadMode().Bordered);
            guestWindow.SetFullscreen(0);
            view.Write(0, Environment.ProcessId);
            view.Write(16, (long)hwnd);
            var frame = new SharedWindow(view);
            Assert.True(frame.TryLayout(guest, 1, 1000, out var right));
            Assert.True(frame.Attached);
            Assert.Equal(hwnd, frame.Owner);
            Assert.True(right.Item1 > 0 && right.Item3 > 0 && right.Item4 > 0);
            Assert.True(IsBorderless(guestApi, guest));
            Assert.False(IsBorderless(hostApi, owner));
            using var hostView = page.CreateViewAccessor();
            var hostFrame = new SharedWindow(hostView);
            hostFrame.HandleShortcuts(true, 0, 0);
            hostFrame.HandleShortcuts(true, -1, 0);
            Assert.True(frame.TryLayout(guest, 1, 1001, out var bottom));
            Assert.True(bottom.Item1 >= 0);
            Assert.Equal(right.Item4, bottom.Item2 + bottom.Item4);
            Assert.True(bottom.Item2 > 0 && bottom.Item3 > right.Item3);
            hostFrame.HandleShortcuts(true, -1, -1);
            Assert.True(frame.TryLayout(guest, 1, 1002, out var top));
            Assert.Equal((bottom.Item1, 0, bottom.Item3, bottom.Item2), top);
            Assert.True(frame.Attached);

            // A second frame must get its entire client area, even after
            // returning from a swapped split. F8 must restore the split.
            secondary = Create(hostApi, "Secondary");
            var other = SdlWindow.Resolve(secondary).Hwnd;
            hostView.Write(SharedWindow.GuestFrameOffset, (long)other);
            hostView.Write(SharedWindow.LayoutOffset, (int)(SplitLayout.Monitors | SplitLayout.Swapped));
            Assert.True(frame.TryLayout(guest, 1, 1003, out var full));
            Assert.Equal((0, 0, 640, 480), full);
            Assert.Equal(other, GetParent(guestWindow.Hwnd));
            hostView.Write(SharedWindow.LayoutOffset, (int)SplitLayout.SideBySide);
            Assert.True(frame.TryLayout(guest, 1, 1004, out var restored));
            Assert.Equal(right, restored);
            Assert.Equal(hwnd, GetParent(guestWindow.Hwnd));
            frame.Restore(1);
        }
        finally
        {
            Destroy(guestApi, guest);
            Destroy(hostApi, secondary);
            Destroy(hostApi, owner);
            if (video2) SDL_QuitSubSystem(Video);
            if (video3) SDL.QuitSubSystem(SDL.InitFlags.Video);
            if (registered) SDL.UnregisterApp();
        }
    }

    [Fact]
    public void HostWaitsForGuestRendererBeforeSplitting()
    {
        using var page = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateNew(null, SharedWindow.PageSize);
        using var view = page.CreateViewAccessor();
        var frame = new SharedWindow(view);
        view.Write(4, Environment.ProcessId);
        foreach (int stage in new[] { 0, 1, 101, 102, 103 })
        {
            view.Write(SharedWindow.GuestProgress, stage);
            Assert.False(frame.TryLayout(0, 0, 1000L * (stage + 1), out _));
            Assert.Equal(0, view.ReadInt32(SharedWindow.GuestWindowReady));
            Assert.Equal(0, view.ReadInt64(16));
        }
        Assert.False(frame.TryLayout(0, 1, 200000, out _));
        Assert.Equal(1, view.ReadInt32(SharedWindow.GuestWindowReady));
    }

    [Theory]
    [InlineData(1920, 1009)]
    [InlineData(1365, 768)]
    [InlineData(2, 2)]
    public void StackedAndSwappedScreensCoverTheWholeFrame(int width, int height)
    {
        var top = SharedWindow.Area(0, width, height, SplitLayout.Stacked);
        var bottom = SharedWindow.Area(1, width, height, SplitLayout.Stacked);
        Assert.Equal((0, 0, width, height / 2), top);
        Assert.Equal((0, top.H, width, height - top.H), bottom);
        foreach (var layout in new[] { SplitLayout.SideBySide, SplitLayout.Stacked })
            for (int seat = 0; seat < 2; seat++)
                Assert.Equal(SharedWindow.Area(seat, width, height, layout),
                    SharedWindow.Area(1 - seat, width, height, layout | SplitLayout.Swapped));
    }

    [Fact]
    public void StackedViewsStayCenteredAtTheSameWidthWithOddHeights()
    {
        Assert.Equal((557, 0, 806, 504), SharedWindow.RenderArea(0, 1920, 1009, SplitLayout.Stacked));
        Assert.Equal((557, 504, 806, 505), SharedWindow.RenderArea(1, 1920, 1009, SplitLayout.Stacked));
        Assert.Equal((0, 960, 800, 960), SharedWindow.RenderArea(0, 800, 1920, SplitLayout.Stacked | SplitLayout.Swapped));
    }

    [Fact]
    public void LayoutKeysToggleOnceAndIgnoreFocusChanges()
    {
        using var page = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateNew(null, SharedWindow.PageSize);
        using var view = page.CreateViewAccessor();
        var host = new SharedWindow(view);
        host.HandleShortcuts(true, 0, 0);
        host.HandleShortcuts(true, -1, 0);
        host.HandleShortcuts(true, -1, 0);
        host.HandleShortcuts(true, short.MinValue, 0);
        Assert.Equal(SplitLayout.Stacked, host.Layout);
        host.HandleShortcuts(false, 0, -1);
        host.HandleShortcuts(true, 0, -1);
        host.HandleShortcuts(true, 0, short.MinValue);
        Assert.Equal(SplitLayout.Stacked, host.Layout);
        host.HandleShortcuts(true, 0, 0);
        host.HandleShortcuts(true, 1, 1);
        Assert.Equal(SplitLayout.Swapped, host.Layout);
        host.HandleShortcuts(true, 0, 1);
        Assert.Equal(SplitLayout.SideBySide, host.Layout);
    }

    [Theory]
    [InlineData(1920, 1009)]
    [InlineData(1365, 768)]
    [InlineData(2, 1)]
    public void SharedFrameDoesNotDropOrOverlapPixels(int width, int height)
    {
        var left = SharedWindow.Area(0, width, height);
        var right = SharedWindow.Area(1, width, height);
        Assert.Equal(0, left.X);
        Assert.Equal(left.W, right.X);
        Assert.Equal(width, right.X + right.W);
        Assert.Equal(height, left.H);
        Assert.Equal(height, right.H);
    }

    [Fact]
    public void EachKeyboardActionHasASeparateKeyAndRelease()
    {
        var left = LocalControls.Left.ToArray();
        var right = LocalControls.Right.ToArray();
        var output = LocalControls.Output.ToArray();
        Assert.Equal(output.Length, left.Length);
        Assert.Equal(output.Length, right.Length);
        Assert.Equal(output.Length, output.Distinct().Count());
        Assert.Empty(left.Intersect(right));
        for (int digit = 0; digit <= 9; digit++)
        {
            Assert.Equal(0u, LocalControls.Keyboard(Device.KeyboardLeft, k => k == 48 + digit));
            Assert.Equal(LocalControls.Keyboard(Device.KeyboardRight, k => k == 96 + digit),
                         LocalControls.Keyboard(Device.KeyboardRight, k => k == 48 + digit));
        }
        for (var i = 0; i < output.Length; i++)
        {
            bool Down(int k) => k == left[i] || k == right[output.Length-1-i];
            Assert.Equal(1u << i, LocalControls.Keyboard(Device.KeyboardLeft, Down));
            Assert.Equal(1u << (output.Length-1-i), LocalControls.Keyboard(Device.KeyboardRight, Down));
        }
        Assert.Equal(0u, LocalControls.Keyboard(Device.KeyboardRight, _ => false));
    }

    [Fact]
    public void ControllerSupportsChordsTriggersAndIndependentSticks()
    {
        Assert.Equal(0u, LocalControls.Pad(0, 40, 40, -10000, 10000, 0, 0));
        Assert.Equal(2u | 16u | 64u | (1u << 10) | (1u << 18),
            LocalControls.Pad(0x5000, 0, 255, 25000, 0, 0, 25000));
        Assert.Equal(1u | 8u | (1u << 11), LocalControls.Pad(6, 255, 0, 0, 0, 0, 0));
        Assert.Equal(0u, LocalControls.Pad(0, 0, 0, 0, 0, 0, 0));
    }

    [Fact]
    public void ShrineGuardianScopeSurvivesRegistryEncodingAndClassNormalization()
    {
        const string type = "@room_885140_Archer|Archer";
        var line = MobWireCodec.BuildMobRegistryLine(18, new[]
        {
            new NetNode.MobRegistryEntry(117, 18, type, 1280, 790, 1140, 1140)
        });
        Assert.True(NetNode.TryParseMobRegistryPayload(line.TrimEnd()["MOBREG|".Length..], out var entries));
        var signature = Assert.Single(entries).Type;
        Assert.True(MobSyncPrimitives.IsRoomSpawn(signature));
        Assert.True(MobSyncPrimitives.TrySplitStateTypeSignature(signature, out var id, out _));
        Assert.Equal("@room_885140_Archer", id);
        Assert.False(MobSyncPrimitives.IsRoomSpawn("Archer|Archer"));
    }

    [Fact]
    public void QuickWeaponTapsReachCombatWithoutExtendingLongHoldsOrMovement()
    {
        const uint primary = 64, secondary = 128, walk = 2;
        LocalControls.WeaponTaps taps = default;
        Assert.Equal(primary | walk, taps.Sample(primary | walk, 0, 100));
        Assert.Equal(primary, taps.Sample(0, primary | walk, 106));
        Assert.Equal(primary | secondary, taps.Sample(secondary, primary, 112));
        Assert.Equal(secondary, taps.Sample(0, primary | secondary, 120));
        Assert.Equal(0u, taps.Sample(0, secondary, 132));
        Assert.Equal(primary, taps.Sample(primary, 0, 145));
        Assert.Equal(primary, taps.Sample(primary, primary, 800));
        Assert.Equal(0u, taps.Sample(0, primary, 801));
        taps.Sample(primary, 0, 900);
        taps = default; // focus lost or key rebinding
        Assert.Equal(0u, taps.Sample(0, primary, 901));
    }

    [Theory]
    [InlineData(6)]
    [InlineData(7)]
    public void ChargeFollowsPhysicalKeyEvenWhenRepeatedDownArrivesWithRelease(int bit)
    {
        uint attack = 1u << bit;
        var tap = LocalControls.KeyboardFrame(0, attack, 0, true);
        Assert.Equal(attack, tap);
        Assert.Equal(0u, LocalControls.KeyboardFrame(0, attack, tap, true));
        Assert.Equal(0u, LocalControls.KeyboardFrame(0, attack, 0, false));
        Assert.Equal(attack, LocalControls.KeyboardFrame(attack, 0, tap, true));
        Assert.Equal(0u, LocalControls.KeyboardFrame(0, 0, attack, true));
    }
}
