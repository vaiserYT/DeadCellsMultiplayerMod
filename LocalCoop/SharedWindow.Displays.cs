using System.Runtime.InteropServices;
using Serilog;

namespace DeadCellsMultiplayerMod.LocalCoop;

internal sealed partial class SharedWindow
{
    // EnumDisplayMonitors can return virtualized sizes (e.g. 1707x1067 on
    // a 2560x1600 screen). Keep desktop placement in physical
    // pixels. Do not change the DPI context that creates the SDL/parent HWNDs.
    private readonly struct DesktopPixels : IDisposable
    {
        private readonly nint _previous;
        public DesktopPixels()
        {
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 15063))
                _previous = SetThreadDpiAwarenessContext(-4); // PER_MONITOR_AWARE_V2
        }

        public void Dispose()
        {
            if (_previous != 0) SetThreadDpiAwarenessContext(_previous);
        }
    }

    [DllImport("user32")] private static extern nint SetThreadDpiAwarenessContext(nint context);

    private long _nextScan;
    private List<Rect> _displays = [];
    private nint _primary;

    internal static SplitLayout NextLayout(SplitLayout current, SplitLayout changes, bool dual)
    {
        var swap = (current ^ changes) & SplitLayout.Swapped;
        var mode = current & ~SplitLayout.Swapped;
        if (changes.HasFlag(SplitLayout.Stacked))
            mode = mode switch
            {
                SplitLayout.SideBySide => SplitLayout.Stacked,
                SplitLayout.Stacked when dual => SplitLayout.Monitors,
                _ => SplitLayout.SideBySide
            };
        return mode | swap;
    }

    private void ScanDisplays(long now)
    {
        _nextScan = now + 1500;
        var found = ReadDisplays();
        if (found.Count == 0) return;
        if (found.SequenceEqual(_displays))
        {
            if (!windowed && Layout.HasFlag(SplitLayout.Monitors) && !IsIconic(Owner))
                PlaceDisplays(Layout);
            return;
        }
        bool gained = _displays.Count < 2 && found.Count >= 2;
        _displays = found;
        if (gained || Layout.HasFlag(SplitLayout.Monitors))
            SetDisplayMode((Layout & SplitLayout.Swapped) |
                (found.Count >= 2 ? SplitLayout.Monitors : SplitLayout.SideBySide));
    }

    private List<Rect> ReadDisplays()
    {
        using var pixels = new DesktopPixels();
        if (_primary == 0) _primary = MonitorFromWindow(_child, 2);
        var found = new List<Rect>();
        if (!EnumDisplayMonitors(0, 0, (nint monitor, nint dc, ref Rect rect, nint data) =>
        {
            if (rect.R > rect.L && rect.B > rect.T && !found.Contains(rect))
                found.Insert(monitor == _primary ? 0 : found.Count, rect);
            return true;
        }, 0) || found.Count == 0) return [];
#if DCMM_BETA
        if (Tools.TestHarness.Enabled && Environment.GetEnvironmentVariable("DCMM_TEST_SPLIT_DISPLAY") == "1")
        {
            var desktop = found[0];
            int mid = desktop.L + (desktop.R - desktop.L) * 3 / 7;
            found = [new Rect { L = mid, T = desktop.T, R = desktop.R, B = desktop.B },
                     new Rect { L = desktop.L, T = desktop.T + 120, R = mid, B = desktop.B - 40 }];
        }
#endif
        return found;
    }

    // Never span mixed-DPI displays with one HWND. Windows can rescale
    // the entire popup (including its clipping region) for one monitor.
    // Both frames belong to the host and share the same close/focus policy.
    internal const int GuestFrameOffset = 40;
    private nint _guestFrame, _guestOldProc;
    private nint GuestFrame => (nint)view.ReadInt64(GuestFrameOffset);
    private const int Popup = unchecked((int)0x82000000); // WS_POPUP | WS_CLIPCHILDREN

    private bool EnsureGuestFrame()
    {
        if (_guestFrame != 0) return true;
        _guestFrame = CreateWindowExW(0, "STATIC", "Dead Cells | Local Co-op (P2)", Popup,
            0, 0, 1, 1, Owner, 0, 0, 0);
        if (_guestFrame == 0) return false;
        _guestOldProc = SetWindowLongPtrW(_guestFrame, -4, Marshal.GetFunctionPointerForDelegate(_proc!));
        view.Write(GuestFrameOffset, (long)_guestFrame);
        return true;
    }

    private void DestroyGuestFrame()
    {
        if (_guestFrame == 0) return;
        view.Write(GuestFrameOffset, 0L);
        SetWindowLongPtrW(_guestFrame, -4, _guestOldProc);
        DestroyWindow(_guestFrame);
        _guestFrame = 0;
    }

    internal static int DisplayIndex(int seat, SplitLayout layout) =>
        (layout & SplitLayout.Swapped) == 0 ? seat : 1 - seat;

    // Windows rounds each edge to a logical pixel then back to desktop
    // pixels (2560 / 1.5 -> 1707 -> 2561). Don't keep resizing a settled frame.
    internal static bool FitsDisplay((int L, int T, int R, int B) frame, (int L, int T, int R, int B) screen) =>
        Math.Abs(frame.L - screen.L) <= 1 && Math.Abs(frame.T - screen.T) <= 1 &&
        Math.Abs(frame.R - screen.R) <= 1 && Math.Abs(frame.B - screen.B) <= 1;

    internal static (int X, int Y, int W, int H) WindowedBounds(int left, int top, int right, int bottom)
    {
        int w = (right - left) * 4 / 5, h = (bottom - top) * 4 / 5;
        return (left + (right - left - w) / 2, top + (bottom - top - h) / 2, w, h);
    }

    // Only run on entry, a requested swap or a topology change. Windowed
    // players are free to move, resize and maximize either frame afterwards.
    private static bool PlaceWindow(nint frame, Rect display)
    {
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        var work = GetMonitorInfoW(MonitorFromRect(ref display, 2), ref info) ? info.Work : display;
        var r = WindowedBounds(work.L, work.T, work.R, work.B);
        if (IsZoomed(frame) || IsIconic(frame)) ShowWindow(frame, 9);
        SetWindowLongW(frame, -16, 0x12CF0000); // overlapped window + clip children
        return SetWindowPos(frame, 0, r.X, r.Y, r.W, r.H, 0x74);
    }

    private bool PlaceDisplays(SplitLayout layout, bool force = false)
    {
        using var pixels = new DesktopPixels();
        for (int seat = 0; seat < 2; seat++)
        {
            var frame = seat == 0 ? Owner : _guestFrame;
            var d = _displays[DisplayIndex(seat, layout)];
            if (windowed)
            {
                if (!PlaceWindow(frame, d)) return false;
                continue;
            }
            if (!force && GetWindowRect(frame, out var current) &&
                FitsDisplay((current.L, current.T, current.R, current.B), (d.L, d.T, d.R, d.B)))
                continue;
            if (!SetWindowPos(frame, 0, d.L, d.T, d.R-d.L, d.B-d.T, 0x74)) return false;
            Log.Information("[LocalCoop] P{Seat} display {X},{Y} {W}x{H}", seat+1, d.L,d.T,d.R-d.L,d.B-d.T);
        }
        return true;
    }

    private void SetDisplayMode(SplitLayout target)
    {
        if (target.HasFlag(SplitLayout.Monitors))
        {
            if (EnsureGuestFrame())
            {
                if (!windowed && !Layout.HasFlag(SplitLayout.Monitors))
                {
                    ShowWindow(Owner, 9);
                    SetWindowLongW(Owner, -16, Popup | 0x10000000);
                }
                if (PlaceDisplays(target, true))
                {
                    view.Write(LayoutOffset, (int)target);
                    return;
                }
            }
            Log.Warning("[LocalCoop] Could not place separate display frames, using split screen");
            target &= ~SplitLayout.Monitors;
        }
        if (_guestFrame != 0) ShowWindow(_guestFrame, 0);
        SetWindowLongW(Owner, -16, 0x12CF0000);
        var first = _displays[0];
        using (new DesktopPixels())
            SetWindowPos(Owner, 0, first.L, first.T, Math.Min(1280,first.R-first.L), Math.Min(720,first.B-first.T), 0x34);
        ShowWindow(Owner, 3);
        view.Write(LayoutOffset, (int)target);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public Rect Screen, Work; public uint Flags; }
    [DllImport("user32")] private static extern nint MonitorFromRect(ref Rect rect, int flags);
    [DllImport("user32")] private static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);
    [DllImport("user32")] private static extern bool IsZoomed(nint window);
    private delegate bool MonitorProc(nint monitor, nint dc, ref Rect rect, nint data);
    [DllImport("user32")] private static extern bool EnumDisplayMonitors(nint dc,nint clip,MonitorProc callback,nint data);
    [DllImport("user32")] private static extern nint MonitorFromWindow(nint window,int flags);
}
