using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using dc.hxd;
using Serilog;
using Window = dc.hxd.Window;

namespace DeadCellsMultiplayerMod.LocalCoop;

// Both the in-game host and the standalone launcher use the same seat and input path.
internal sealed class LocalSeat
{
    internal static LocalSeat? Current { get; private set; }
    private readonly SharedWindow? _shared;
    private readonly MemoryMappedFile _page;
    private readonly MemoryMappedViewAccessor _view;
    internal readonly int Seat;
    internal readonly Device Device;
    internal readonly int Port;
    private readonly bool _dual;
    private nint _window;
    private uint _held, _taps;
    private int _pressCount;
    private bool _dispatch, _fault;
    private long _nextLayout;
    private int _layouts;
    private long _testUntil;
    private uint _testMask;
    private int _x, _y, _width, _height;
    private bool _focused;
    private int? _originalMode;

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
        _page = MemoryMappedFile.CreateOrOpen("Local\\DCMM-" + pair.ToString("N"), 32);
        _view = _page.CreateViewAccessor();
        _view.Write(4 * seat, Environment.ProcessId);
        if (menuHost || Environment.GetEnvironmentVariable("DCMM_LOCAL_LAYOUT") == "single")
            _shared = new SharedWindow(_view);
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
        => Activate(new LocalSeat(pair, 0, device, port, true));

    private static void Activate(LocalSeat seat)
    {
        Current = seat;
        Log.Information("[LocalCoop] seat={Seat} device={Device} port={Port}", seat.Seat + 1, seat.Device, seat.Port);
        if (_installed) return;
        _installed = true;
        // Bypass the game's "last active controller" selection. Each local pad
        // is sampled separately and mapped to this copy's keyboard actions.
        dc.libs.heaps.Hook_GamePad.enableDevice += static (orig, self, pad) => { if (Current == null) orig(self, pad); };
        dc.tool.Hook_Controller.onAnyPadEnabled += static (orig, self, pad) => { if (Current == null) orig(self, pad); };
        Hook_Window.@event += (orig, self, e) =>
        {
            if (Current is not { } player) { orig(self, e); return; }
            // A short physical tap can start and end between two GetAsyncKeyState polls.
            if (!player._dispatch && e.kind.Index == EventKind.Indexes.EKeyDown &&
                player.Device is Device.KeyboardLeft or Device.KeyboardRight)
                player._taps |= LocalControls.Keyboard(player.Device, key => key == e.keyCode);
            if (!player._dispatch && e.kind.Index is EventKind.Indexes.EKeyDown or EventKind.Indexes.EKeyUp
                or EventKind.Indexes.ETextInput or EventKind.Indexes.EFocusLost) return;
            orig(self, e);
        };
        Hook__Key.onEvent += (orig, e) =>
        {
            if (Current is { } player && !player._dispatch && e.kind.Index is EventKind.Indexes.EKeyDown or EventKind.Indexes.EKeyUp) return;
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
        if (_held != 0)
        {
            _testMask = 0;
            _testUntil = Environment.TickCount64 + 1000;
            Tick();
        }
        if (_originalMode is { } mode && dc.Boot.Class.ME?.controller is { } controller)
            controller.mode = mode;
        _shared?.Restore(Seat);
        Current = null;
        _view.Dispose();
        _page.Dispose();
    }

    internal bool WeaponHeld(int slot) => slot is 0 or 1 && (_held & (1u << (6 + slot))) != 0;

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
                ctrl.mode = dc.tool.Controller.Class.ENABLE_KEY;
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
            uint mask = 0;
            if (now < _testUntil) mask = _testMask;
            else if (_focused)
            {
                if (Device is Device.KeyboardLeft or Device.KeyboardRight)
                {
                    // A buffered tap lasts one sample only. Repeats and the low bit of
                    // GetAsyncKeyState must never extend a released physical key.
                    uint down = 0;
                    var bindings = Device == Device.KeyboardLeft ? LocalControls.Left : LocalControls.Right;
                    for (int i = 0; i < bindings.Length; i++)
                    {
                        int key = bindings[i];
                        int state = GetAsyncKeyState(key);
                        if (Device == Device.KeyboardRight && key is >= 96 and <= 105)
                            state |= (int)GetAsyncKeyState(key - 48);
                        if (state < 0) down |= 1u << i;
                        if ((state & 1) != 0) _taps |= 1u << i;
                    }
                    mask = LocalControls.KeyboardFrame(down, _taps, _held, wasFocused);
                }
                else if (XInputGetState(Device == Device.Pad1 ? 0u : 1u, out var pad) == 0)
                    mask = LocalControls.Pad(pad.Buttons, pad.LT, pad.RT, pad.LX, pad.LY, pad.RX, pad.RY);
            }
            _taps = 0;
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
            if ((mask & ~_held) != 0) _pressCount++;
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
        var separate = _dual && SDL_GetNumVideoDisplays() >= 2;
        if (SDL_GetDisplayUsableBounds(separate ? Seat : 0, out var bounds) != 0)
            throw new InvalidOperationException("Cannot get SDL display bounds");
        var width = bounds.W / (separate ? 1 : 2);
        var x = bounds.X + (separate ? 0 : width * Seat);
        SDL_SetWindowFullscreen(_window, 0);
        SDL_SetWindowBordered(_window, 0);
        SDL_SetWindowSize(_window, width, bounds.H);
        SDL_SetWindowPosition(_window, x, bounds.Y);
        SDL_GetWindowPosition(_window, out _x, out _y);
        SDL_GetWindowSize(_window, out _width, out _height);
        Log.Information("[LocalCoop] P{Seat} window {X},{Y} {Width}x{Height}", Seat+1,_x,_y,_width,_height);
    }

    internal object Probe() => new { Seat, shared = _shared?.Attached == true, owner = _shared?.Owner.ToInt64(), device = Device.ToString(), _pressCount, _focused, _fault, _held, _x, _y, _width, _height,
        left = Key.Class.isDown(65), right = Key.Class.isDown(68), jump = Key.Class.isDown(32) };

    internal void TestInput(int code, int ms)
    {
        // Synthetic device input passes through the same binding tables as hardware.
        uint mask = Device is Device.KeyboardLeft or Device.KeyboardRight
            ? LocalControls.Keyboard(Device, key => key == code)
            : LocalControls.Pad((ushort)code, 0, 0, 0, 0, 0, 0);
        TestHold(mask, ms);
    }

    internal void TestHold(uint mask, int ms)
    {
        if (!Tools.TestHarness.Enabled) return;
        _testMask = mask;
        _testUntil = Environment.TickCount64 + System.Math.Clamp(ms, 0, 2500);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PadState
    {
        public uint Packet;
        public ushort Buttons;
        public byte LT, RT;
        public short LX, LY, RX, RY;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int X, Y, W, H; }

    [DllImport("user32")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32")] private static extern nint GetForegroundWindow();
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(nint hwnd, out int pid);
    [DllImport("xinput1_4")] private static extern uint XInputGetState(uint index, out PadState state);
    [DllImport("SDL2", CallingConvention=CallingConvention.Cdecl)] private static extern int SDL_GetNumVideoDisplays();
    [DllImport("SDL2", CallingConvention=CallingConvention.Cdecl)] private static extern int SDL_GetDisplayUsableBounds(int index, out Rect rect);
    [DllImport("SDL2", CallingConvention=CallingConvention.Cdecl)] private static extern int SDL_SetWindowFullscreen(nint w, uint flags);
    [DllImport("SDL2", CallingConvention=CallingConvention.Cdecl)] private static extern void SDL_SetWindowBordered(nint w, int enabled);
    [DllImport("SDL2", CallingConvention=CallingConvention.Cdecl)] private static extern void SDL_SetWindowPosition(nint w, int x, int y);
    [DllImport("SDL2", CallingConvention=CallingConvention.Cdecl)] private static extern void SDL_SetWindowSize(nint w, int width, int height);
    [DllImport("SDL2", CallingConvention=CallingConvention.Cdecl)] private static extern void SDL_GetWindowPosition(nint w, out int x, out int y);
    [DllImport("SDL2", CallingConvention=CallingConvention.Cdecl)] private static extern void SDL_GetWindowSize(nint w, out int width, out int height);
}
