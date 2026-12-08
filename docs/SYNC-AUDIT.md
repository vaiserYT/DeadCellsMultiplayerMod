# Dead Cells co-op sync audit — 0.8.96 / protocol 23

This build fixes confirmed code defects. It is an experimental build, not a claim that every
boss, DLC encounter or scripted room now works in multiplayer. No two-player gameplay test was
performed during this audit.

## Why enemies and bosses can disagree

The Dead Cells mod sends host enemy identities, transforms, health, selected boss fields and
native attack requests. Replaying a native attack on two games does not guarantee identical
results: a script can create separate child objects, use local randomness, select another target,
or schedule a callback after its target or level has changed.

The local Hollow Knight project has explicit FSM action patches and entity components. Those
adapters give it more control over the behaviour it supports. That does not establish flawless
coverage of every Hollow Knight encounter, and those Unity/PlayMaker adapters cannot be used
directly with Dead Cells' HashLink engine.

One particularly misleading assumption was in `BossStateSync`: its comments said all boss
projectiles and arena objects were ordinary Mobs handled by the enemy registry. The installed
game API disproves that. For example, TimeKeeperSword, DeathChain, SoulOrb and DookuHead are
Entity descendants outside the Mob registry; BeholderSpike is a Bullet descendant. Their
construction, ownership, lifetime and behaviour need explicit adapters or verified deterministic
reconstruction. A matching boss HP bar and action number cannot establish that those objects
exist and act identically on both machines.

## Changes in this build

| Defect confirmed in source/API | Change | Verification |
| --- | --- | --- |
| Generic boss sync tried to write the getter-only Haxe enum `Index`, silently leaving the old action in place. | Construct the named zero-argument variant and replace the boss's writable action value. Unknown or parameterized variants are rejected. | Managed immutable-action regression tests and metadata checks of all 46 installed variants for KingsHand, Dooku, DookuBeast and Death. |
| Both peers could run the native malaise enemy producer in a shared room, creating unrelated enemies. | Only the host runs `MoreMobs.spawnMobAtPos` in shared contexts. Existing MOBREG replication supplies its stand-ins. Clients retain native spawning when host absence is confirmed, offline, or mob sync is disabled. | Authority decision tests and installed API contract check; live high-BC validation remains necessary. |
| Dynamic replica initialization exceptions were swallowed and the partial enemy was reported as successfully created. | Require native `init`, level attachment and placement to succeed. Dispose a partially initialized stand-in inside the construction guard on failure. | Build/API contract checks. Native initialization failure and cleanup need a running game to exercise. |
| Runtime MOBREG registration only got a short send burst. A client that could not build the enemy then had no regular registry retry. | Publish the living registry every three game seconds after bootstrap; reject non-finite positions and completed death identities on the receiver. | Build/source checks and existing death ledger tests. Actual late-loading enemy recovery still needs gameplay validation. |
| Template enemy constructors received a null kind string. Later health snapshots cannot repair missing constructor assets/skills. | Use the host's kind from its existing `kind\|class` identity; reject a missing kind before entering the constructor. | Valid/missing-kind tests. This is not proof of the cause of the reported DLC crash. |
| The vine/teleporter heartbeat used a three-second guard with a two-second heartbeat, so effects could run again every four seconds. | Check the actual native `used`/`opened` latch on every delivery. Failed operations remain retryable and local activations already count. | Repeated heartbeat, restored state, failed retry and native-reset tests. |
| Heartbeats remembered only activation hooks, missing mechanisms already opened in a restored save. | Discover native opened/used state in the live interaction cache before each heartbeat. | Source/API validation; late-join and restored-save playtest still required. |
| Most interaction addresses omitted the branch token, unlike the existing secret-wall/ZDoor adapter. | All interaction channels now address `level#branch`; missing or different contexts cannot match. | Main-room/sub-room/unknown-context tests. |
| `onHeroDie`, missed-death recovery and fake-death maintenance accepted a stale disconnected NetNode. | Require a live session to enter or maintain the revive state; clear downed locks when the session has ended. | Build and source review. Disconnect-while-downed gameplay is still untested. |

Both players must use protocol 23. Protocol 22 and older peers are rejected by the existing
handshake, rather than interpreting the new room addresses incorrectly.

## Installed game API scan

`Tools/Audit-GameSync.ps1` inspects the locally installed generated GameProxy metadata without
running native methods or modifying the game. It inventoried:

- 10,134 top-level generated proxy types;
- 593 Entity types, including base classes;
- 141 Mob types and 14 Boss types, including their base classes;
- 253 non-Mob actor types outside the Interactive branch.

The last number is a list to investigate, **not 253 proven multiplayer failures**. Some objects
are cosmetic, locally reconstructed, or handled by another adapter. An inheritance inventory
cannot decide that.

See [summary and fingerprint](sync-audit/summary.json), [all types](sync-audit/game-types.csv),
[entity coverage](sync-audit/entity-coverage.csv), [boss contracts](sync-audit/boss-contracts.csv)
and [non-Mob actor candidates](sync-audit/non-mob-actors.csv).

This is not a decompilation of the native game's complete implementation, a complete asset scan,
or execution coverage. GameProxy exposes signatures and fields, not the full native script body.

## Remaining work before calling this seamless

1. Build and validate boss-specific child-actor replication: stable host object and owner IDs,
   spawn parameters, state, removal and damage ownership. Start with Time Keeper, Death and
   Dracula, then audit every other encounter against the exported inventory. Do not copy every
   arbitrary Entity: native ownership and cleanup contracts differ.
2. Exercise native script/cinematic callbacks, arena seals, moving platforms and phase changes
   for each boss, including Boss Rush and DLC encounters. A phase integer alone does not execute
   the same encounter transition on both games.
3. Validate dynamic constructor parameters that are not currently carried in MOBREG. Some
   classes require an owner object or additional flags; the generic factory still cannot recreate
   every Mob. Giant hands and FlyingCrow are examples requiring dedicated construction handling.
4. Test independent exploration and reunion. Local authority while the host is away preserves
   playability, but it is not full shared simulation of every loaded room or runtime spawn.
5. Reproduce the reported DLC crash with matching host/client logs and an exact area/encounter.
   The available `last_error.txt` describes DCCM loader/cache files already being used by another
   process; that report does not identify a DLC encounter crash.
6. Add complete late-join/revisit recovery for remaining one-shot world events and fence events
   across repeated visits. The branch fix prevents addressing another room; it does not add a
   visit generation or a durable history for every object.

## Validation

- Release build: succeeds, zero warnings/errors, with `AutoInstallMod=false`.
- Automated suite: 127 passed, zero failed/skipped. These are protocol/managed logic and API
  metadata tests; they do not run a native two-player Dead Cells session.
- Save assembly identity remains `DeadCellsMultiplayerMod, Version=1.0.0.0`. Existing type names
  and save formats are unchanged. Compatibility resolver tests cover earlier 0.8.x identities.
- 53 local/Steam save files were copied to a separate verified backup with SHA-256 manifest.
  Original saves were not edited. Saves and game assemblies are excluded from the release ZIP.
- The existing installed mod was disabled before this audit and remains disabled; packaging
  does not change that preference or launch the game.

### Two-player acceptance matrix

| Area | Required checks before accepting |
| --- | --- |
| High BC / malaise | Many runtime waves, teleports between platforms, distant client, reconvergence after host enters a sub-room; no extra/frozen enemies. |
| World interactions | Vine/teleporter used by either player, wait through multiple heartbeats, save/continue, join late, identical coordinates in different branches, doors/keys/plates. |
| Every boss and DLC boss | Both initiators, all phases and summons/projectiles, either survivor, both downed, revive, rewards, exit seal and transition. |
| Scripted rooms | Cinematic already active when partner arrives, interrupted pull, Boss Rush re-armed trigger, reunion after a sub-room. |
| Death / saves | Disconnect while downed, environmental/curse deaths, both downed, revive, reconnect, continue an existing backed-up co-op save. |
| Connection | TCP and Steam P2P; latency, dropped/reordered movement packets, level transition during traffic, late join. |

## Reproduce the static checks

With the installed DCCM MDK environment configured:

```powershell
./Tools/Audit-GameSync.ps1
dotnet build DeadCellsMultiplayerMod.csproj -c Release -p:AutoInstallMod=false
dotnet test ProtocolReplay.Tests/ProtocolReplay.Tests.csproj -c Release -p:AutoInstallMod=false
```
