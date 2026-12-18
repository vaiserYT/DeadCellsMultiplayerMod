using System.Runtime.InteropServices;
using Serilog;

namespace DeadCellsMultiplayerMod.LocalCoop;

internal sealed partial class SharedWindow
{
    // EnumDisplayMonitors can return virtualized sizes (e.g. 1707x1067 on
    // a 2560x1600 screen). Keep desktop placement and clipping in physical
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
        using var pixels = new DesktopPixels();
        _nextScan = now + 1500;
        if (_primary == 0) _primary = MonitorFromWindow(_child, 2);
        var found = new List<Rect>();
        if (!EnumDisplayMonitors(0, 0, (nint monitor, nint dc, ref Rect rect, nint data) =>
        {
            if (rect.R > rect.L && rect.B > rect.T && !found.Contains(rect))
                found.Insert(monitor == _primary ? 0 : found.Count, rect);
            return true;
        }, 0) || found.Count == 0) return;
#if DCMM_BETA
        if (Tools.TestHarness.Enabled && Environment.GetEnvironmentVariable("DCMM_TEST_SPLIT_DISPLAY") == "1")
        {
            var desktop = found[0];
            int mid = desktop.L + (desktop.R - desktop.L) * 3 / 7;
            found = [new Rect { L = mid, T = desktop.T, R = desktop.R, B = desktop.B },
                     new Rect { L = desktop.L, T = desktop.T + 120, R = mid, B = desktop.B - 40 }];
        }
#endif
        if (found.SequenceEqual(_displays)) return;
        bool gained = _displays.Count < 2 && found.Count >= 2;
        _displays = found;
        if (gained || Layout.HasFlag(SplitLayout.Monitors))
            SetDisplayMode((Layout & SplitLayout.Swapped) |
                (found.Count >= 2 ? SplitLayout.Monitors : SplitLayout.SideBySide));
    }

    internal static (int X,int Y,int W,int H) RelativeDisplay(
        (int L,int T,int R,int B) display, (int L,int T) origin) =>
        (display.L - origin.L, display.T - origin.T, display.R - display.L, display.B - display.T);

    private (int X,int Y,int W,int H) DisplayArea(int seat, SplitLayout layout)
    {
        int offset = LayoutOffset + 4 + 16 * (layout.HasFlag(SplitLayout.Swapped) ? 1-seat : seat);
        return (view.ReadInt32(offset), view.ReadInt32(offset+4), view.ReadInt32(offset+8), view.ReadInt32(offset+12));
    }

    // Keep one focus owner and clip out the unused desktop between unequal monitors.
    private void SetDisplayMode(SplitLayout target)
    {
        using var pixels = new DesktopPixels();
        if (target.HasFlag(SplitLayout.Monitors))
        {
            var a = _displays[0];
            var b = _displays[1];
            int x = Math.Min(a.L,b.L), y = Math.Min(a.T,b.T);
            ShowWindow(Owner, 9);
            SetWindowLongW(Owner, -16, unchecked((int)0x92000000)); // popup, visible, clip children
            var region = CreateRectRgn(0,0,0,0);
            for (int seat = 0; seat < 2; seat++)
            {
                var d = _displays[seat];
                var r = RelativeDisplay((d.L,d.T,d.R,d.B), (x,y));
                int offset = LayoutOffset + 4 + seat * 16;
                view.Write(offset, r.X);
                view.Write(offset+4, r.Y);
                view.Write(offset+8, r.W);
                view.Write(offset+12, r.H);
                var part = CreateRectRgn(r.X,r.Y,r.X+r.W,r.Y+r.H);
                CombineRgn(region, region, part, 2);
                DeleteObject(part);
            }
            if (SetWindowPos(Owner, 0, x, y, Math.Max(a.R,b.R)-x, Math.Max(a.B,b.B)-y, 0x34)
                && SetWindowRgn(Owner, region, true) != 0)
            {
                Log.Information("[LocalCoop] Displays {X1},{Y1} {W1}x{H1} and {X2},{Y2} {W2}x{H2}",
                    a.L, a.T, a.R-a.L, a.B-a.T, b.L, b.T, b.R-b.L, b.B-b.T);
                view.Write(LayoutOffset, (int)target);
                return;
            }
            DeleteObject(region);
            target &= ~SplitLayout.Monitors;
        }
        SetWindowRgn(Owner, 0, true);
        SetWindowLongW(Owner, -16, 0x12CF0000);
        var first = _displays[0];
        SetWindowPos(Owner, 0, first.L, first.T, Math.Min(1280,first.R-first.L), Math.Min(720,first.B-first.T), 0x34);
        ShowWindow(Owner, 3);
        view.Write(LayoutOffset, (int)target);
    }

    private delegate bool MonitorProc(nint monitor, nint dc, ref Rect rect, nint data);
    [DllImport("user32")] private static extern bool EnumDisplayMonitors(nint dc,nint clip,MonitorProc callback,nint data);
    [DllImport("user32")] private static extern nint MonitorFromWindow(nint window,int flags);
    [DllImport("user32")] private static extern int SetWindowRgn(nint hwnd,nint region,bool redraw);
    [DllImport("gdi32")] private static extern nint CreateRectRgn(int l,int t,int r,int b);
    [DllImport("gdi32")] private static extern int CombineRgn(nint dst,nint a,nint b,int mode);
    [DllImport("gdi32")] private static extern bool DeleteObject(nint handle);
}
