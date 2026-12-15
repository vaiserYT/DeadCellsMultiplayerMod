# Run from the installed mod folder, or supply -GameRoot and -ModRoot.
[CmdletBinding()]
param(
    [string] $GameRoot,
    [string] $Player1Name = 'Player 1',
    [string] $Player2Name = 'Player 2',
    [string] $ModRoot,
    [string] $ProfileRoot = (Join-Path $env:LOCALAPPDATA 'DeadCellsMultiplayerMod\LocalCoop'),
    [ValidateSet('keyboard','mixed','pads')] [string] $Controls = 'keyboard',
    [ValidateSet('single','split','monitors')] [string] $Layout = 'single',
    [ValidateSet('lobby','new','continue')] [string] $Run = 'lobby',
    [switch] $PrepareOnly,
    [switch] $MenuHostOnly,
    [guid] $GuestPair,
    [int] $HostPort,
    [int] $HostProcessId,
    [ValidateRange(0,9)] [int] $GuestSlot = 1,
    [ValidateRange(0,9)] [int] $HostSlot = 0,
    [string] $SharedStore,
    [switch] $TestHarness
)
$ErrorActionPreference = 'Stop'
if (!$ModRoot) { $ModRoot = $PSScriptRoot }
if (!$GameRoot) {
    $GameRoot = Join-Path $PSScriptRoot '..\..\..'
    if (!(Test-Path -LiteralPath "$GameRoot\res.pak") -and $env:DCCM_MDK_ROOT) {
        $GameRoot = Join-Path $env:DCCM_MDK_ROOT '..\..\..'
    }
}
$GameRoot = (Resolve-Path -LiteralPath $GameRoot).Path.TrimEnd('\')
$ModRoot = (Resolve-Path -LiteralPath $ModRoot).Path.TrimEnd('\')
$ProfileRoot = [IO.Path]::GetFullPath($ProfileRoot).TrimEnd('\')
if ($ProfileRoot -eq $GameRoot -or $ProfileRoot.StartsWith("$GameRoot\", [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Local profiles must be outside the game directory.'
}
foreach ($file in 'res.pak','coremod\core\host\startup\DeadCellsModding.exe','coremod\ModCoreVersion.txt') {
    if (!(Test-Path -LiteralPath "$GameRoot\$file" -PathType Leaf)) {
        throw "Missing $file. Install DCCM and run the game once before local play."
    }
}
if (!(Test-Path -LiteralPath "$ModRoot\DeadCellsMultiplayerMod.dll")) { throw 'Run this from the installed multiplayer mod folder.' }
$devices = switch ($Controls) {
    keyboard { 'KeyboardLeft','KeyboardRight' }
    mixed    { 'KeyboardLeft','Pad1' }
    pads     { 'Pad1','Pad2' }
}
$utf8 = [Text.UTF8Encoding]::new($false)
function New-LocalDirectory([string] $Path) {
    [void][IO.Directory]::CreateDirectory($Path)
    if ((Get-Item -LiteralPath $Path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw "Refusing linked local profile directory $Path"
    }
}
function Copy-LocalFile([IO.FileInfo] $Source, [string] $Destination) {
    if (Test-Path -LiteralPath $Destination) {
        $old = Get-Item -LiteralPath $Destination -Force
        if ($old.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Linked file $Destination" }
        if ($old.Length -eq $Source.Length -and $old.LastWriteTimeUtc -eq $Source.LastWriteTimeUtc) { return }
    }
    Copy-Item -LiteralPath $Source.FullName -Destination $Destination -Force
}
function Copy-LocalTree([string] $Source, [string] $Destination) {
    New-LocalDirectory $Destination
    foreach ($entry in (Get-ChildItem -LiteralPath $Source -Force)) {
        if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Cannot clone linked resource $($entry.FullName)" }
        if ($entry.Name -in 'last_error.txt','logs','CrashDumps' -or $entry.Extension -in '.log','.dmp') { continue }
        $to = Join-Path $Destination $entry.Name
        if ($entry.PSIsContainer) { Copy-LocalTree $entry.FullName $to }
        else { Copy-LocalFile $entry $to }
    }
}
# Only the immutable base game archive may be linked. All other files, including
# the mod's own res.pak, stay private. Never overwrite a previous hard link in place.
function Initialize-GuestArchive([IO.FileInfo] $Source, [string] $Destination) {
    if (Test-Path -LiteralPath $Destination) {
        $old = Get-Item -LiteralPath $Destination -Force
        if ($old.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Linked file $Destination" }
        if ($old.Length -eq $Source.Length -and $old.LastWriteTimeUtc -eq $Source.LastWriteTimeUtc) {
            Write-Host '[DCMM] Reusing cached game archive'
            return
        }
    }
    $temp = "$Destination.$([guid]::NewGuid().ToString('N')).tmp"
    try {
        if ($Source.PSDrive.Name -eq (Get-Item -LiteralPath (Split-Path $Destination -Parent)).PSDrive.Name) {
            try {
                [void](New-Item -ItemType HardLink -Path $temp -Target $Source.FullName -ErrorAction Stop)
                Write-Host '[DCMM] Linked base game archive'
            } catch {
                if (Test-Path -LiteralPath $temp) { throw }
            }
        }
        if (!(Test-Path -LiteralPath $temp)) {
            Write-Host '[DCMM] Copying base game archive'
            $reader = $Source.OpenRead()
            try {
                $writer = [IO.File]::Open($temp, 'CreateNew', 'Write', 'None')
                try {
                    $buffer = [byte[]]::new(4MB)
                    while (($n = $reader.Read($buffer, 0, $buffer.Length)) -gt 0) {
                        $writer.Write($buffer, 0, $n)
                        if ($view) {
                            if ($view.ReadInt32(12) -ne 0 -or $hostProcess.HasExited) { throw 'Local lobby closed during preparation.' }
                            $view.Write(28, [int](1 + [Math]::Floor(100.0 * $reader.Position / $reader.Length)))
                        }
                    }
                } finally { $writer.Dispose() }
            } finally { $reader.Dispose() }
            [IO.File]::SetLastWriteTimeUtc($temp, $Source.LastWriteTimeUtc)
        }
        if ($old) {
            [IO.File]::Replace($temp, $Destination, "$temp.bak")
            [IO.File]::Delete("$temp.bak")
        }
        else { [IO.File]::Move($temp, $Destination) }
    } finally {
        if (Test-Path -LiteralPath $temp) { [IO.File]::Delete($temp) }
    }
}
function Read-LocalOptions([string] $ProfileOptions) {
    # The game's active save directory can differ from GameRoot\save.
    # A previous guest profile takes priority. Host options are read-only.
    $candidates = @($ProfileOptions)
    if ($guestOnly) {
        $candidates += Join-Path (Split-Path -Parent $SharedStore) 'dc_options.json'
    }
    $candidates += "$GameRoot\save\dc_options.json"
    foreach ($path in ($candidates | Select-Object -Unique)) {
        if (![IO.File]::Exists($path)) { continue }
        try {
            $settings = [IO.File]::ReadAllText($path) | ConvertFrom-Json
            if ($settings -is [PSCustomObject]) { return $settings }
        } catch {
            Write-Host '[DCMM] Could not read an options template. Trying the next source.'
        }
    }
    # Dead Cells loads missing fields from its own defaults. Only override
    # the local seat settings and bindings, even on the very first launch.
    Write-Host '[DCMM] No usable dc_options.json. Using game defaults for the local profile.'
    return [PSCustomObject]@{}
}
function Initialize-LocalProfile([int] $Seat) {
    $root = if ($guestOnly) { Join-Path $ProfileRoot 'LobbyGuest' } else { Join-Path $ProfileRoot "Player$($Seat+1)" }
    $marker = "$root\.dcmm-local"
    if (Test-Path -LiteralPath $root) {
        if (!(Test-Path -LiteralPath $marker -PathType Leaf) -or
            [IO.File]::ReadAllText($marker) -ne "dcmm-seat-$Seat") { throw "Unrecognized profile $root" }
    }
    New-LocalDirectory $root
    if (!(Test-Path -LiteralPath $marker)) { [IO.File]::WriteAllText($marker, "dcmm-seat-$Seat") }
    foreach ($sub in 'save','temp','coremod','coremod\config','coremod\mods','coremod\plugins','coremod\mods\DeadCellsMultiplayerMod') {
        New-LocalDirectory "$root\$sub"
    }
    foreach ($file in (Get-ChildItem -LiteralPath $GameRoot -File)) {
        if ($file.Extension -in '.dll','.hdll','.exe','.pak' -or $file.Name -eq 'steam_appid.txt') {
            if ($guestOnly -and $file.Name -eq 'res.pak') {
                Initialize-GuestArchive $file "$root\res.pak"
            } else { Copy-LocalFile $file "$root\$($file.Name)" }
        }
    }
    if ($view) { $view.Write(28, [int]102) }
    # Some distributions (including GOG) have no loose language directory.
    if (Test-Path -LiteralPath "$GameRoot\lang" -PathType Container) {
        Copy-LocalTree "$GameRoot\lang" "$root\lang"
    }
    foreach ($tree in 'coremod\core','coremod\plugins\ModCore.ModLoader.Default') {
        Copy-LocalTree "$GameRoot\$tree" "$root\$tree"
    }
    Copy-LocalFile (Get-Item -LiteralPath "$GameRoot\coremod\ModCoreVersion.txt") "$root\coremod\ModCoreVersion.txt"
    if (Test-Path -LiteralPath "$GameRoot\coremod\config\modcore.json") {
        Copy-LocalFile (Get-Item -LiteralPath "$GameRoot\coremod\config\modcore.json") "$root\coremod\config\modcore.json"
    }
    foreach ($name in 'DeadCellsMultiplayerMod.dll','res.pak','modinfo.json','steam_api64.dll','Start-LocalCoop.ps1') {
        Copy-LocalFile (Get-Item -LiteralPath "$ModRoot\$name") "$root\coremod\mods\DeadCellsMultiplayerMod\$name"
    }
    # Never import a save. Only the local copies get the virtual keyboard layout.
    $optionsPath = "$root\save\dc_options.json"
    if ((Test-Path -LiteralPath $optionsPath) -and
        ((Get-Item -LiteralPath $optionsPath -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Linked options file $optionsPath"
    }
    $o = Read-LocalOptions $optionsPath
    $slot = if ($guestOnly) { $GuestSlot } else { $Seat }
    $overrides = @{ displayMode=0; curSlot=$slot; captureMouse=$false; isEditingCustomBindings=$false }
    if ($Seat -eq 1) { $overrides.musicVolume = 0 }
    $o | Add-Member -NotePropertyMembers $overrides -Force
    $layoutKeys = @{
        left=65;right=68;up=87;down=83;jump=32;dodge=16;main_weapon=49;side_weapon=50
        left_skill=81;right_skill=69;activate=82;heal=70;homunculus=86;map=9;menu=27
        validate=32;cancel=27;menu_secondary=9;ui_prev=81;ui_next=69;ui_swap=88;ui_swap_alt=89
        ui_swap_bp=82;map_zoom_in=69;map_zoom_out=81;map_switch=49;map_focus=70
        map_left=74;map_right=76;map_up=73;map_down=75;cam_left=74;cam_right=76;cam_up=73;cam_down=75
    }
    $bindings = @{}
    foreach ($k in $layoutKeys.Keys) { $bindings[$k] = @($layoutKeys[$k],$null,$null,$null) }
    $bindings.validate = @(32,13,$null,$null)
    $bindings.cancel = @(27,16,$null,$null)
    foreach ($name in 'keyboard_normal','keyboard_custom') {
        if ($o.$name -isnot [PSCustomObject]) {
            $o | Add-Member -NotePropertyName $name -NotePropertyValue ([PSCustomObject]@{}) -Force
        }
        $o.$name | Add-Member -NotePropertyMembers $bindings -Force
    }
    [IO.File]::WriteAllText($optionsPath, ($o | ConvertTo-Json -Depth 40 -Compress), $utf8)
    return $root
}
New-LocalDirectory $ProfileRoot
$guestOnly = $GuestPair -ne [guid]::Empty -and $null -ne $GuestPair
if ($guestOnly -and ($HostPort -lt 1024 -or $HostPort -gt 65535 -or $HostProcessId -le 0)) { throw 'Invalid local host' }
if ($guestOnly) {
    if ($GuestSlot -eq $HostSlot) { throw 'Each player needs a different multiplayer slot.' }
    $SharedStore = (Resolve-Path -LiteralPath $SharedStore).Path
    $storeName = Split-Path -Leaf $SharedStore
    if ($storeName -notin 'MSave', 'MSave-beta') { throw 'Invalid multiplayer store.' }
    $Player2Name = $env:DCMM_GUEST_NAME
}
if ($MenuHostOnly -and (!$TestHarness -or $guestOnly)) { throw 'Requires isolated menu test' }
$lockName = if ($MenuHostOnly) { 'menu-host.lock' } else { 'session.lock' }
$view = $page = $hostProcess = $checkedLink = $null
$lock = [IO.File]::Open("$ProfileRoot\$lockName",'OpenOrCreate','ReadWrite','None')
try {
    foreach ($proc in (Get-Process -Name DeadCellsModding -ErrorAction SilentlyContinue)) {
        if ($guestOnly -and $proc.Id -eq $HostProcessId) { continue }
        if ($proc.Path -and $proc.Path.StartsWith("$ProfileRoot\", [StringComparison]::OrdinalIgnoreCase)) {
            throw 'Local co-op is already running. Close both game windows first.'
        }
    }
    $seats = @(if ($guestOnly) { 1 } elseif ($MenuHostOnly) { 0 } else { 0,1 })
    if ($guestOnly -and !$PrepareOnly) {
        $hostProcess = Get-Process -Id $HostProcessId -ErrorAction Stop
        $page = [IO.MemoryMappedFiles.MemoryMappedFile]::OpenExisting("Local\DCMM-" + $GuestPair.ToString('N'))
        $view = $page.CreateViewAccessor()
        if ($view.ReadInt32(0) -ne $HostProcessId -or $view.ReadInt32(12) -ne 0) { return }
    }
    Write-Host 'Preparing isolated local game files.'
    $roots = @{}
    foreach ($seat in $seats) { $roots[$seat] = Initialize-LocalProfile $seat }
    if ($PrepareOnly) { return }
    $pair = [guid]::NewGuid().ToString()
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback,0)
    $listener.Start()
    try { $port = $listener.LocalEndpoint.Port } finally { $listener.Stop() }
    if ($guestOnly) {
        $pair = $GuestPair.ToString()
        $port = $HostPort
        if (!(Get-Process -Id $HostProcessId -ErrorAction SilentlyContinue)) { return }
    }
    $children = foreach ($i in $seats) {
        $root = $roots[$i]
        $info = [Diagnostics.ProcessStartInfo]::new()
        $info.FileName = "$root\coremod\core\host\startup\DeadCellsModding.exe"
        $info.WorkingDirectory = $root
        $info.UseShellExecute = $false
        if ($TestHarness -or $guestOnly) { $info.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden }
        $e = $info.EnvironmentVariables
        $e['DCCM_MDK_ROOT'] = "$root\coremod\core\mdk"
        $e['DCCM_MDK_BIN_ROOT'] = "$root\coremod\core\mdk\tools\"
        $e['_DCCM_Core_Host_Root'] = "$root\coremod\core\host\"
        $e['DEAD_CELLS_GAME_PATH'] = $root
        $e['DCCM_ROOT'] = "$root\coremod"
        $e['TEMP'] = $e['TMP'] = "$root\temp"
        $e['DCCM_SAVE_SLOT'] = if ($guestOnly) { [string]$GuestSlot } else { [string]$i }
        $e['DCMM_LOCAL_PAIR'] = $pair
        $e['DCMM_LOCAL_PORT'] = [string]$port
        $e['DCMM_LOCAL_DEVICE'] = $devices[$i]
        $e['DCMM_LOCAL_SEAT'] = [string]$i
        $e['DCMM_LOCAL_NAME'] = @($Player1Name, $Player2Name)[$i]
        $e['DCMM_LOCAL_LAYOUT'] = $Layout
        $e['DCMM_LOCAL_RUN'] = $Run
        if ($MenuHostOnly) {
            $e.Remove('DCMM_LOCAL_PAIR')
            $e['DCMM_TEST_PROFILE_ROOT'] = $ProfileRoot
        }
        if ($guestOnly) {
            $e['DCMM_PARENT_PID'] = [string]$HostProcessId
            $e['DCMM_HOST_SLOT'] = [string]$HostSlot
            # The guest shares only the multiplayer store, never save\ or settings.
            # A stale junction is acceptable only for the very same target.
            $link = Join-Path "$root\save" $storeName
            if (!(Test-Path -LiteralPath $link)) {
                [void](New-Item -ItemType Junction -Path $link -Target $SharedStore -ErrorAction Stop)
            }
            $entry = Get-Item -LiteralPath $link -Force
            if ($entry.LinkType -ne 'Junction' -or $entry.Target[0] -ne $SharedStore) {
                throw "Unexpected multiplayer directory: $link"
            }
            $checkedLink = $link
            if ($hostProcess.HasExited -or $view.ReadInt32(0) -ne $HostProcessId -or $view.ReadInt32(12) -ne 0) { return }
            $view.Write(28, [int]103)
        }
        $e['DCCM_TEST_HARNESS'] = $e['DCCM_CONTROL_API'] = if ($TestHarness) { '1' } else { '0' }
        $e['DCCM_CONTROL_API_BIND_ANY'] = '0'
        $e['DCCM_CONTROL_API_PORT'] = [string](8790 + $i)
        $e['DCCM_TEST_STEAM'] = '0'
        $e['DCCM_NET_SIM'] = ''
        $process = [Diagnostics.Process]::Start($info)
        Write-Host "Player $($i+1) $($devices[$i]) PID $($process.Id)"
        $process
    }
    foreach ($child in $children) {
        $child.WaitForExit()
        if ($child.ExitCode -ne 0) { Write-Warning "PID $($child.Id) exited with code $($child.ExitCode). Check the profile logs." }
    }
} finally {
    if ($view) { $view.Dispose() }
    if ($page) { $page.Dispose() }
    if ($hostProcess) { $hostProcess.Dispose() }
    if ($checkedLink -and (Test-Path -LiteralPath $checkedLink)) {
        $entry = Get-Item -LiteralPath $checkedLink -Force
        if ($entry.LinkType -eq 'Junction' -and $entry.Target[0] -eq $SharedStore) {
            [IO.Directory]::Delete($checkedLink, $false)
        }
    }
    $lock.Dispose()
}
