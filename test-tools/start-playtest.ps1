# Launch one interactive game from an already installed test build. Never installs or copies files.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet("host","client")][string]$Role,
    [Parameter(Mandatory)][ValidateRange(0,5)][int]$Slot,
    [string]$GameRoot,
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
if ($manifest.version -ne "0.9.0-beta.1") { throw "Expected installed test build 0.9.0-beta.1" }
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
$start.EnvironmentVariables["DCCM_CONTROL_API_PORT"] = if ($Role -eq "host") { "8790" } else { "8791" }
$start.EnvironmentVariables["DCCM_SAVE_SLOT"] = [string]$Slot
$start.EnvironmentVariables["DCCM_GAME_TRACE"] = "1"
$start.EnvironmentVariables["DCCM_NET_SIM"] = $NetSim
$process = [System.Diagnostics.Process]::Start($start)
Write-Output "Started $Role launcher PID $($process.Id), beta slot index $Slot. Use playtest.py inspect to identify the game processes."
