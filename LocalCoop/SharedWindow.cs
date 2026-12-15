using System.IO.MemoryMappedFiles;
using System.Text;
using System.Runtime.InteropServices;
using Serilog;

namespace DeadCellsMultiplayerMod.LocalCoop;

// Both games keep their own SDL renderer. Only P1 creates and pumps the
// outer frame, on the same thread as its SDL window.
internal sealed class SharedWindow(MemoryMappedViewAccessor view)
{
    internal nint Owner { get; private set; }
    private nint _child, _sdl, _oldProc;
    private int _style, _bordered;
    private uint _fullscreen;
    private Rect _saved;
    private long _next;
    private WindowProc? _proc;
    private delegate nint WindowProc(nint hwnd, uint msg, nint w, nint l);
    internal bool Attached => Owner != 0 && _child != 0 && GetParent(_child) == Owner;
    internal bool Focused => Attached && GetAncestor(GetForegroundWindow(), 2) == Owner && !IsIconic(Owner);

    private nint Dispatch(nint hwnd, uint msg, nint w, nint l)
    {
        // A static frame can consume the non-client click before WM_CLOSE.
        // Use one close request for the caption button, system menu and Alt+F4.
        if (msg == 0x10 || (msg == 0x112 && ((long)w & 0xfff0) == 0xf060) ||
            (msg == 0xa1 && w == 20))
        {
            view.Write(12, 1);
            PostMessageW(_child, 0x10, 0, 0);
            return 0;
        }
        return CallWindowProcW(_oldProc, hwnd, msg, w, l);
    }

    private static nint FindGameWindow()
    {
        nint result = 0;
        EnumThreadWindows(GetCurrentThreadId(), (h, _) =>
        {
            var name = new StringBuilder(128);
            GetClassNameW(h, name, name.Capacity);
            if (!name.ToString().StartsWith("SDL", StringComparison.OrdinalIgnoreCase)) return true;
            result = h;
            return false;
        }, 0);
        if (result != 0) return result;
        using var p = System.Diagnostics.Process.GetCurrentProcess();
        return p.MainWindowHandle;
    }

    internal void HideGuest()
    {
        if (_child != 0 && GetWindowThreadProcessId(_child, out var pid) != 0 && pid == Environment.ProcessId)
            ShowWindow(_child, 0);
    }

    internal void Restore(int seat)
    {
        // P2 is exiting. Reparenting it to the desktop here flashes a second
        // standalone game window, or leaves it open if title cleanup is delayed.
        if (seat == 1)
        {
            HideGuest();
            return;
        }
        if (_child != 0 && _sdl != 0)
        {
            SetParent(_child, 0);
            SetWindowLongW(_child, -16, _style);
            SDL_SetWindowBordered(_sdl, _bordered);
            SetWindowPos(_child, 0, _saved.L, _saved.T, _saved.R-_saved.L, _saved.B-_saved.T, 0x0064);
            SDL_SetWindowFullscreen(_sdl, _fullscreen);
        }
        if (seat == 0 && Owner != 0)
        {
            view.Write(16, 0L);
            SetWindowLongPtrW(Owner, -4, _oldProc);
            DestroyWindow(Owner);
            _proc = null;
        }
        _child = Owner = 0;
    }

    internal static (int X,int Y,int W,int H) Area(int seat,int w,int h) =>
        seat == 0 ? (0, 0, w/2, h) : (w/2, 0, w-w/2, h);

    // Bytes 24..27 are set by the guest on its render thread, not when
    // the launcher starts. Leave the host window alone during file preparation.
    internal const int GuestWindowReady = 24;
    internal const int GuestProgress = 28;
    internal bool TryLayout(nint window, int seat, long now, out (int,int,int,int) area)
    {
        area = default;
        if (seat == 1 && view.ReadInt32(12) != 0) { HideGuest(); return false; }
        if (now < _next) return false;
        _next = now + 125;
        if (Owner == 0 && seat == 0 && view.ReadInt32(GuestWindowReady) == 0) return false;
        if (Owner == 0 && seat == 1)
        {
            view.Write(GuestWindowReady, 1);
            var frame = (nint)view.ReadInt64(16);
            if (frame == 0 || GetWindowThreadProcessId(frame, out var pid) == 0 ||
                pid != view.ReadInt32(0)) return false;
            Owner = frame;
        }
        if (_sdl != window || !Attached)
        {
            var h = _sdl == window ? _child : FindGameWindow();
            if (h == 0 || h == Owner || GetWindowThreadProcessId(h, out var ownPid) == 0 ||
                ownPid != Environment.ProcessId) return false;
            var flags = SDL_GetWindowFlags(window);
            _fullscreen = flags & 0x1001;
            _bordered = (flags & 16) == 0 ? 1 : 0;
            SDL_SetWindowFullscreen(window, 0);
            GetWindowRect(h, out _saved);
            if (seat == 0 && Owner == 0)
            {
                Owner = CreateWindowExW(0, "STATIC", "Dead Cells | Local Co-op", 0x02CF0000,
                    _saved.L, _saved.T, 1280, 720, 0, 0, 0, 0);
                if (Owner == 0) throw new InvalidOperationException("Cannot create local frame");
                _proc = Dispatch;
                _oldProc = SetWindowLongPtrW(Owner, -4, Marshal.GetFunctionPointerForDelegate(_proc));
                ShowWindow(Owner, 3);
                view.Write(16, (long)Owner);
            }
            _style = GetWindowLongW(h, -16);
            SDL_SetWindowBordered(window, 0);
            int oldStyle = GetWindowLongW(h, -16);
            const int popup = unchecked((int)0x80000000), child = 0x40000000, clipSiblings = 0x04000000;
            SetWindowLongW(h, -16, (oldStyle & ~(popup | 0x00CF0000)) | child | clipSiblings);
            SetParent(h, Owner);
            if (GetParent(h) != Owner)
            {
                SetWindowLongW(h, -16, oldStyle);
                throw new InvalidOperationException("Failed to attach game to local frame");
            }
            _sdl = window;
            _child = h;
            Log.Information("[LocalCoop] P{Seat} attached to shared window {Owner}", seat+1, Owner);
        }
        if (IsIconic(Owner) || !GetClientRect(Owner, out var bounds) || bounds.R < 2 || bounds.B < 1) return false;
        var r = Area(seat, bounds.R, bounds.B);
        area = r;
        if (GetWindowRect(_child, out var current))
        {
            var point = new Point { X = current.L, Y = current.T };
            ScreenToClient(Owner, ref point);
            if (point.X == r.X && point.Y == r.Y && current.R-current.L == r.W && current.B-current.T == r.H)
                return true;
        }
        SetWindowPos(_child, 0, r.X, r.Y, r.W, r.H, 0x0074); // no activation or z-order change
        return true;
    }

    private delegate bool EnumCallback(nint hwnd, nint data);
    [DllImport("kernel32")] private static extern uint GetCurrentThreadId();
    [DllImport("user32")] private static extern bool EnumThreadWindows(uint thread, EnumCallback cb, nint data);
    [DllImport("user32", CharSet=CharSet.Unicode)] private static extern int GetClassNameW(nint h, StringBuilder name, int max);
    [DllImport("user32", CharSet=CharSet.Unicode)] private static extern nint CreateWindowExW(int ex,string cls,string name,int style,int x,int y,int w,int h,nint parent,nint menu,nint instance,nint param);
    [DllImport("user32")] private static extern bool ShowWindow(nint h,int cmd);
    [DllImport("user32")] private static extern bool DestroyWindow(nint h);
    [DllImport("user32")] private static extern nint SetWindowLongPtrW(nint h,int index,nint value);
    [DllImport("user32")] private static extern nint CallWindowProcW(nint proc,nint h,uint msg,nint w,nint l);
    [DllImport("user32")] private static extern bool PostMessageW(nint h,uint msg,nint w,nint l);
    [DllImport("SDL2", CallingConvention=CallingConvention.Cdecl)] private static extern uint SDL_GetWindowFlags(nint w);
    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int L,T,R,B; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X,Y; }
    [DllImport("SDL2", CallingConvention=CallingConvention.Cdecl)] private static extern int SDL_SetWindowFullscreen(nint w, uint flags);
    [DllImport("SDL2", CallingConvention=CallingConvention.Cdecl)] private static extern void SDL_SetWindowBordered(nint w, int enabled);
    [DllImport("user32")] private static extern nint GetParent(nint window);
    [DllImport("user32")] private static extern nint SetParent(nint child, nint parent);
    [DllImport("user32")] private static extern nint GetAncestor(nint window, int flags);
    [DllImport("user32")] private static extern nint GetForegroundWindow();
    [DllImport("user32")] private static extern bool IsIconic(nint window);
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("user32")] private static extern int GetWindowLongW(nint window,int index);
    [DllImport("user32")] private static extern int SetWindowLongW(nint window,int index,int value);
    [DllImport("user32")] private static extern bool GetClientRect(nint window,out Rect rect);
    [DllImport("user32")] private static extern bool GetWindowRect(nint window,out Rect rect);
    [DllImport("user32")] private static extern bool ScreenToClient(nint window,ref Point point);
    [DllImport("user32")] private static extern bool SetWindowPos(nint window,nint after,int x,int y,int w,int h,int flags);
}
