param(
    [Parameter(Mandatory = $true)][string]$Action,
    [string]$Target = "",
    [string]$Arg = "",
    [string]$Out = "",
    [int]$MaxWidth = 1280
)

# Window capture and key input for the game windows used in the live test.
# Actions:
#   list                      - game windows (pid, hwnd, class, title, client size)
#   shot  -Target <hwnd> -Out <png>   - capture one window's client area
#   seq   -Target <hwnd> -Arg "enter;wait:300;down;hold:right:800"  - posted key messages (no focus needed)
#   focus -Target <hwnd>      - bring a window to the front
#   sendseq -Target <hwnd> -Arg "..." - same syntax, but real input after focusing the window

Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.Windows.Forms
if (-not ("DcWin" -as [type])) {
    Add-Type -ReferencedAssemblies System.Drawing -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
using System.Text;

public static class DcWin
{
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    public struct KEYBDINPUT { public ushort wVk; public ushort wScan; public uint dwFlags; public uint time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)]
    public struct MOUSEINPUT { public int dx; public int dy; public uint mouseData; public uint dwFlags; public uint time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Explicit)]
    public struct INPUTUNION { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; }
    [StructLayout(LayoutKind.Sequential)]
    public struct INPUT { public uint type; public INPUTUNION u; }

    public delegate bool EnumProc(IntPtr h, IntPtr l);

    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder sb, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr h, StringBuilder sb, int max);
    [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern bool ClientToScreen(IntPtr h, ref POINT p);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] public static extern uint MapVirtualKey(uint code, uint mapType);
    [DllImport("user32.dll")] public static extern uint SendInput(uint n, INPUT[] inputs, int size);
    [DllImport("user32.dll")] public static extern bool AttachThreadInput(uint a, uint b, bool attach);
    [DllImport("kernel32.dll")] public static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] public static extern bool BringWindowToTop(IntPtr h);

    public static void Key(ushort scan, bool extended, bool up)
    {
        var input = new INPUT[1];
        input[0].type = 1;
        input[0].u.ki.wScan = scan;
        input[0].u.ki.dwFlags = 0x0008u | (extended ? 0x0001u : 0u) | (up ? 0x0002u : 0u);
        SendInput(1, input, Marshal.SizeOf(typeof(INPUT)));
    }

    public static void MouseButton(bool down)
    {
        var input = new INPUT[1];
        input[0].type = 0;
        input[0].u.mi.dwFlags = down ? 0x0002u : 0x0004u;
        SendInput(1, input, Marshal.SizeOf(typeof(INPUT)));
    }

    public static bool Focus(IntPtr h)
    {
        if (IsIconic(h)) ShowWindow(h, 9);
        uint pid;
        uint target = GetWindowThreadProcessId(h, out pid);
        uint fg = GetWindowThreadProcessId(GetForegroundWindow(), out pid);
        uint me = GetCurrentThreadId();
        AttachThreadInput(me, fg, true);
        AttachThreadInput(me, target, true);
        BringWindowToTop(h);
        bool ok = SetForegroundWindow(h);
        AttachThreadInput(me, target, false);
        AttachThreadInput(me, fg, false);
        return ok && GetForegroundWindow() == h;
    }
}
"@
}

[void][DcWin]::SetProcessDPIAware()

$Keys = @{
    "enter" = @(0x0D, $false); "esc" = @(0x1B, $false); "space" = @(0x20, $false); "tab" = @(0x09, $false)
    "back" = @(0x08, $false); "shift" = @(0x10, $false); "ctrl" = @(0x11, $false)
    "left" = @(0x25, $true); "up" = @(0x26, $true); "right" = @(0x27, $true); "down" = @(0x28, $true)
    "delete" = @(0x2E, $true); "home" = @(0x24, $true); "end" = @(0x23, $true)
    "period" = @(0xBE, $false); "f1" = @(0x70, $false); "f2" = @(0x71, $false); "f3" = @(0x72, $false)
    "f5" = @(0x74, $false); "f11" = @(0x7A, $false)
}

function Resolve-Key([string]$name) {
    $n = $name.ToLowerInvariant()
    if ($Keys.ContainsKey($n)) { return $Keys[$n] }
    if ($n.Length -eq 1) {
        $c = [int][char]$n.ToUpperInvariant()
        if (($c -ge 0x30 -and $c -le 0x39) -or ($c -ge 0x41 -and $c -le 0x5A)) { return @($c, $false) }
    }
    throw "unknown key '$name'"
}

function Get-GameWindows {
    $pids = @(Get-Process | Where-Object { $_.ProcessName -match '^(DeadCellsModding|deadcells|deadcells_gl)$' } | ForEach-Object { [uint32]$_.Id })
    $found = New-Object System.Collections.ArrayList
    $cb = [DcWin+EnumProc] {
        param($h, $l)
        $procId = [uint32]0
        [void][DcWin]::GetWindowThreadProcessId($h, [ref]$procId)
        if ($pids -contains $procId -and [DcWin]::IsWindowVisible($h)) {
            $t = New-Object System.Text.StringBuilder 256
            $c = New-Object System.Text.StringBuilder 256
            [void][DcWin]::GetWindowText($h, $t, 256)
            [void][DcWin]::GetClassName($h, $c, 256)
            $r = New-Object DcWin+RECT
            [void][DcWin]::GetClientRect($h, [ref]$r)
            [void]$found.Add([pscustomobject]@{
                Pid = $procId; Hwnd = $h.ToInt64(); Class = $c.ToString(); Title = $t.ToString()
                W = $r.R - $r.L; H = $r.B - $r.T; Minimized = [DcWin]::IsIconic($h)
            })
        }
        return $true
    }
    [void][DcWin]::EnumWindows($cb, [IntPtr]::Zero)
    return $found
}

function Save-Shot([IntPtr]$h, [string]$path) {
    $r = New-Object DcWin+RECT
    [void][DcWin]::GetClientRect($h, [ref]$r)
    $w = $r.R - $r.L; $ht = $r.B - $r.T
    if ($w -le 0 -or $ht -le 0) { throw "window has no client area (minimized?)" }

    $wr = New-Object DcWin+RECT
    [void][DcWin]::GetWindowRect($h, [ref]$wr)
    $full = New-Object System.Drawing.Bitmap ($wr.R - $wr.L), ($wr.B - $wr.T)
    $g = [System.Drawing.Graphics]::FromImage($full)
    $hdc = $g.GetHdc()
    $ok = [DcWin]::PrintWindow($h, $hdc, 2)
    $g.ReleaseHdc($hdc)
    $g.Dispose()

    $origin = New-Object DcWin+POINT
    [void][DcWin]::ClientToScreen($h, [ref]$origin)
    $ox = $origin.X - $wr.L; $oy = $origin.Y - $wr.T
    $client = $full.Clone((New-Object System.Drawing.Rectangle $ox, $oy, $w, $ht), $full.PixelFormat)
    $full.Dispose()

    $scale = [Math]::Min(1.0, $MaxWidth / [double]$w)
    $tw = [int]($w * $scale); $th = [int]($ht * $scale)
    $small = New-Object System.Drawing.Bitmap $tw, $th
    $g2 = [System.Drawing.Graphics]::FromImage($small)
    $g2.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBilinear
    $g2.DrawImage($client, 0, 0, $tw, $th)
    $g2.Dispose(); $client.Dispose()
    $small.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
    $small.Dispose()
    "saved $path  client=${w}x${ht} scaled=${tw}x${th} printWindow=$ok"
}

function Post-Key([IntPtr]$h, $key, [bool]$up) {
    $vk = [uint32]$key[0]; $ext = [bool]$key[1]
    $scan = [DcWin]::MapVirtualKey($vk, 0)
    $l = 1 -bor ($scan -shl 16)
    if ($ext) { $l = $l -bor (1 -shl 24) }
    if ($up) {
        $l = [int64]$l -bor 0x40000000 -bor 0x80000000
        [void][DcWin]::PostMessage($h, 0x0101, [IntPtr]$vk, [IntPtr]([int64]$l))
    } else {
        [void][DcWin]::PostMessage($h, 0x0100, [IntPtr]$vk, [IntPtr]([int64]$l))
    }
}

function Real-Key($key, [bool]$up) {
    $vk = [uint32]$key[0]; $ext = [bool]$key[1]
    $scan = [uint16][DcWin]::MapVirtualKey($vk, 0)
    [DcWin]::Key($scan, $ext, $up)
}

function Run-Seq([IntPtr]$h, [string]$seq, [bool]$real) {
    foreach ($raw in $seq.Split(';')) {
        $step = $raw.Trim()
        if ($step.Length -eq 0) { continue }
        $parts = $step.Split(':')
        switch ($parts[0].ToLowerInvariant()) {
            "wait" { Start-Sleep -Milliseconds ([int]$parts[1]) }
            "click" {
                # Coordinates are given in a 1000-pixel-wide screenshot of the client area.
                $r = New-Object DcWin+RECT
                [void][DcWin]::GetClientRect($h, [ref]$r)
                $f = ($r.R - $r.L) / 1000.0
                $x = [int]([double]$parts[1] * $f); $y = [int]([double]$parts[2] * $f)
                $lp = [IntPtr]([int64](($y -shl 16) -bor ($x -band 0xFFFF)))
                [void][DcWin]::PostMessage($h, 0x0200, [IntPtr]0, $lp)
                Start-Sleep -Milliseconds 120
                [void][DcWin]::PostMessage($h, 0x0200, [IntPtr]0, $lp)
                Start-Sleep -Milliseconds 120
                [void][DcWin]::PostMessage($h, 0x0201, [IntPtr]1, $lp)
                Start-Sleep -Milliseconds 90
                [void][DcWin]::PostMessage($h, 0x0202, [IntPtr]0, $lp)
                Start-Sleep -Milliseconds 150
            }
            "slowclick" {
                $r = New-Object DcWin+RECT
                [void][DcWin]::GetClientRect($h, [ref]$r)
                $f = ($r.R - $r.L) / 1000.0
                $x = [int]([double]$parts[1] * $f); $y = [int]([double]$parts[2] * $f)
                $lp = [IntPtr]([int64](($y -shl 16) -bor ($x -band 0xFFFF)))
                [void][DcWin]::PostMessage($h, 0x0200, [IntPtr]0, $lp)
                Start-Sleep -Milliseconds 200
                [void][DcWin]::PostMessage($h, 0x0201, [IntPtr]1, $lp)
                Start-Sleep -Milliseconds 150
                [void][DcWin]::PostMessage($h, 0x0200, [IntPtr]1, $lp)
                Start-Sleep -Milliseconds 250
                [void][DcWin]::PostMessage($h, 0x0202, [IntPtr]0, $lp)
                Start-Sleep -Milliseconds 150
                [void][DcWin]::PostMessage($h, 0x0200, [IntPtr]0, $lp)
                Start-Sleep -Milliseconds 150
            }
            "realclick" {
                # Real cursor + real button, for input the game ignores when it is only posted.
                # The cursor is put back where it was.
                $r = New-Object DcWin+RECT
                [void][DcWin]::GetClientRect($h, [ref]$r)
                $f = ($r.R - $r.L) / 1000.0
                $p = New-Object DcWin+POINT
                $p.X = [int]([double]$parts[1] * $f); $p.Y = [int]([double]$parts[2] * $f)
                [void][DcWin]::ClientToScreen($h, [ref]$p)
                $old = [System.Windows.Forms.Cursor]::Position
                [System.Windows.Forms.Cursor]::Position = New-Object System.Drawing.Point $p.X, $p.Y
                Start-Sleep -Milliseconds 150
                [DcWin]::MouseButton($true)
                Start-Sleep -Milliseconds 90
                [DcWin]::MouseButton($false)
                Start-Sleep -Milliseconds 150
                [System.Windows.Forms.Cursor]::Position = $old
            }
            "move" {
                $r = New-Object DcWin+RECT
                [void][DcWin]::GetClientRect($h, [ref]$r)
                $f = ($r.R - $r.L) / 1000.0
                $x = [int]([double]$parts[1] * $f); $y = [int]([double]$parts[2] * $f)
                $lp = [IntPtr]([int64](($y -shl 16) -bor ($x -band 0xFFFF)))
                [void][DcWin]::PostMessage($h, 0x0200, [IntPtr]0, $lp)
                Start-Sleep -Milliseconds 120
            }
            "hold" {
                $k = Resolve-Key $parts[1]
                if ($real) { Real-Key $k $false } else { Post-Key $h $k $false }
                Start-Sleep -Milliseconds ([int]$parts[2])
                if ($real) { Real-Key $k $true } else { Post-Key $h $k $true }
                Start-Sleep -Milliseconds 60
            }
            "down" { if ($parts.Length -gt 1 -and $parts[1] -eq "key") { $k = Resolve-Key $parts[2]; if ($real) { Real-Key $k $false } else { Post-Key $h $k $false } } else { $k = Resolve-Key "down"; if ($real) { Real-Key $k $false; Start-Sleep -Milliseconds 70; Real-Key $k $true } else { Post-Key $h $k $false; Start-Sleep -Milliseconds 70; Post-Key $h $k $true }; Start-Sleep -Milliseconds 120 } }
            "release" { $k = Resolve-Key $parts[1]; if ($real) { Real-Key $k $true } else { Post-Key $h $k $true } }
            "type" {
                foreach ($ch in $parts[1].ToCharArray()) {
                    $name = if ($ch -eq '.') { "period" } else { [string]$ch }
                    $k = Resolve-Key $name
                    if ($real) { Real-Key $k $false; Start-Sleep -Milliseconds 40; Real-Key $k $true } else { Post-Key $h $k $false; Start-Sleep -Milliseconds 40; Post-Key $h $k $true }
                    Start-Sleep -Milliseconds 70
                }
            }
            default {
                $k = Resolve-Key $parts[0]
                if ($real) { Real-Key $k $false; Start-Sleep -Milliseconds 70; Real-Key $k $true } else { Post-Key $h $k $false; Start-Sleep -Milliseconds 70; Post-Key $h $k $true }
                Start-Sleep -Milliseconds 120
            }
        }
    }
}

switch ($Action) {
    "list" { Get-GameWindows | Format-Table -AutoSize | Out-String -Width 200 }
    "shot" { Save-Shot ([IntPtr][int64]$Target) $Out }
    "seq" { Run-Seq ([IntPtr][int64]$Target) $Arg $false; "posted: $Arg" }
    "focus" { "focused=" + [DcWin]::Focus([IntPtr][int64]$Target) }
    "sendseq" {
        $h = [IntPtr][int64]$Target
        $previous = [DcWin]::GetForegroundWindow()
        $ok = [DcWin]::Focus($h)
        Start-Sleep -Milliseconds 350
        if (-not $ok) { "could not focus window; nothing sent"; break }
        Run-Seq $h $Arg $true
        if ($previous -ne [IntPtr]::Zero -and $previous -ne $h) { [void][DcWin]::Focus($previous) }
        "sent (focused): $Arg"
    }
    default { throw "unknown action $Action" }
}
