# Launch one interactive game from an already installed test build. Never installs or copies files.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet("host","client","guest")][string]$Role,
    [Parameter(Mandatory)][ValidateRange(0,5)][int]$Slot,
    [string]$GameRoot,
    [switch]$LoopbackSteam,
    [string]$NetSim = ""
)
$ErrorActionPreference = "Stop"
if (!$GameRoot) {
    if (!$env:DCCM_MDK_ROOT) { throw "Supply -GameRoot pointing at the Dead Cells directory" }
    $GameRoot = Join-Path $env:DCCM_MDK_ROOT "..\..\.."
}
$GameRoot = (Resolve-Path -LiteralPath $GameRoot).Path
$exe = Join-Path $GameRoot "coremod\core\host\startup\DeadCellsModding.exe"
$mod = Join-Path $GameRoot "coremod\mods\DeadCellsMultiplayerMod"
$manifest = Get-Content -LiteralPath (Join-Path $mod "modinfo.json") -Raw | ConvertFrom-Json
$installed = Get-Item -LiteralPath (Join-Path $mod "DeadCellsMultiplayerMod.dll")
if ($manifest.version -ne "0.9.3" -or $installed.VersionInfo.ProductName -ne "DeadCellsMultiplayerMod (isolated playtest)") {
    throw "Expected isolated playtest build 0.9.3. Refusing to run on regular saves."
}
$package = Join-Path $PSScriptRoot "..\DeadCellsMultiplayerMod\DeadCellsMultiplayerMod.dll"
if ((Test-Path -LiteralPath $package) -and
    (Get-FileHash -LiteralPath $package).Hash -ne (Get-FileHash -LiteralPath (Join-Path $mod "DeadCellsMultiplayerMod.dll")).Hash) {
    throw "Installed DLL does not match the playtest package"
}
$start = [System.Diagnostics.ProcessStartInfo]::new()
$start.FileName = $exe
$start.WorkingDirectory = $GameRoot
$start.UseShellExecute = $false
$start.EnvironmentVariables["DCCM_TEST_HARNESS"] = "1"
$start.EnvironmentVariables["DCCM_CONTROL_API"] = "1"
$start.EnvironmentVariables["DCCM_CONTROL_API_BIND_ANY"] = "0"
$start.EnvironmentVariables["DCCM_CONTROL_API_PORT"] = @{ host="8790"; client="8791"; guest="8792" }[$Role]
$start.EnvironmentVariables["DCCM_TEST_STEAM"] = if ($LoopbackSteam) { "1" } else { "0" }
if ($LoopbackSteam) {
    $start.EnvironmentVariables["DCCM_TEST_STEAM_ID"] = if ($Role -eq "guest") { "76561190000000003" } else { "76561190000000002" }
}
$start.EnvironmentVariables["DCCM_SAVE_SLOT"] = [string]$Slot
$start.EnvironmentVariables["DCCM_GAME_TRACE"] = "1"
$start.EnvironmentVariables["DCCM_NET_SIM"] = $NetSim
$process = [System.Diagnostics.Process]::Start($start)
Write-Output "Started $Role launcher PID $($process.Id), beta slot index $Slot. Use playtest.py inspect to identify the game processes."
