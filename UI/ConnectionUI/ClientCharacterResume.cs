using dc.en;
using ModCore.Utilities;
using dc.tool;
using dc.tool.mainSkills.blackboards;
using Marshal = System.Runtime.InteropServices.Marshal;

namespace DeadCellsMultiplayerMod;

internal static partial class LobbySession
{
    // Game thread only. Pin the slot and world once, before later lobby updates can change them.
    private static CharacterKey? _characterKey;
    private static long _characterSession;
    private static int _characterSlot;
    private static byte[]? _lastCharacter;
    private static long _nextCharacterSave;
    private static string? _starterNotice;
    private static bool _characterBlocked = true;
    private static readonly HashSet<DoorReceipt> _openedWithPayment = new();

    internal static bool HasDoorReceipts => !_characterBlocked && _role == NetRole.Client &&
        _characterSession == CoopSession.Generation && _openedWithPayment.Count != 0;

    internal static bool PaidFor(DoorReceipt receipt) => HasDoorReceipts && _openedWithPayment.Contains(receipt);

    internal static void RecordDoorPayment(Hero hero, DoorReceipt receipt)
    {
        if (_characterBlocked || _role != NetRole.Client || _characterSession != CoopSession.Generation ||
            hero.HashlinkPointer != ModEntry.me?.HashlinkPointer || !_inActualRun || _openedWithPayment.Count >= 1024) return;
        if (_openedWithPayment.Add(receipt)) SaveCharacter(hero, force: true);
    }
    private static string CharacterFolder => GetAbsoluteSavePath(MultiplayerSaveFolderName + "/characters");

    private static nint _restoredHero;

    // Native reload initializes the counters from the host before we install
    // the client's equipment. Refresh only the restored hero, once the HUD exists.
    internal static void RefreshRestoredHud(Hero hero)
    {
        if (_restoredHero == 0 || hero.HashlinkPointer != _restoredHero ||
            hero._level?.game is not { hud: { cellsCount: not null, moneyCount: not null } hud } game ||
            hero.mainSkillsManager == null) return;
        _restoredHero = 0;
        try
        {
            bool instant = true;
            hud.cellsCount.setValue(hero.cells, ref instant);
            hud.moneyCount.setValue(game.data.money, ref instant);
            hud.setSurvivalTier(hero.survivalTier, ref instant);
            hud.setBrutalityTier(hero.brutalityTier, ref instant);
            hud.setTacticTier(hero.tacticTier, ref instant);
            if (hero.mainSkillsManager.getMainSkill(dc.tool.mainSkills.Heal.Class) is dc.tool.mainSkills.Heal heal)
            {
                hud.setHealings(heal.get_healings(), heal.get_maxHealings());
                heal.setFlaskGlow();
            }
            hero.updateLifeBar();
        }
        catch (Exception ex) { _log?.Warning(ex, "[NetMod][Continue] Cannot refresh restored HUD"); }
    }

    internal static void BeginCharacterRun(bool loading)
    {
        _restoredHero = 0;
        _starterNotice = null;
        _characterKey = null;
        _openedWithPayment.Clear();
        _characterSession = CoopSession.Generation;
        _characterSlot = ResolveSaveSlotNumber(null);
        _lastCharacter = null;
        _nextCharacterSave = 0;
        _characterBlocked = loading;
        if (!loading) _continueProfile = null;
        _lastProfile = null;
    }

    private static CharacterKey? ResolveCharacterKey(int seed)
    {
        if (_characterSession != CoopSession.Generation) return null;
        // Level generation can re-roll the seed mid-run. Preserve the old checkpoint
        // for a host still on that save, then write subsequent updates under the new seed.
        if (_characterKey is { } existing)
            return existing with { Seed = seed };
        Guid id;
        lock (Sync)
        {
            if (_role != NetRole.Client || !_remoteCoopStates.TryGetValue(1, out var host) ||
                !Guid.TryParseExact(host.CoopId, "N", out id) || id == Guid.Empty)
                return null;
        }
        return _characterKey = new CharacterKey(id, _characterSlot, seed);
    }

    internal static HealBlackBoard Flask(Hero hero) =>
        (HealBlackBoard)hero.mainSkillsManager.getBlackBoard(HealBlackBoard.Class);

    // Equipment changes can happen inside a multi-step native inventory operation.
    // Queue a snapshot for the next hero tick, after both slots have settled.
    internal static void EquipmentChanged(Hero hero)
    {
        if (!_characterBlocked && _role == NetRole.Client && _inActualRun &&
            hero.HashlinkPointer == ModEntry.me?.HashlinkPointer)
            _nextCharacterSave = 0;
    }

    internal static void SaveCharacter(Hero? hero, bool force = false, bool includeDowned = false)
    {
        if (_starterNotice is { } message && !force && hero != null && _role == NetRole.Client && _inActualRun)
        {
            _starterNotice = null;
            try { MultiplayerModUI.lifeUI.MultiplayerUI.PushSystemMessage(Localize(message), 8, 1); }
            catch (Exception ex) { _log?.Warning(ex, "[NetMod][Continue] Could not display character warning"); }
        }
        if (_characterBlocked || ModEntry.TeamRestartInProgress || hero == null || ModEntry.FusionBody(hero) || _role != NetRole.Client || !_inActualRun ||
            (!force && Environment.TickCount64 < _nextCharacterSave)) return;
        _nextCharacterSave = Environment.TickCount64 + 2000;
        try
        {
            if (_characterSession != CoopSession.Generation || hero.destroyed ||
                hero._level?.game is not { } game || game.hero?.HashlinkPointer != hero.HashlinkPointer ||
                game.HashlinkPointer != dc.pr.Game.Class.ME?.HashlinkPointer) return;

            // A missing host world ID must not prevent saving personal research.
            SaveProfile(game.user);
            if (hero.life <= 0 || (!includeDowned && ModEntry.IsLocalPlayerDowned()) ||
                hero.inventory?.items == null || game.data is not { } data ||
                ResolveCharacterKey(data.gameSeed) is not { } key) return;
            // Only the inventory graph, never User, Game, Hero or any map/entity state.
            var writer = new dc.hxbit.Serializer();
            writer.beginSave();
            hero.inventory.serialize(writer);
            var bytes = writer.end();
            var buffer = new byte[bytes.length];
            Marshal.Copy(bytes.b, buffer, 0, buffer.Length);
            var state = new ClientCharacter(key, hero.life, hero.maxLife, Flask(hero).healings,
                hero.cells, hero.brutalityTier, hero.tacticTier, hero.survivalTier, hero.curseCounter,
                data.money, data.debt, data.perkResetCount, data.itemPermaId, buffer,
                _openedWithPayment.Count == 0 ? null : _openedWithPayment.ToArray());
            var encoded = ClientCharacterStore.Encode(state);
            if (encoded.AsSpan().SequenceEqual(_lastCharacter)) return;
            ClientCharacterStore.Save(CharacterFolder, key, encoded);
            if (_lastCharacter == null)
                _log?.Information("[NetMod][Continue] Checkpointed client character {Key}", key);
            _lastCharacter = encoded;
        }
        catch (Exception ex)
        {
            _nextCharacterSave = Environment.TickCount64 + 30000;
            _log?.Warning(ex, "[NetMod][Continue] Cannot checkpoint client character");
        }
    }

    private static Inventory ReadInventory(byte[] buffer)
    {
        var bytes = dc.haxe.io.Bytes.Class.alloc.Invoke(buffer.Length);
        Marshal.Copy(buffer, 0, bytes.b, buffer.Length);
        var reader = new dc.hxbit.Serializer();
        reader.setInput(bytes, 0);
        var inventory = new Inventory();
        inventory.unserialize(reader);
        if (reader.inPos != buffer.Length || inventory.items == null)
            throw new InvalidDataException("Inventory length mismatch");

        // The world came from another process. Never reuse its serializer identities.
        var seen = new HashSet<nint>();
        void Reidentify(InventItem? item)
        {
            if (item == null || !seen.Add(item.HashlinkPointer)) return;
            var serializer = dc.hxbit.Serializer.Class;
            item.__uid = (serializer.SEQ << 24) | ++serializer.UID;
            Reidentify(item.pairedItem);
            Reidentify(item.altItem);
        }
        for (int i = 0; i < inventory.items.length; i++)
            Reidentify((InventItem)inventory.items.getDyn(i));
        return inventory;
    }

    internal static void ActivateCharacter(dc.Hook_User.orig_activateMainGame orig, dc.User user)
    {
        // A data-only load also sets user.mainGame during orig. Capture this distinction
        // before activation so we never touch a newly constructed, still loading HUD.
        var fullGame = user.mainGame;
        var data = fullGame?.data ?? user.mainGameData;
        if (data == null)
        {
            orig(user);
            return;
        }
        _characterBlocked = true;
        RestoreContinueProfile(user);
        var key = ResolveCharacterKey(data.gameSeed);
        ClientCharacter? saved = null;
        Inventory? inventory = null;
        bool readable = key.HasValue;
        if (key is { } resolved)
        {
            try
            {
                saved = ClientCharacterStore.Recover(CharacterFolder, resolved, out var backup);
                if (backup) _log?.Warning("[NetMod][Continue] Recovered client character from backup {Key}", resolved);
                if (saved != null) inventory = ReadInventory(saved.Inventory);
            }
            catch (Exception ex)
            {
                readable = false;
                saved = null;
                _log?.Warning(ex, "[NetMod][Continue] Keeping unreadable client checkpoint intact");
            }
        }

        // Legacy runs and first-time joiners have no independent character. Never
        // use the host's inventory as their initial checkpoint. Keep world data intact.
        bool starter = saved == null;
        if (starter)
        {
            inventory = new Inventory();
            var sword = new InventItem(new InventItemKind.Weapon("StartSword".AsHaxeString()));
            // refillAmmo touches HUD.ME, which does not exist yet during activation.
            inventory.add(sword);
            saved = new ClientCharacter(key.GetValueOrDefault(), 100, 100, 1, 0, 1, 1, 1, 0,
                0, 0, 0, data.itemPermaId, []);
            _log?.Warning("[NetMod][Continue] No usable client character for {Key}, starting with basic equipment", key);
        }

        if (saved?.OpenedDoors is { } receipts) _openedWithPayment.UnionWith(receipts);
        if (fullGame == null) inventory!.onReload();
        data.inventory = inventory!;
        data.life = saved!.Life;
        data.maxLife = saved.MaxLife;
        data.healings = saved.Healings;
        data.cells = saved.Cells;
        data.brutalityTier = saved.Brutality;
        data.tacticTier = saved.Tactics;
        data.survivalTier = saved.Survival;
        data.curseCounter = saved.Curses;
        data.money = saved.Money;
        data.debt = saved.Debt;
        data.perkResetCount = saved.PerkResets;
        data.itemPermaId = Math.Max(data.itemPermaId, saved.ItemCounter);
        if (fullGame?.hero is { } loadedHero) loadedHero.inventory = inventory!;
        orig(user);
        try
        {
            // Full saves also contain live equipment managers pointing at the host's items.
            // Rebuild those after native reload, when the HUD and skill manager exist.
            if (fullGame?.hero is { } hero)
            {
                // A world saved with a crawling host also contains their
                // frozen body. Local death state is reapplied by ResumeDeath.
                if (hero.life <= 1 && fullGame.curCine == null)
                {
                    hero.hasGravity = true;
                    hero.visible = true;
                    hero._targetable = true;
                    if (hero.controller != null) hero.controller.manualLock = false;
                    hero.unlockControls();
                    if (hero.heroHead != null)
                    {
                        hero.heroHead.heroHasHead = true;
                        hero.heroHead.headBlack = 0;
                    }
                    fullGame.curLevel?.viewport?.track(hero, true);
                }
                hero.inventory = inventory!;
                bool hud = true, init = true, transform = false;
                hero.onEquipedItemsChange(ref hud, ref init, ref transform);
                hero.brutalityTier = saved.Brutality;
                hero.tacticTier = saved.Tactics;
                hero.survivalTier = saved.Survival;
                hero.maxLife = saved.MaxLife;
                hero.life = saved.Life;
                hero.cells = saved.Cells;
                hero.curseCounter = saved.Curses;
                Flask(hero).healings = saved.Healings;
                _restoredHero = hero.HashlinkPointer;
                RefreshRestoredHud(hero);
            }
            else if (fullGame == null && user.game?.hero is { } spawned && spawned.maxLife == saved.MaxLife)
            {
                // Recomputing tiers while constructing the hero can round down fractional
                // health (e.g. 37/150 becomes 36/150). The level will initialize its HUD.
                spawned.life = saved.Life;
                _restoredHero = spawned.HashlinkPointer;
            }
            _characterBlocked = !readable;
            if (starter)
            {
                _starterNotice = readable ? "No character save found. You have starter gear." :
                    "Character save unavailable. Starter gear only. Saving disabled.";
                return;
            }
            _log?.Information("[NetMod][Continue] Restored client character {Key}, full={Full}", saved.Key, fullGame != null);
        }
        catch (Exception ex)
        {
            _log?.Warning(ex, "[NetMod][Continue] Could not apply client character, preserving checkpoint");
        }
    }
}
