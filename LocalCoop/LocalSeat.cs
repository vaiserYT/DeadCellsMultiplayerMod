using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using dc.hxd;
using Serilog;
using Window = dc.hxd.Window;

namespace DeadCellsMultiplayerMod.LocalCoop;

// Both the in-game host and the standalone launcher use the same seat and input path.
internal sealed partial class LocalSeat
{
    internal static LocalSeat? Current { get; private set; }
    private readonly SharedWindow? _shared;
    private readonly MemoryMappedFile _page;
    private readonly MemoryMappedViewAccessor _view;
    internal readonly int Seat;
    internal readonly Device Device;
    internal readonly int Port;
    private readonly bool _dual;
    // Reserved after the shared window handles and before the audio queue.
    private const int ProfileRevision = 68, CaptureUntil = 72, GuestDevice = 76;
    private LocalBindings _bindings = LocalBindings.Load();
    private int _revision;
    internal bool HasFocus => _focused;
    internal bool UsesKeyboard => Device is Device.KeyboardLeft or Device.KeyboardRight;
    internal int GuestPadIndex => (Device)_view.ReadInt32(GuestDevice) == Device.Pad2 ? 1 : 0;

    internal void SuspendForCapture() => _view.Write(CaptureUntil, unchecked(Environment.TickCount + 180));

    internal void ReloadGuestProfile()
    {
        _view.Write(ProfileRevision, unchecked(_view.ReadInt32(ProfileRevision) + 1));
        SuspendForCapture();
    }

    internal static uint ReadPad(int index, LocalBindings settings)
    {
        if (settings.AdapterMode == 0 && XInputGetState((uint)index, out var pad) == 0)
            return DecodePad(pad);
        return LegacyPad.Read(index, settings.SquareFirst);
    }

    private dc.tool.BindingProfiles? _padProfile, _padSource;

    // Override only the guest's gameplay actions. Leave UI actions (including
    // backpack Y) on native face buttons and never persist to dc_options.
    private dc.tool.BindingProfiles GuestBindings(dc.tool.BindingProfiles source)
    {
        if (_padSource?.HashlinkPointer == source.HashlinkPointer) return _padProfile!;
        if (source.padA is not { length: >= 29 } || source.padB is not { length: >= 29 } ||
            source.padC is not { length: >= 29 } ||
            LobbySession.GetBinding(source.padA, 0) < 0 ||
            LobbySession.GetBinding(source.primary, 2) == ModEntry.FirstFusionKey) return source;
        var guest = new dc.tool.BindingProfiles
        {
            primary = source.primary, secondary = source.secondary, third = source.third,
            padA = source.padA.copy(), padB = source.padB.copy(), padC = source.padC.copy()
        };
        ReadOnlySpan<int> actions = [11,13,10,12,0,1,2,3,5,4,6,7,28,9,8];
        for (int i = 4; i < actions.Length; i++)
        {
            int offset = actions[i] * sizeof(int);
            Marshal.WriteInt32(guest.padA.bytes, offset, LocalControls.PadCodes[_bindings.Pad[i]]);
            Marshal.WriteInt32(guest.padB.bytes, offset, -1);
            Marshal.WriteInt32(guest.padC.bytes, offset, -1);
        }
        // Retain the secondary stick-click shortcut for inventory swaps.
        Marshal.WriteInt32(guest.padB.bytes, 20 * sizeof(int), LocalControls.PadCodes[_bindings.Pad[20]]);
        _padSource = source;
        return _padProfile = guest;
    }

    private ReadOnlySpan<int> PhysicalKeys => Device == Device.KeyboardLeft ? LocalControls.Left : _bindings.Keys;
    private nint _window;
    private uint _held, _taps, _physical;
    private LocalControls.WeaponTaps _weaponTaps;
    private int _pressCount;
    private bool _dispatch, _fault;
    private long _nextLayout;
    private int _layouts;
    private long _testUntil;
    private uint _testMask;
    private int _x, _y, _width, _height;
    private bool _focused;
    private int? _originalMode, _displayMode;
    private uint _pressedPad;
    private dc.tool.MainMode? _originalMain;

    private void SelectPad(dc.tool.Controller ctrl)
    {
        _originalMain ??= ctrl.mainMode;
        ctrl.mode = dc.tool.Controller.Class.ENABLE_PAD | dc.tool.Controller.Class.ENABLE_KEY;
        if (ctrl.mainMode is dc.tool.MainMode.MM_Gamepad) return;
        ctrl.mainMode = new dc.tool.MainMode.MM_Gamepad();
        ctrl.onChange?.Invoke();
    }

    private static bool _installed;
    private readonly int _parentPid;
    internal bool MenuGuest => _parentPid > 0;
    internal bool SharedGuest => Seat == 1 && _shared != null;
    internal void HideGuest() => _shared?.HideGuest();
    internal bool MenuHost { get; }
    internal bool Fault => _fault;
    private long _nextParentCheck;

    private LocalSeat(Guid pair, int seat, Device device, int port, bool menuHost = false)
    {
        Seat = seat;
        MenuHost = menuHost;
        if (seat == 1) int.TryParse(Environment.GetEnvironmentVariable("DCMM_PARENT_PID"), out _parentPid);
        Device = device;
        Port = port;
        _dual = Environment.GetEnvironmentVariable("DCMM_LOCAL_LAYOUT") == "monitors";
        _page = MemoryMappedFile.CreateOrOpen("Local\\DCMM-" + pair.ToString("N"), SharedWindow.PageSize);
        _view = _page.CreateViewAccessor();
        _view.Write(4 * seat, Environment.ProcessId);
        if (seat == 1) _view.Write(GuestDevice, (int)device);
        if (menuHost || Environment.GetEnvironmentVariable("DCMM_LOCAL_LAYOUT") == "single")
            _shared = new SharedWindow(_view, menuHost && Window.Class.getInstance.Invoke()?.window?.displayMode == 0);
    }

    internal static void Initialize()
    {
        if (Current != null || !OperatingSystem.IsWindows() ||
            !Guid.TryParse(Environment.GetEnvironmentVariable("DCMM_LOCAL_PAIR"), out var pair) ||
            !int.TryParse(Environment.GetEnvironmentVariable("DCMM_LOCAL_SEAT"), out var seat) ||
            seat is not (0 or 1) ||
            !Enum.TryParse<Device>(Environment.GetEnvironmentVariable("DCMM_LOCAL_DEVICE"), out var device) ||
            !Enum.IsDefined(device) ||
            !int.TryParse(Environment.GetEnvironmentVariable("DCMM_LOCAL_PORT"), out var port) ||
            port is < 1024 or > 65535) return;

        Activate(new LocalSeat(pair, seat, device, port));
    }

    internal static void StartMenuHost(Guid pair, Device device, int port)
    {
        var host = new LocalSeat(pair, 0, device, port, true);
        Activate(host);
        // Leave exclusive/borderless mode before another SDL process can take
        // focus and minimize the host. Keep the saved game options intact.
        if (Window.Class.getInstance.Invoke()?.window is { } window && window.displayMode != 0)
        {
            host._displayMode = window.displayMode;
            window.set_displayMode(0);
            Log.Information("[LocalCoop] Host display mode {Mode} -> {Current}", host._displayMode, window.displayMode);
        }
    }

    private static void Activate(LocalSeat seat)
    {
        Current = seat;
        Log.Information("[LocalCoop] seat={Seat} device={Device} port={Port}", seat.Seat + 1, seat.Device, seat.Port);
        if (_installed) return;
        _installed = true;
        // Keep automatic device selection isolated. The controller queries
        // below read only this seat, even when both SDL devices are visible.
        dc.libs.heaps.Hook_GamePad.enableDevice += static (orig, self, pad) => { if (Current == null) orig(self, pad); };
        dc.tool.Hook_Controller.onAnyPadEnabled += static (orig, self, pad) => { if (Current == null) orig(self, pad); };
        dc.tool.Hook_Controller.get_bindings += static (orig, self) =>
        {
            var bindings = orig(self);
            return Current is { Seat: 1, UsesKeyboard: false } seat && bindings != null
                ? seat.GuestBindings(bindings) : bindings!;
        };
        dc.tool.Hook_Controller.updateMainMode += static (orig, self) =>
        {
            if (Current is { UsesKeyboard:false } seat) seat.SelectPad(self);
            else orig(self);
        };
        dc.tool.Hook_Controller.padIsDown += static (orig, self, code) => Current is { } seat
            ? !seat.UsesKeyboard && LocalControls.PadButton(seat._physical,code) : orig(self,code);
        dc.tool.Hook_Controller.padIsPressed += static (orig, self, code) => Current is { } seat
            ? !seat.UsesKeyboard && LocalControls.PadButton(seat._pressedPad,code) : orig(self,code);
        Hook_Window.@event += (orig, self, e) =>
        {
            if (Current is not { } player) { orig(self, e); return; }
            // A short physical tap can start and end between two GetAsyncKeyState polls.
            if (!player._dispatch && e.kind.Index == EventKind.Indexes.EKeyDown &&
                player.Device is Device.KeyboardLeft or Device.KeyboardRight)
                player._taps |= LocalControls.Keyboard(player.Device, player.PhysicalKeys, key => key == e.keyCode);
            if (!player._dispatch && e.kind.Index is EventKind.Indexes.EKeyDown or EventKind.Indexes.EKeyUp
                or EventKind.Indexes.ETextInput or EventKind.Indexes.EFocusLost) return;
            orig(self, e);
        };
        Hook__Key.onEvent += (orig, e) =>
        {
            if (Current is { } player && !player._dispatch && e.keyCode is not (>= ModEntry.FirstFusionKey and <= ModEntry.FirstFusionKey + 3) &&
                e.kind.Index is EventKind.Indexes.EKeyDown or EventKind.Indexes.EKeyUp) return;
            orig(e);
        };
    }

    internal bool ShouldExit()
    {
        if (!SharedGuest) return false;
        var pid = _view.ReadInt32(0);
        if (_view.ReadInt32(12) != 0 || (MenuGuest && pid != _parentPid)) return true;
        if (pid <= 0) return false;
        long now = Environment.TickCount64;
        if (now < _nextParentCheck) return false;
        _nextParentCheck = now + 1000;
        try { using var p = System.Diagnostics.Process.GetProcessById(pid); return p.HasExited; }
        catch (ArgumentException) { return true; }
    }

    internal void Stop()
    {
        if (MenuHost) _view.Write(12, 1);
        _weaponTaps = default;
        if (_held != 0)
        {
            _testMask = 0;
            _testUntil = Environment.TickCount64 + 1000;
            Tick();
        }
        if (_originalMode is { } mode && dc.Boot.Class.ME?.controller is { } controller)
        {
            controller.mode = mode;
            if (_originalMain != null) controller.mainMode = _originalMain;
        }
        _shared?.Restore(Seat);
        Current = null;
        if (_displayMode is { } displayMode)
        {
            try { Window.Class.getInstance.Invoke()?.window?.set_displayMode(displayMode); }
            catch (Exception ex) { Log.Warning(ex, "[LocalCoop] Cannot restore host display mode"); }
        }
        _view.Dispose();
        _page.Dispose();
    }

    internal bool WeaponHeld(int slot)
    {
        if (slot is not (0 or 1)) return false;
        if (UsesKeyboard) return (_physical & (1u << (6 + slot))) != 0;
        var b = dc.Boot.Class.ME?.controller?.get_bindings();
        return b != null && (LocalControls.PadButton(_physical, LobbySession.GetBinding(b.padA, slot + 2)) ||
            LocalControls.PadButton(_physical, LobbySession.GetBinding(b.padB, slot + 2)) ||
            LocalControls.PadButton(_physical, LobbySession.GetBinding(b.padC, slot + 2)));
    }

    internal void PublishHost() => _view.Write(8, Port);
    internal int GuestProgress => _view.ReadInt32(SharedWindow.GuestProgress);
    internal bool GuestWindowReady => _view.ReadInt32(SharedWindow.GuestWindowReady) != 0;
    internal bool HostReady => _view.ReadInt32(8) == Port;
    internal void Tick()
    {
        if (_fault || (SharedGuest && ShouldExit())) return;
        try
        {
            if (dc.Boot.Class.ME?.controller is { } ctrl)
            {
                _originalMode ??= ctrl.mode;
                if (UsesKeyboard) ctrl.mode = dc.tool.Controller.Class.ENABLE_KEY;
                else SelectPad(ctrl);
            }
            var now = Environment.TickCount64;
            var window = Window.Class.getInstance.Invoke();
            if (window?.window == null || window.window.win == 0) return;
            if (window.window.win != _window)
            {
                _window = window.window.win;
                _layouts = 0;
                _nextLayout = now + 400;
            }
            if (_shared != null && now >= _nextLayout)
            {
                if (Seat == 0 && _shared.Owner != 0)
                {
                    const int vkF8 = 0x77, vkF9 = 0x78;
                    _shared.HandleShortcuts(_shared.Focused, GetAsyncKeyState(vkF8), GetAsyncKeyState(vkF9));
                }
                if (_shared.TryLayout(_window, Seat, now, out var area))
                    (_x, _y, _width, _height) = area;
            }
            else if (_shared == null && _layouts < 2 && now >= _nextLayout)
            {
                SetLayout();
                _layouts++;
                _nextLayout = now + 3000;
            }
            GetWindowThreadProcessId(GetForegroundWindow(), out var pid);
            bool wasFocused = _focused;
            _focused = MenuHost && !GuestWindowReady
                ? pid == Environment.ProcessId
                : _shared?.Focused ?? (pid != 0 && (pid == Environment.ProcessId || pid == _view.ReadInt32(4 * (1 - Seat))));
            // The two child windows share activation. Restore Heaps input if
            // SDL delivered a blur while the other renderer was being attached.
            if (_focused && _shared?.Attached == true && window.wasBlurred)
            {
                double x = 0, y = 0;
                window.wasBlurred = false;
                window.@event(new Event(new EventKind.EFocus(), ref x, ref y));
            }
            uint mask = 0;
            int revision = _view.ReadInt32(ProfileRevision);
            if (revision != _revision)
            {
                _revision = revision;
                _padSource = _padProfile = null;
                _bindings = LocalBindings.Load();
                _taps = 0;
            }
            int until = _view.ReadInt32(CaptureUntil);
            bool capturing = until != 0 && unchecked(until - Environment.TickCount) is > 0 and <= 180;
            if (capturing) mask = 0;
            else if (now < _testUntil) mask = _testMask;
            else if (_focused)
            {
                if (Device is Device.KeyboardLeft or Device.KeyboardRight)
                {
                    // A buffered tap lasts one sample only. Repeats and the low bit of
                    // GetAsyncKeyState must never extend a released physical key.
                    uint down = 0;
                    var bindings = PhysicalKeys;
                    for (int i = 0; i < bindings.Length; i++)
                    {
                        int key = bindings[i];
                        int state = GetAsyncKeyState(key);
                        if (Device == Device.KeyboardLeft && i == 21 && !_bindings.Keys.Contains(89))
                            state |= (int)GetAsyncKeyState(89);
                        if (Device == Device.KeyboardRight && LocalControls.HasNumberAlias(bindings, i))
                            state |= (int)GetAsyncKeyState(key - 48);
                        if (state < 0) down |= 1u << i;
                        if ((state & 1) != 0) _taps |= 1u << i;
                    }
                    mask = LocalControls.KeyboardFrame(down, _taps, _held, wasFocused);
                }
                else
                    mask = ReadPad(Device == Device.Pad1 ? 0 : 1, _bindings);
            }
            _taps = 0;
            _pressedPad = mask & ~_physical;
            if (!UsesKeyboard && _pressedPad != 0) _pressCount++;
            _physical = mask;
            if (!UsesKeyboard) mask &= (1u << 22) | (1u << 23);
            if (_focused && UsesKeyboard && !capturing)
                mask = _weaponTaps.Sample(mask, _held, now);
            else
                _weaponTaps = default;
            var changes = mask ^ _held;
            if (changes == 0) return;
            _dispatch = true;
            var keys = LocalControls.Output;
            for (var i = 0; i < keys.Length; i++)
            {
                var bit = 1u << i;
                if ((changes & bit) == 0) continue;
                EventKind kind = (mask & bit) != 0 ? new EventKind.EKeyDown() : new EventKind.EKeyUp();
                double x = 0, y = 0;
                var ev = new Event(kind, ref x, ref y) { keyCode = keys[i] };
                window.@event(ev);
            }
            if (UsesKeyboard && (mask & ~_held) != 0) _pressCount++;
            _held = mask;
        }
        catch (Exception ex)
        {
            _fault = true;
            Log.Error(ex, "[LocalCoop] input or window initialization failed");
        }
        finally { _dispatch = false; }
    }

    private void SetLayout()
    {
        var sdl = SdlWindow.Resolve(_window);
        var bounds = sdl.ScreenArea(Seat, _dual);
        if (sdl.ReadMode().Fullscreen != 0) sdl.SetFullscreen(0);
        sdl.SetBordered(false);
        if (!SetWindowPos(sdl.Hwnd, 0, bounds.X, bounds.Y, bounds.W, bounds.H, 0x0034))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        (_x, _y, _width, _height) = (bounds.X, bounds.Y, bounds.W, bounds.H);
        Log.Information("[LocalCoop] P{Seat} SDL{Major} window {X},{Y} {Width}x{Height}", Seat+1,sdl.Major,_x,_y,_width,_height);
    }

    internal object Probe() => new { Seat, shared = _shared?.Attached == true, owner = _shared?.Owner.ToInt64(), device = Device.ToString(), _pressCount, _focused, _fault, _held = UsesKeyboard ? _held : _physical, _x, _y, _width, _height,
#if DCMM_BETA
        geometry = _shared?.ProbeGeometry(),
#endif
        blurred = Window.Class.getInstance.Invoke()?.wasBlurred, left = UsesKeyboard ? Key.Class.isDown(65) : LocalControls.PadButton(_physical, 17),
        right = UsesKeyboard ? Key.Class.isDown(68) : LocalControls.PadButton(_physical, 18),
        jump = UsesKeyboard ? Key.Class.isDown(32) : LocalControls.PadButton(_physical, 0) };

#if DCMM_BETA
    // Simulate two raw joyGetPosEx reports, including a gap in WinMM device IDs.
    // Both instances receive the same reports and must select their own device.
    internal bool TestPs2(uint first, uint second, int layout, int ms)
    {
        if (!Tools.TestHarness.Enabled || Device is not (Device.Pad1 or Device.Pad2) ||
            layout is not (1 or 2) || first > 4095 || second > 4095) return false;
        uint Poll(uint id, ref LegacyPad.State state)
        {
            if (id is not (1 or 3)) return 167; // JOYERR_UNPLUGGED
            state.Buttons = id == 1 ? first : second;
            state.Pov = 65535;
            state.X = state.Y = 32768;
            return 0;
        }
        TestHold(LegacyPad.Read(Device == Device.Pad1 ? 0 : 1, layout == 2, 4, Poll), ms);
        return true;
    }
#endif

    internal void TestInput(int code, int ms)
    {
        // Synthetic device input passes through the same binding tables as hardware.
        uint mask = Device is Device.KeyboardLeft or Device.KeyboardRight
            ? LocalControls.Keyboard(Device, PhysicalKeys, key => key == code)
            : LocalControls.Pad((ushort)code, 0, 0, 0, 0, 0, 0);
        TestHold(mask, ms);
    }

    internal void TestHold(uint mask, int ms)
    {
        if (!Tools.TestHarness.Enabled) return;
        _testMask = mask;
        _testUntil = Environment.TickCount64 + System.Math.Clamp(ms, 0, 2500);
    }

    private static uint DecodePad(PadState pad) =>
        LocalControls.Pad(pad.Buttons, pad.LT, pad.RT, pad.LX, pad.LY, pad.RX, pad.RY);

#if DCMM_BETA
    internal bool TestPads(uint first, uint second, int duration)
    {
        if (!Tools.TestHarness.Enabled || Device is not (Device.Pad1 or Device.Pad2) ||
            duration is < 1 or > 2500) return false;
        static PadState Decode(uint raw) => new()
        {
            Buttons = (ushort)raw, LT = (byte)(raw >> 16), RT = (byte)(raw >> 24)
        };
        TestHold(DecodePad(Decode(Device == Device.Pad1 ? first : second)), duration);
        return true;
    }
#endif

    [StructLayout(LayoutKind.Sequential)]
    private struct PadState
    {
        public uint Packet;
        public ushort Buttons;
        public byte LT, RT;
        public short LX, LY, RX, RY;
    }
    [DllImport("user32")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32", SetLastError = true)] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int w, int h, int flags);
    [DllImport("user32")] private static extern nint GetForegroundWindow();
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(nint hwnd, out int pid);
    [DllImport("xinput1_4")] private static extern uint XInputGetState(uint index, out PadState state);
}
