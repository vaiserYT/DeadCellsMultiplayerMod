<div align="center">

English • [Русский](README_ru.md)
  
</div>
<h1>Dead Cells Multiplayer Mod</h1>

**DeadCellsMultiplayerMod** is a **multiplayer / co-op mod for Dead Cells**, built using the **Dead Cells Core Modding API (DCCM)**.

The mod adds **co-op / multiplayer gameplay** via a **local or virtual network**:  
one player hosts a server, another connects — and both players can **play through levels together in real time**.

**Two players on one Windows PC** — open **Play multiplayer → Create local lobby**. Choose names, two different multiplayer slots and controls, then create the lobby. Player 2 joins automatically. The game uses separate displays on an extended desktop and splits the screen on a single monitor. On two monitors, choose **Windowed** before creating the lobby for a resizable window on each screen. Both fullscreen modes fill each display. Press **F8** to cycle layouts. Open **Settings → Player 2 controls** before or during a run to rebind keyboard keys or gamepad buttons. Changes apply immediately and are saved separately from Player 1. Choose the PS2 USB adapter layout in the lobby controls. **F9** swaps the two views without changing controls. [Local co-op controls (RU)](local-play/LOCAL-COOP.md)

All players need protocol 33. Opening a key or gold door opens the passage for the whole team. Each player's two weapon slots are restored when their character reappears. KingSkin follows the owner's animation frames during attacks and cutscenes.

You can see your teammates' grenade explosions, pets and deployed turrets. Each player controls their own pet, even with identical skills. Only the player who placed a turret can power it.

Shrine guardians share health and death, and each player picks up their own rune. A teammate who enters the room later can still collect their drop.

When you die, you control a free-moving homunculus. Return to your body so a teammate can hold Interact and spend one flask charge to revive you. Or crawl to the same exit as your team. In the passage, follow your teammate through the Collector's gate to the pile of corpses next to Guillain. Interact with the pile to choose an unlocked outfit. You keep your equipment and scrolls and lose your gold when you confirm. If everyone loses their body, the run ends.

### Continue and teamwork

Choose the same multiplayer slot when you rejoin. The host supplies the world. Your inventory, skills, mutations, health, flask charges, currency, blueprints and Legendary Forge progress are saved on your computer under `save/MSave/characters`. Keep this directory with your saves. If the main character file is missing or damaged, the mod tries its backup. With no usable copy you start with a basic sword. A downed player still needs a body after reconnecting.

- Press **F2** to mark a nearby item, exit, switch or your position.
- Press **F3** near a plate or switch. Your teammate has five seconds to do the same at a mechanism.
- Dropping a backpack weapon or swapping equipment leaves the item on the ground for your teammates. Taking or recycling it removes it for everyone.

On a shared keyboard, Player 2 uses **F6** for pings and **F7** for mechanisms.

### Fusion altar (preview)

Both players need the preview build. Look for a separate altar with two flames along the walkway in a passage. Stand together at the altar and each press **F3** (**F7** for local Player 2) or **Up + Interact**.

The first player uses the movement keys to choose two weapons, two skills and who moves. The choices come from both players’ equipped single-slot items. Linked weapons and backpack items stay personal. Both players press **Interact** to approve the same loadout. Changing it clears approval.

Fusion starts in the next biome. Both heads appear side by side. The player who moves, jumps, rolls and heals supplies the lower half of the outfit. The player who fires both weapons and uses both skills supplies the upper half. You share your combined HP and direct hits deal **75% extra damage**. Split before swapping equipment.

Either player can use the altar shortcut again to separate. Exiting, saving or losing the connection also ends fusion. You recover your own gear and keep the same percentage of HP. If the shared body dies, both players go down. The usual team wipe rules apply.

---

## 🎮 Features

- ✅ Real-time synchronization between two players  
- ✅ Local TCP or Steam P2P multiplayer  
- ✅ Host / Client architecture  
- ✅ Automatic game start for connected clients  
- ✅ Camera spectate — cycle between players with `,` / `.` keys or gamepad  
- ✅ Boss HP scaling and boss rune sync  
- ✅ Client mob attack synchronization and interruption  
- ✅ Ghost weapon, head, and cosmetic sync  
- ✅ Death/revive handling and restart sync  
- ✅ Level graph reload sync (boss cell doors, level transitions)  
- ✅ Multiplayer save slots  

---

## ⭐ Support the Project

If you find this project interesting:
- ⭐ Star the repository  
- 🍴 Fork the project and experiment  

Every bit of feedback helps improve multiplayer support for **Dead Cells**.

---

## 🧰 Requirements

- **Dead Cells (PC)** (Update 35 / "The End is Near")
- **Dead Cells Core Modding API (DCCM)**
- **[.NET 10 Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/10.0)**
- **[Microsoft Visual C++ Redistributable 2015–2022 (x64)](https://aka.ms/vs/17/release/vc_redist.x64.exe)**
- Local network, Steam, or virtual LAN software (for online play)

---

## 📦 Installation

### Method A: Steam Workshop Users
1. Subscribe to **[DCCM Core Modding API](https://steamcommunity.com/sharedfiles/filedetails/?id=3633185550)**.
2. Subscribe to **[DeadCellsMultiplayerMod](https://steamcommunity.com/sharedfiles/filedetails/?id=3657857836)**.
3. Steam downloads workshop files to your workshop cache folder (`steamapps/workshop/content/588650/`). To activate DCCM:
   - Navigate to your game folder (`steamapps/common/Dead Cells/`).
   - Copy `core`, `plugins`, and `ModCoreVersion.txt` from `<Steam>/steamapps/workshop/content/588650/3633185550/win-x64/content/` into a folder named **`coremod`** in your game root.
   - Copy all files from `<Steam>/steamapps/workshop/content/588650/3657857836/` into `<DeadCellsGameRoot>/coremod/mods/DeadCellsMultiplayerMod/`.
4. Launch the game using `<DeadCellsGameRoot>/coremod/core/host/startup/DeadCellsModding.exe`.

### Method B: Manual / Non-Steam Setup
1. Extract DCCM into your Dead Cells root folder so that `<DeadCellsGameRoot>/coremod/` exists.
2. Create the folder `<DeadCellsGameRoot>/coremod/mods/DeadCellsMultiplayerMod/` if it does not exist.
3. Extract the mod release contents into that folder (ensuring `modinfo.json` is directly inside).
4. Launch via `<DeadCellsGameRoot>/coremod/core/host/startup/DeadCellsModding.exe`.

> ⚠️ **Important Folder Rule:** The directory must be strictly named **`coremod`** (singular, lowercase). Naming it `coremods` will cause the launcher to exit immediately without an error.

*Having issues? See our comprehensive [Troubleshooting Guide](docs/TROUBLESHOOTING.md).*

---

## 🕹️ How to Play (Multiplayer)

### Steam P2P (Easiest)
1. Both players launch Dead Cells via `DeadCellsModding.exe`.
2. The Host clicks **Play Multiplayer** → **Host (Steam P2P)**.
3. Once the lobby screen appears with your lobby code:
   - Open the **Steam Overlay** (`Shift + Tab`).
   - Right-click your friend in the Steam friend list and select **Invite to Game** (or copy and share the lobby code).
4. The joining player accepts the invite via Steam chat or Steam profile.
5. When both players appear in the lobby:
   - The host selects a multiplayer save slot.
   - Click **Start Game** — both players will spawn together in the Prisoner's Quarters!

### Local Network / Direct TCP
1. Connect to the same local network or virtual LAN (e.g., **Radmin VPN**, **ZeroTier**, **Hamachi**).
2. Host clicks **Play Multiplayer** → **Host (TCP)** (default port: `1234`).
3. Client clicks **Play Multiplayer** → **Join (TCP)**:
   - Enter the Host's **Virtual LAN IP** (do not use `127.0.0.1` unless testing two clients on the same PC).
   - Enter port `1234` and click Connect.
4. Select a save slot and start the game.

> 💡 **Tip:** Ensure Windows Defender Firewall allows incoming connections on port `1234` for `DeadCellsModding.exe` and `deadcells_gl.exe`.

---

## 🧪 Development Status / TODO

- [x] Second player ghost  
- [x] World data synchronization  
- [x] Ghost animations  
- [x] Level generation sync  
- [x] Enemy synchronization  
- [x] Boss synchronization, HP scaling, boss rune sync  
- [x] Death handling and restart sync  
- [x] Player ghost weapon, head, and cosmetic sync  
- [x] Level graph reload (boss cells, transitions)  
- [x] Multiplayer save slots and continue  
- [x] Camera spectate mode  
- [x] Custom mode  
- [x] Steam P2P connectivity  

**Note:** Enemy sync uses host-owned NetIds (not native game entity ids). `AdvancedCoop` is lobby heartbeat + permanent unlock progression only — it does not sync enemies.

---

## 📜 Credits

- **Dead Cells Core Modding API (DCCM)**  
  https://github.com/dead-cells-core-modding/core

---

<!--
Keywords: Dead Cells multiplayer mod, Dead Cells co-op mod, Dead Cells online, DCCM mod, Dead Cells TCP multiplayer
-->
