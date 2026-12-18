using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using Serilog;

namespace DeadCellsMultiplayerMod.LocalCoop;

[Flags]
internal enum SplitLayout { SideBySide = 0, Stacked = 1, Swapped = 2, Monitors = 4 }

// Both games keep their own SDL renderer. Only P1 creates and pumps the
// frame(s), on the same thread as its SDL window.
internal sealed partial class SharedWindow(MemoryMappedViewAccessor view, bool windowed = false)
{
    internal nint Owner { get; private set; }
    private nint _child, _oldProc, _frame;
    private SdlWindow? _sdl;
    private int _style;
    private bool _bordered;
    private uint _fullscreen;
    private Rect _saved;
    private long _next;
    private SplitLayout _applied, _held;
    private bool _wasFocused;
    private WindowProc? _proc;
    private delegate nint WindowProc(nint hwnd, uint msg, nint w, nint l);
    internal bool Attached => _frame != 0 && _child != 0 && GetParent(_child) == _frame;
    internal bool Focused
    {
        get
        {
            if (!Attached || IsIconic(Owner)) return false;
            var root = GetAncestor(GetForegroundWindow(), 2);
            return root != 0 && (root == Owner || root == GuestFrame);
        }
    }

    private nint Dispatch(nint hwnd, uint msg, nint w, nint l)
    {
        // STATIC uses the system theme color, even with SS_BLACKRECT. Paint only
        // the exposed part of the frame (WS_CLIPCHILDREN) in solid black.
        if (msg == 0x14) return 1; // WM_ERASEBKGND
        if (msg == 0x0F) // WM_PAINT
        {
            var dc = BeginPaint(hwnd, out var paint);
            if (dc != 0)
            {
                var r = paint.Bounds;
                PatBlt(dc, r.L, r.T, r.R - r.L, r.B - r.T, 0x42); // BLACKNESS
                EndPaint(hwnd, ref paint);
            }
            return 0;
        }
        // A static frame can consume the non-client click before WM_CLOSE.
        // Use one close request for the caption button, system menu and Alt+F4.
        if (msg == 0x10 || (msg == 0x112 && ((long)w & 0xfff0) == 0xf060) ||
            (msg == 0xa1 && w == 20))
        {
            view.Write(12, 1);
            PostMessageW(_child, 0x10, 0, 0);
            return 0;
        }
        return CallWindowProcW(hwnd == _guestFrame ? _guestOldProc : _oldProc, hwnd, msg, w, l);
    }

#if DCMM_BETA
    internal object? ProbeGeometry()
    {
        if (!Attached) return null;
        using var pixels = new DesktopPixels();
        GetWindowRect(_frame, out var frame);
        GetWindowRect(_child, out var child);
        GetClientRect(_frame, out var client);
        var origin = new Point();
        ClientToScreen(_frame, ref origin);
        return new
        {
            layout = Layout.ToString(),
            frame = new[] { frame.L, frame.T, frame.R, frame.B },
            client = new[] { origin.X, origin.Y, origin.X+client.R, origin.Y+client.B },
            child = new[] { child.L, child.T, child.R, child.B }
        };
    }
#endif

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
        if (_child != 0 && _sdl != null)
        {
            SetParent(_child, 0);
            SetWindowLongW(_child, -16, _style);
            try
            {
                _sdl.SetBordered(_bordered);
                SetWindowPos(_child, 0, _saved.L, _saved.T, _saved.R-_saved.L, _saved.B-_saved.T, 0x0064);
                if (_fullscreen != 0) _sdl.SetFullscreen(_fullscreen);
            }
            catch (Exception ex) { Log.Warning(ex, "[LocalCoop] Could not restore the original window mode"); }
        }
        if (seat == 0 && Owner != 0)
        {
            view.Write(16, 0L);
            DestroyGuestFrame();
            SetWindowLongPtrW(Owner, -4, _oldProc);
            DestroyWindow(Owner);
            _proc = null;
        }
        _frame = _child = Owner = 0;
        _sdl = null;
    }

    internal static (int X,int Y,int W,int H) Area(int seat, int w, int h,
        SplitLayout layout = SplitLayout.SideBySide)
    {
        bool first = (seat == 0) != ((layout & SplitLayout.Swapped) != 0);
        if ((layout & SplitLayout.Stacked) != 0)
            return first ? (0, 0, w, h/2) : (0, h/2, w, h-h/2);
        return first ? (0, 0, w/2, h) : (w/2, 0, w-w/2, h);
    }

    // On an ultrawide SDL surface the game can leave old frames in the side bars.
    // Keep both stacked renderers the same width and let the parent paint the gutters.
    internal static (int X,int Y,int W,int H) RenderArea(int seat, int w, int h, SplitLayout layout)
    {
        var area = Area(seat, w, h, layout);
        if ((layout & SplitLayout.Stacked) == 0) return area;
        int width = Math.Min(w, h / 2 * 16 / 10);
        return ((w - width) / 2, area.Y, width, area.H);
    }

    // Bytes 24..27 are set by the guest on its render thread, not when
    // the launcher starts. Leave the host window alone during file preparation.
    internal const int GuestWindowReady = 24;
    internal const int GuestProgress = 28;
    internal const int LayoutOffset = 32;
    internal const int AudioOffset = 80;
    internal const int PageSize = AudioOffset + LocalAudioQueue.Size;
    internal SplitLayout Layout => (SplitLayout)view.ReadInt32(LayoutOffset);

    // Only P1 writes the shared layout. Ignore held keys when the frame regains
    // focus and accept a short tap even when both edges fell between two frames.
    internal void HandleShortcuts(bool focused, short f8, short f9)
    {
        SplitLayout down = (f8 < 0 ? SplitLayout.Stacked : 0) | (f9 < 0 ? SplitLayout.Swapped : 0);
        SplitLayout taps = ((f8 & 1) != 0 ? SplitLayout.Stacked : 0) | ((f9 & 1) != 0 ? SplitLayout.Swapped : 0);
        var changes = (down | taps) & ~_held;
        if (focused && _wasFocused && changes != 0)
        {
            var target = NextLayout(Layout, changes, _displays.Count >= 2);
            if (((Layout | target) & SplitLayout.Monitors) != 0) SetDisplayMode(target);
            else view.Write(LayoutOffset, (int)target);
        }
        _held = down;
        _wasFocused = focused;
    }

    internal bool TryLayout(nint window, int seat, long now, out (int,int,int,int) area)
    {
        area = default;
        if (seat == 1 && view.ReadInt32(12) != 0) { HideGuest(); return false; }
        if (seat == 0 && Owner != 0 && now >= _nextScan)
            ScanDisplays(now);
        var layout = Layout;
        if (now < _next && layout == _applied) return false;
        _next = now + 125;
        if (Owner == 0 && seat == 0 && view.ReadInt32(GuestWindowReady) == 0) return false;
        if (Owner == 0 && seat == 1)
        {
            view.Write(GuestWindowReady, 1);
            var owner = (nint)view.ReadInt64(16);
            if (owner == 0 || GetWindowThreadProcessId(owner, out var pid) == 0 ||
                pid != view.ReadInt32(0)) return false;
            Owner = owner;
        }
        if (_sdl?.Window != window || !Attached)
        {
            var sdl = SdlWindow.Resolve(window);
            var h = sdl.Hwnd;
            if (h == 0 || h == Owner || GetWindowThreadProcessId(h, out var ownPid) == 0 ||
                ownPid != Environment.ProcessId) return false;
            (_fullscreen, _bordered) = sdl.ReadMode();
            if (_fullscreen != 0) sdl.SetFullscreen(0);
            GetWindowRect(h, out _saved);
            _style = GetWindowLongW(h, -16);
            _sdl = sdl;
            _child = h;
            if (seat == 0 && Owner == 0)
            {
                Owner = CreateWindowExW(0, "STATIC", "Dead Cells | Local Co-op", 0x02CF0000,
                    _saved.L, _saved.T, 1280, 720, 0, 0, 0, 0);
                if (Owner == 0) throw new InvalidOperationException("Cannot create local frame");
                _proc = Dispatch;
                _oldProc = SetWindowLongPtrW(Owner, -4, Marshal.GetFunctionPointerForDelegate(_proc));
                ShowWindow(Owner, 3);
                ScanDisplays(now);
                layout = Layout;
                view.Write(16, (long)Owner);
            }
            sdl.SetBordered(false);
            int oldStyle = GetWindowLongW(h, -16);
            const int popup = unchecked((int)0x80000000), child = 0x40000000, clipSiblings = 0x04000000;
            const int minimized = 0x20000000, maximized = 0x01000000;
            SetWindowLongW(h, -16, (oldStyle & ~(popup | minimized | maximized | 0x00CF0000)) | child | clipSiblings);
            _frame = seat == 1 && layout.HasFlag(SplitLayout.Monitors) ? GuestFrame : Owner;
            if (_frame != 0) SetParent(h, _frame);
            if (_frame == 0 || GetParent(h) != _frame)
            {
                SetWindowLongW(h, -16, oldStyle);
                throw new InvalidOperationException("Failed to attach game to local frame");
            }
            Log.Information("[LocalCoop] P{Seat} attached to shared window {Owner} using SDL{Major}", seat+1, Owner, sdl.Major);
        }
        bool monitors = layout.HasFlag(SplitLayout.Monitors);
        var frame = seat == 1 && monitors ? GuestFrame : Owner;
        if (frame == 0 || IsIconic(Owner)) return false;
        if (frame != _frame)
        {
            SetParent(_child, frame);
            if (GetParent(_child) != frame) return false;
            _frame = frame;
        }
        bool changed = layout != _applied;
        _applied = layout;
        // Desktop placement uses physical pixels. Child coordinates always
        // use the actual client units of their own frame, starting at (0,0).
        if (!GetClientRect(frame, out var bounds) || bounds.R < 2 || bounds.B < 2) return false;
        var r = monitors ? (X: 0, Y: 0, W: bounds.R, H: bounds.B)
            : RenderArea(seat, bounds.R, bounds.B, layout);
        if (r.W <= 0 || r.H <= 0) return false;
        area = r;
        if (GetWindowRect(_child, out var current))
        {
            var point = new Point { X = current.L, Y = current.T };
            ScreenToClient(frame, ref point);
            if (point.X == r.X && point.Y == r.Y && current.R-current.L == r.W && current.B-current.T == r.H)
                return true;
        }
        if (!SetWindowPos(_child, 0, r.X, r.Y, r.W, r.H, 0x0174)) // discard old pixels, keep focus and z-order
            return false;
        if (changed && GetClientRect(_child, out var client))
            Log.Information("[LocalCoop] P{Seat} {Layout} target {X},{Y} {W}x{H}, client {CW}x{CH}",
                seat+1, layout, r.X, r.Y, r.W, r.H, client.R, client.B);
        return true;
    }

    [DllImport("user32", CharSet=CharSet.Unicode)] private static extern nint CreateWindowExW(int ex,string cls,string name,int style,int x,int y,int w,int h,nint parent,nint menu,nint instance,nint param);
    [DllImport("user32")] private static extern bool ShowWindow(nint h,int cmd);
    [DllImport("user32")] private static extern bool DestroyWindow(nint h);
    [DllImport("user32")] private static extern nint SetWindowLongPtrW(nint h,int index,nint value);
    [DllImport("user32")] private static extern nint CallWindowProcW(nint proc,nint h,uint msg,nint w,nint l);
    [DllImport("user32")] private static extern bool PostMessageW(nint h,uint msg,nint w,nint l);
    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int L,T,R,B; }
    [StructLayout(LayoutKind.Sequential, Size = 72)] // PAINTSTRUCT, including reserved bytes, Win64
    private struct Paint { public nint DC; public int Erase; public Rect Bounds; }
    [DllImport("user32")] private static extern nint BeginPaint(nint hwnd, out Paint paint);
    [DllImport("user32")] private static extern bool EndPaint(nint hwnd, ref Paint paint);
    [DllImport("gdi32")] private static extern bool PatBlt(nint dc, int x, int y, int w, int h, uint op);
    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X,Y; }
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
    [DllImport("user32")] private static extern bool ClientToScreen(nint window,ref Point point);
    [DllImport("user32")] private static extern bool ScreenToClient(nint window,ref Point point);
    [DllImport("user32")] private static extern bool SetWindowPos(nint window,nint after,int x,int y,int w,int h,int flags);
}
