# CoopFixes 0.3.1

CoopFixes is an optional DCCM add-on for [DeadCellsMultiplayerMod 0.9.4](https://github.com/vaiserYT/DeadCellsMultiplayerMod/releases/tag/v0.9.4) on Windows x64, Dead Cells Update 35 and DCCM 35.17.3. Both players install the same add-on alongside the multiplayer mod.

The [source at the release tag](https://github.com/vaiserYT/DeadCellsMultiplayerMod/blob/b16e5bf3212ab01af478838331ee5dc575de4bc0/BuildInfo.cs) declares 0.9.3 and protocol 34. The published 0.9.4 DLL uses protocol 35. This project builds against that DLL and uses its existing network messages. The base mod build excludes the add-on.

## Gameplay changes

- **Elevators.** Each player runs the native lift movement toward the requested floor. This keeps collision updates and both riders in step with the platform.
- **Boss targeting.** A guest who deals damage gets priority for 2.5 seconds. Otherwise the boss favors the closer player if the distance differs by more than two tiles. When both players are equally close, the boss can switch after six seconds between attacks. Downed players are excluded. Each Servant chooses independently. The Giant and Conjunctivius share their choice with their respective hands and tentacles.
- **Hand of the King.** A predicted lethal hit on the client waits for the host to confirm the ending. If one teammate is still alive, the downed player can take part in the victory scene without spending a flask charge. The Homunculus Rune follows the completed king interaction. The release's restrictions on interacting with the throne during a fight or cinematic remain in effect.
- **Castle's Outskirts.** The guest restores paired door links from the host's `PurpleGarden` graph, including the bridge shortcut. An incomplete set of pairs leaves the original layout intact.
- **Guest progress.** Completing a Collector purchase triggers a profile save. The guest restores research, purchases, outfit, head and locally recorded achievements from the selected slot. This also covers a restart inside an active session when the game creates a fresh user because there is no local world save.

## Save files

The host owns the world. The guest keeps two additional files alongside the existing profile in `save/MSave/characters`.

| File | Contents |
| --- | --- |
| `slot-N.guest.json` | Selected outfit, head and achievements already recorded locally by the game |
| `slot-N.purchases.json` | Completed Collector purchases |

The slot number is zero-based. Deleting or replacing a profile through the game's slot menu clears its additional files. The add-on does not request Steam or GOG achievements.

## Build and installation

Use the .NET 11 SDK and a development copy of DCCM with the MDK installed. Place the 0.9.4 release DLL in `coremod/mods/DeadCellsMultiplayerMod`. From the repository root, adjust the MDK path and run the following in PowerShell.

```powershell
$env:DCCM_MDK_ROOT = 'C:\Dev\coremod\core\mdk'
$env:DCCM_MDK_BIN_ROOT = Join-Path $env:DCCM_MDK_ROOT 'tools'
$feed = Join-Path $env:DCCM_MDK_ROOT 'packages'
dotnet restore CoopFixes --source $feed --source https://api.nuget.org/v3/index.json
dotnet build CoopFixes -c Release --no-restore -p:AutoInstallMod=false
```

With the game closed, copy `CoopFixes.dll` and `modinfo.json` from `CoopFixes/bin/Release/net11.0/win-x64/output/CoopFixes` to `coremod/mods/CoopFixes` on both PCs. The startup log contains `[CoopFixes] 0.3.1 ready` when initialization completes. To disable the add-on, move that folder outside the game on both PCs. Existing saves remain in place.

## Automated tests

The replay tests link the same `CoopRules.cs` file as the add-on. The test project uses the game-generated `coremod/cache/GameProxy.dll` and the SDL2 and SDL3 libraries in `coremod/core/native/win-x64`.

```powershell
dotnet restore ProtocolReplay.Tests --source $feed --source https://api.nuget.org/v3/index.json
dotnet test ProtocolReplay.Tests -c Release --no-restore -p:AutoInstallMod=false -p:DcmmChannel=stable
```
