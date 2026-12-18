using System.Runtime.InteropServices;

namespace DeadCellsMultiplayerMod.LocalCoop;

// Bind only to the runtime already used by this game process. Probing by
// loading "SDL2" can find the vanilla game's x86 DLL or a copy on PATH.
internal sealed class SdlWindow
{
    private readonly nint _module;
    internal nint Window { get; }
    internal nint Hwnd { get; }
    internal int Major { get; }
    private const uint Video = 0x20, Borderless = 0x10;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint GetModuleHandleW(string name);

    // All supported DCCM processes are Windows x64. SDL3 bool is one byte,
    // whereas SDL2 uses int for SDL_bool and 0 for successful status codes.
    private delegate uint WasInit(uint flags);
    private delegate nint GetList(out int count);
    private delegate void Free(nint data);
    private delegate nint ErrorText();
    private delegate uint GetProperties(nint window);
    private delegate nint GetPointer(uint properties, [MarshalAs(UnmanagedType.LPUTF8Str)] string key, nint fallback);
    private delegate void GetVersion(out Version2 version);
    private delegate int GetWmInfo(nint window, ref WmInfo2 info);
    private delegate uint Flags2(nint window);
    private delegate ulong Flags3(nint window);
    private delegate int Fullscreen2(nint window, uint flags);
    private delegate void Bordered2(nint window, int enabled);
    private delegate byte Toggle3(nint window, byte enabled);
    private delegate int DisplayCount2();
    private delegate int Bounds2(int index, out Rect bounds);
    private delegate byte Bounds3(uint display, out Rect bounds);

    [StructLayout(LayoutKind.Sequential)]
    private struct Version2 { public byte Major, Minor, Patch; }

    // SDL_SysWMinfo: version, aligned subsystem enum and 64-byte platform union.
    [StructLayout(LayoutKind.Explicit, Size = 72)]
    private struct WmInfo2
    {
        [FieldOffset(0)] public Version2 Version;
        [FieldOffset(4)] public int Subsystem;
        [FieldOffset(8)] public nint Hwnd;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Rect { public int X, Y, W, H; }

    private static T Export<T>(nint module, string name) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(module, name));

    private T Bind<T>(string name) where T : Delegate => Export<T>(_module, name);

    private static bool VideoActive(nint module) =>
        module != 0 && (Export<WasInit>(module, "SDL_WasInit")(Video) & Video) != 0;

    internal static SdlWindow Resolve(nint window)
    {
        if (window == 0) throw new ArgumentException("Missing SDL window", nameof(window));
        var sdl3 = GetModuleHandleW("SDL3.dll");
        if (VideoActive(sdl3))
        {
            // SDL2-compat can have both libraries loaded. Compare pointers
            // before sending a window to an API with a different ABI.
            var release = Export<Free>(sdl3, "SDL_free");
            var windows = Export<GetList>(sdl3, "SDL_GetWindows")(out int count);
            if (windows == 0) throw new InvalidOperationException("Cannot enumerate SDL3 windows");
            try
            {
                for (int i = 0; i < count; i++)
                    if (Marshal.ReadIntPtr(windows, i * IntPtr.Size) == window)
                        return new SdlWindow(sdl3, 3, window);
            }
            finally { release(windows); }
        }
        var sdl2 = GetModuleHandleW("SDL2.dll");
        if (VideoActive(sdl2)) return new SdlWindow(sdl2, 2, window);
        throw new InvalidOperationException("No active SDL2 or SDL3 video driver owns the game window");
    }

    private SdlWindow(nint module, int major, nint window)
    {
        _module = module;
        Major = major;
        Window = window;
        if (major == 3)
        {
            var properties = Bind<GetProperties>("SDL_GetWindowProperties")(window);
            Hwnd = Bind<GetPointer>("SDL_GetPointerProperty")(properties, "SDL.window.win32.hwnd", 0);
        }
        else
        {
            WmInfo2 info = default;
            Bind<GetVersion>("SDL_GetVersion")(out info.Version);
            if (info.Version.Major == 2 && Bind<GetWmInfo>("SDL_GetWindowWMInfo")(window, ref info) != 0 &&
                info.Subsystem == 1) Hwnd = info.Hwnd; // SDL_SYSWM_WINDOWS
        }
        if (Hwnd == 0) throw Failure("resolve the game HWND");
    }

    private InvalidOperationException Failure(string action) =>
        new($"SDL{Major} could not {action}: {Marshal.PtrToStringUTF8(Bind<ErrorText>("SDL_GetError")())}");

    internal (uint Fullscreen, bool Bordered) ReadMode()
    {
        // SDL2_FULLSCREEN_DESKTOP includes the 0x1000 bit. In SDL3 that
        // bit means mouse capture, so only preserve SDL_WINDOW_FULLSCREEN.
        ulong flags = Major == 3 ? Bind<Flags3>("SDL_GetWindowFlags")(Window)
                                 : Bind<Flags2>("SDL_GetWindowFlags")(Window);
        return ((uint)flags & (Major == 3 ? 1u : 0x1001u), (flags & Borderless) == 0);
    }

    internal void SetFullscreen(uint flags)
    {
        bool ok = Major == 3 ? Bind<Toggle3>("SDL_SetWindowFullscreen")(Window, (byte)(flags == 0 ? 0 : 1)) != 0
                             : Bind<Fullscreen2>("SDL_SetWindowFullscreen")(Window, flags) == 0;
        if (!ok) throw Failure("change fullscreen mode");
    }

    internal void SetBordered(bool enabled)
    {
        if (Major == 2) Bind<Bordered2>("SDL_SetWindowBordered")(Window, enabled ? 1 : 0);
        else if (Bind<Toggle3>("SDL_SetWindowBordered")(Window, (byte)(enabled ? 1 : 0)) == 0)
            throw Failure("change window borders");
    }

    internal Rect ScreenArea(int seat, bool dual)
    {
        Rect bounds;
        bool separate;
        if (Major == 2)
        {
            separate = dual && Bind<DisplayCount2>("SDL_GetNumVideoDisplays")() >= 2;
            if (Bind<Bounds2>("SDL_GetDisplayUsableBounds")(separate ? seat : 0, out bounds) != 0)
                throw Failure("get display bounds");
        }
        else
        {
            var release = Bind<Free>("SDL_free");
            var displays = Bind<GetList>("SDL_GetDisplays")(out int count);
            if (displays == 0) throw Failure("enumerate displays");
            try
            {
                separate = dual && count >= 2;
                if (count < 1 || Bind<Bounds3>("SDL_GetDisplayUsableBounds")(
                    (uint)Marshal.ReadInt32(displays, separate ? seat * sizeof(uint) : 0), out bounds) == 0)
                    throw Failure("get display bounds");
            }
            finally { release(displays); }
        }
        if (!separate)
        {
            var area = SharedWindow.Area(seat, bounds.W, bounds.H);
            bounds.X += area.X;
            bounds.W = area.W;
        }
        return bounds;
    }
}
