param([string[]]$Files)

# Read-only: inflate a Dead Cells save and report any .NET type names the mod loader embedded in it.
function Expand-Save([byte[]]$bytes) {
    for ($offset = 4; $offset -lt [Math]::Min(96, $bytes.Length - 2); $offset++) {
        if ($bytes[$offset] -ne 0x78) { continue }
        try {
            $ms = New-Object System.IO.MemoryStream (, $bytes[($offset + 2)..($bytes.Length - 1)])
            $ds = New-Object System.IO.Compression.DeflateStream $ms, ([System.IO.Compression.CompressionMode]::Decompress)
            $out = New-Object System.IO.MemoryStream
            $ds.CopyTo($out)
            if ($out.Length -gt 1024) { return @{ Offset = $offset; Data = $out.ToArray() } }
        } catch { }
    }
    return $null
}

foreach ($f in $Files) {
    $name = Split-Path $f -Leaf
    $parent = Split-Path (Split-Path $f -Parent) -Leaf
    $bytes = [System.IO.File]::ReadAllBytes($f)
    $r = Expand-Save $bytes
    if ($null -eq $r) { "{0,-8} {1,-12} could not inflate ({2} bytes)" -f $parent, $name, $bytes.Length; continue }
    $text = [System.Text.Encoding]::GetEncoding(28591).GetString($r.Data)
    $hits = [regex]::Matches($text, 'DeadCellsMultiplayerMod[\w.+`]*, DeadCellsMultiplayerMod, Version=[0-9.]+')
    $summary = ($hits | Group-Object Value | ForEach-Object { "{0} x{1}" -f $_.Name, $_.Count }) -join ' | '
    $anyMod = ([regex]::Matches($text, 'DeadCellsMultiplayerMod')).Count
    $otherAsm = ([regex]::Matches($text, '[\w.]+, Version=[0-9.]+, Culture=neutral') | Group-Object Value | ForEach-Object { $_.Name }) -join ' | '
    "{0,-8} {1,-12} inflated {2,8} bytes  modRefs={3}  {4}" -f $parent, $name, $r.Data.Length, $anyMod, $summary
    if ($otherAsm) { "         assemblies named: $otherAsm" }
}
