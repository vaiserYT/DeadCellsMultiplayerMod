using dc.en;
using dc.ui.sel;
using dc.en.inter;
using DeadCellsMultiplayerMod.Tools;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;
using ModCore.Utilities;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    internal const string BodyChoiceMarker = "BodyChoice";
    private bool _carryDeathThroughExit, _locatePileOnArrival;
    private SkinSelector? _bodySelector;
    private bool _bodyConfirmed, _hasBodyHint;
    private Examinable? _bodyPile;
    private double _pileX, _pileY;

    internal static bool CanFollowThroughGate(int gateX, int helperId)
    {
        if (Instance is not { _bodyPile: not null } mod || !mod._revival.NeedsBody ||
            helperId <= 0 || IsRemotePlayerDowned(helperId)) return false;
        return RevivalCoordinator.BetweenEntranceAndPile(mod._localHeldX, mod._pileX, (gateX + .5) * 24);
    }

    internal static dc.Entity? PileTarget => Instance?._bodyPile;

    internal static string? PartnerStatus(int id)
    {
        if (Instance is not { } mod || !mod._remoteDowned.TryGetValue(id, out var state) ||
            state.LevelId != mod.GetCurrentLevelId()) return null;
        if (state.HeadAnim == BodyChoiceMarker) return Localize("Seeking body");
        return state.HasHeadPosition && RevivalCoordinator.HeadInReach(state.HeadX, state.HeadY, state.X, state.Y)
            ? Localize("Revive") : Localize("Head away");
    }

    internal static void PlayBodyFx(Hero? hero, double x, double y, bool rising)
    {
        if (hero?._level?.fx is not { } fx || !double.IsFinite(x) || !double.IsFinite(y)) return;
        try
        {
            if (rising)
            {
                fx.homunculusEntrance(x, y - 12, 0x64FFAE);
                fx.heroRespawnArrival(x, y, 0x64FFAE);
            }
            else
            {
                fx.headDotsExplosion(x, y - 34, 0xFF7655);
                fx.homunculusIntrospect(x, y - 24, hero.dir, 0xFF8252);
            }
        }
        catch (Exception ex) { Tools.HookGuard.Report("Body effects", ex); }
    }

    internal static bool WaitingForBody => Instance?._revival.NeedsBody == true;
    internal static bool ChoosingBody => Instance?._bodySelector != null;
    internal static Homunculus? FreeHeadAtExit =>
        Instance is { _bodyPile: null } mod ? mod._localDeadCine?.Head : null;

    private void RegisterBodyChoice()
    {
        dc.pr.Hook_Level.onReload += (orig, level) =>
        {
            orig(level);
            // Older multiplayer saves can include a cosmetic corpse with no
            // cooldown manager. Entity.preUpdate would crash on its first tick.
            if (LobbySession.CurrentRole == NetRole.None) return;
            foreach (var corpse in LevelEntityScan.OfType<HeroDeadCorpse>(level))
            {
                if (corpse.cd != null || corpse.destroyed) continue;
                // Native reload already attached its sprite to the scroller.
                // Unregistering alone leaves a standing, headless copy behind.
                corpse.visible = false;
                corpse.spr?.remove();
                level.unregisterEntity(corpse);
                level.savedEntities?.remove(corpse);
                level.entitiesGC?.remove(corpse);
                corpse.destroyed = true;
                Logger.Information("[Revival] Removed stale corpse during Continue");
            }
        };
        // The normal possession cinematic replaces the Hero and its inventory.
        // Only intercept the free head we own, never the vanilla rune.
        Hook_UsableBody.onActivateHomunculus += (orig, body, head) =>
        {
            if (_localDeadCine?.Head?.HashlinkPointer != head.HashlinkPointer)
                orig(body, head);
        };
        Hook_SkinSelector.onValidate += (orig, panel) =>
        {
            if (_bodySelector?.HashlinkPointer == panel.HashlinkPointer &&
                panel.getEntryAt(panel.curX, panel.curY) is { } entry &&
                !panel.isEntryLocked(entry.i) && !panel.isEntryIncompatible(entry.i))
                _bodyConfirmed = true;
            orig(panel);
        };
        Hook_SkinSelector.close += (orig, panel) =>
        {
            bool ours = _bodySelector?.HashlinkPointer == panel.HashlinkPointer;
            orig(panel);
            if (ours) _bodySelector = null;
        };
    }

    private void ClearBodyChoice()
    {
        _carryDeathThroughExit = _locatePileOnArrival = false;
        _hasBodyHint = _bodyConfirmed = false;
        _bodySelector = null;
        _bodyPile = null;
    }

    private void AwaitReplacementBody(long downId, string level)
    {
        _revival.Down(downId, leftBodyBehind: true);
        _locatePileOnArrival = true;
        _localDownedLevelId = level;
        _localFakeDeadStartedTicks = System.Diagnostics.Stopwatch.GetTimestamp();
    }

    // Bind only to Guillain's existing corpse pile. The blacksmith also
    // has an examinable named "pile", in a completely different room.
    private void LocateBodyPile(Hero hero)
    {
        _locatePileOnArrival = false;
        _bodyPile = LevelEntityScan.OfType<Examinable>(hero._level).Find(e =>
            !e.destroyed && e.loreMan is dc.level.lore.PerkShop && e.customId?.ToString() == "pile");
        // The invisible hero stays at the actual entrance. Only possession
        // may move it to the pile. With no pile, keep crawling to the next exit.
        _localDownedX = _localHeldX = (hero.cx + hero.xr) * 24;
        _localDownedY = _localHeldY = (hero.cy + hero.yr) * 24;
        _localDownedLevelId = GetCurrentLevelId();
        StoreDeath(hero);
        if (_bodyPile != null)
        {
            _pileX = (_bodyPile.cx + .5) * 24;
            _pileY = (_bodyPile.cy + 1) * 24;
            MultiplayerUI.PushSystemMessage(Localize("Choose a new body at the pile of corpses. You will lose your gold."));
        }
    }

    private bool TickBodyChoice(NetNode net)
    {
        if (_bodyPile == null || _localDeadCine?.Head is not { } head) return false;
        if (_bodySelector?.destroyed == true) _bodySelector = null;
        if (_bodySelector != null) return false;
        if (_bodyConfirmed)
        {
            _bodyConfirmed = false;
            var hero = me;
            _localDownedX = _pileX;
            _localDownedY = _pileY;
            hero._level.game.data.money = 0;
            hero.hudSetMoney(0);
            ReviveLocalPlayer(net, 0);
            return true;
        }
        bool near = _localDeadCine.TryGetHomunculusPixelPosition(out var hx, out var hy) &&
                    RevivalCoordinator.HeadInReach(hx, hy, _pileX, _pileY);
        if (near != _hasBodyHint)
        {
            _hasBodyHint = near;
            if (near) head.createLightTip(null)?.addActivate(Localize("Choose a body").AsHaxeString(), null, null);
            else head.removeLightTip();
        }
        if (near && LobbySession.BodyInteract(head.controller, true))
        {
            try
            {
                // Passing a null skin group builds an empty grid and crashes initGrid.
                _bodySelector = new SkinSelector(me.getSkinInfo().group, null);
            }
            catch (Exception ex)
            {
                Logger.Warning("[Revival] Cannot open outfit selector: {Message}", ex.Message);
            }
        }
        return false;
    }
}
