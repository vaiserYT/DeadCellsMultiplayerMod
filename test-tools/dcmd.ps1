param(
    [Parameter(Mandatory = $true)][string]$Who,
    [Parameter(Mandatory = $true)][string]$Cmd,
    [int]$TimeoutMs = 6000,
    [int]$MaxLines = 400
)

# Sends one or more commands (separated by ';') to the mod's test control channel and prints the answer.
$dir = Join-Path $env:TEMP "dcmm_test"
New-Item -ItemType Directory -Force $dir | Out-Null

function Send-One([string]$tag) {
    $cmdPath = Join-Path $dir "$tag.cmd"
    $outPath = Join-Path $dir "$tag.out"
    if (Test-Path $outPath) { Remove-Item $outPath -Force }
    $tmp = "$cmdPath.tmp"
    [System.IO.File]::WriteAllLines($tmp, ($Cmd -split ';' | ForEach-Object { $_.Trim() } | Where-Object { $_ }))
    Move-Item $tmp $cmdPath -Force

    $deadline = [Environment]::TickCount64 + $TimeoutMs
    while ([Environment]::TickCount64 -lt $deadline) {
        if (Test-Path $outPath) {
            Start-Sleep -Milliseconds 40
            $text = Get-Content $outPath
            Remove-Item $outPath -Force
            "=== $tag"
            $text | Select-Object -First $MaxLines
            if ($text.Count -gt $MaxLines) { "... ($($text.Count - $MaxLines) more lines)" }
            return
        }
        Start-Sleep -Milliseconds 60
    }
    "=== $tag : NO ANSWER within $TimeoutMs ms"
    if (Test-Path $cmdPath) { Remove-Item $cmdPath -Force }
}

if ($Who -eq "both") { Send-One "host"; Send-One "client" } else { Send-One $Who }
