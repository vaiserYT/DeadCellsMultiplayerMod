[CmdletBinding()]
param(
    [string]$GameProxyPath = (Join-Path $env:DCCM_MDK_ROOT '../../cache/GameProxy.dll'),
    [string]$CecilPath = (Join-Path $env:DCCM_MDK_BIN_ROOT 'Mono.Cecil.dll'),
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '../docs/sync-audit')
)
$ErrorActionPreference = 'Stop'
Add-Type -LiteralPath $CecilPath
$proxyPath = (Resolve-Path -LiteralPath $GameProxyPath).Path
$sourceRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$outputPath = [IO.Path]::GetFullPath($OutputDirectory)
New-Item -ItemType Directory -Path $outputPath -Force | Out-Null
$assembly = [Mono.Cecil.AssemblyDefinition]::ReadAssembly($proxyPath)
try {
    # Metadata only. Never instantiate a Haxe object, invoke a game method or edit game assets.
    $types = @($assembly.MainModule.Types)
    $lookup = @{}
    foreach ($type in $types) { $lookup[$type.FullName] = $type }
    function Test-Descendant($type, [string]$baseName) {
        $current = $type
        for ($depth = 0; $null -ne $current -and $depth -lt 128; $depth++) {
            if ($current.FullName -eq $baseName) { return $true }
            if ($null -eq $current.BaseType) { return $false }
            $current = $lookup[$current.BaseType.FullName]
        }
        return $false
    }
    function Get-HierarchyProperties($type) {
        $current = $type
        for ($depth = 0; $null -ne $current -and $depth -lt 128; $depth++) {
            foreach ($property in $current.Properties) { $property }
            if ($null -eq $current.BaseType) { break }
            $current = $lookup[$current.BaseType.FullName]
        }
    }
    function Format-Constructors($type) {
        @($type.Methods | Where-Object { $_.IsConstructor -and -not $_.IsStatic } | ForEach-Object {
            '(' + (@($_.Parameters | ForEach-Object { $_.ParameterType.Name + ' ' + $_.Name }) -join ', ') + ')'
        }) -join '; '
    }
    $inventory = @($types | ForEach-Object {
        [PSCustomObject]@{Type=$_.FullName; Base=$_.BaseType.FullName; Properties=$_.Properties.Count;
            Methods=$_.Methods.Count; IsEntity=(Test-Descendant $_ 'dc.Entity');
            IsMob=(Test-Descendant $_ 'dc.en.Mob'); IsBoss=(Test-Descendant $_ 'dc.en.mob.Boss')}
    })
    $inventory | Export-Csv -LiteralPath (Join-Path $outputPath 'game-types.csv') -NoTypeInformation -Encoding UTF8
    $actors = @($inventory | Where-Object { $_.IsEntity } | ForEach-Object {
        $type = $lookup[$_.Type]
        $path = if ($_.IsMob) { 'Mob registry (MOBREG/MOBSTATE); native behaviour still needs validation' }
                elseif (Test-Descendant $type 'dc.en.Interactive') { 'Interaction adapters; verify this concrete type is handled' }
                else { 'Outside Mob registry; requires a separate actor adapter or deterministic reconstruction' }
        [PSCustomObject]@{Type=$_.Type; Base=$_.Base; IsMob=$_.IsMob; IsBoss=$_.IsBoss; NetworkPath=$path;
            Constructors=(Format-Constructors $type)}
    })
    $actors | Export-Csv -LiteralPath (Join-Path $outputPath 'entity-coverage.csv') -NoTypeInformation -Encoding UTF8
    $bosses = @($inventory | Where-Object { $_.IsBoss } | ForEach-Object {
        $type = $lookup[$_.Type]
        $properties = @(Get-HierarchyProperties $type)
        $phase = @($properties | Where-Object { $_.Name -in @('phase','combatPhase','bossLevel') })
        $action = @($properties | Where-Object { $_.Name -in @('action','curAction','currentAction') })
        [PSCustomObject]@{Type=$_.Type; Base=$_.Base;
            PhaseMembers=(@($phase | ForEach-Object {$_.Name + ':' + $_.PropertyType.Name}) -join '; ');
            ActionMembers=(@($action | ForEach-Object {$_.Name + ':' + $_.PropertyType.Name}) -join '; ');
            AdditionalState=(@($type.Properties | Where-Object { $_.Name -match 'phase|action|target|arena|platform|sword|emerg|vulner|attack|shield|door' } |
                ForEach-Object {$_.Name + ':' + $_.PropertyType.Name}) -join '; ');
            Constructors=(Format-Constructors $type)}
    })
    $bosses | Export-Csv -LiteralPath (Join-Path $outputPath 'boss-contracts.csv') -NoTypeInformation -Encoding UTF8
    $outside = @($actors | Where-Object { -not $_.IsMob -and $_.NetworkPath.StartsWith('Outside') })
    $outside | Export-Csv -LiteralPath (Join-Path $outputPath 'non-mob-actors.csv') -NoTypeInformation -Encoding UTF8
    $summary = [ordered]@{
        GeneratedUtc=[DateTime]::UtcNow.ToString('o'); ProxyFile=$proxyPath;
        ProxySha256=(Get-FileHash -LiteralPath $proxyPath -Algorithm SHA256).Hash;
        ProxyTypes=$types.Count; EntityTypes=$actors.Count; MobTypes=@($actors | Where-Object IsMob).Count;
        BossTypes=$bosses.Count; NonMobActorsOutsideRegistry=$outside.Count;
        Scope='Static generated game API metadata. Not a scan of native execution, all game assets, or proof of multiplayer correctness.'
    }
    $summary | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $outputPath 'summary.json') -Encoding UTF8
    $summary | ConvertTo-Json -Compress
} finally { $assembly.Dispose() }
