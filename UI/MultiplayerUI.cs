using dc;
using DeadCellsMultiplayerMod.Tools;
using DeadCellsMultiplayerMod.Ghost.Rendering;
using DeadCellsMultiplayerMod.Core.Models;
using dc.en;
using dc.en.mob;
using dc.h2d;
using dc.hxd;
using dc.libs._Cooldown;
using dc.pr;
using dc.tool;
using dc.ui;
using dc.ui.hud;
using DeadCellsMultiplayerMod.Interface.ModuleInitializing;
using HaxeProxy.Runtime;
using ModCore.Events;
using ModCore.Utilities;
using Serilog;
using Cooldown = CooldownHelper.Cooldown;
using DeadCellsMultiplayerMod.MultiplayerModUI.Connection;
using ModCore.Events.Interfaces.Game.Hero;

namespace DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI
{

    public class MultiplayerUI :
        IEventReceiver,
        IOnAdvancedModuleInitializing,
        IOnHeroUpdate
    {
        private sealed class LifeSlot
        {
            public int SlotIndex { get; }
            public dc.ui.hud.LifeBar LifeBar { get; }
            public FlowBox Container { get; }
            public dc.h2d.Object LabelBox { get; }
            public Graphics? ChipGraphics { get; set; }
            public GhostLabelState? NameLabel { get; set; }
            public dc.ui.Text? StatusText { get; set; }
            public string? LastLabel { get; set; }
            public string? LastStatus { get; set; }
            public int LastLife { get; set; } = int.MinValue;
            public int LastMaxLife { get; set; } = int.MinValue;
            public int LastLif { get; set; } = int.MinValue;
            public int LastBonusLife { get; set; } = int.MinValue;
            public int LastRecover { get; set; } = int.MinValue;

            // Game-art plate (null when the UI atlas could not be used; the drawn chip is used then).
            public Bitmap? ArtFill { get; set; }
            public Bitmap? ArtCap { get; set; }
            public Bitmap? ArtTrail { get; set; }
            public Bitmap? ArtPortrait { get; set; }
            public Bitmap? ArtSkull { get; set; }
            public bool UsesArt => ArtFill != null;
            public bool Downed { get; set; }
            public int UserId { get; set; }
            public double LayoutScale, FontFactor;
            public double FillRatio { get; set; } = 1.0;
            public double TrailRatio { get; set; } = 1.0;
            public long TrailHoldUntilTicks { get; set; }
            public long LastAnimTicks { get; set; }

            public LifeSlot(int slotIndex, dc.ui.hud.LifeBar lifeBar, FlowBox container, dc.h2d.Object labelBox)
            {
                SlotIndex = slotIndex;
                LifeBar = lifeBar;
                Container = container;
                LabelBox = labelBox;
            }
        }

        private ModEntry mod { get; set; }
        private dc.h2d.Flow toplib { get; set; } = null!;
        public static dc.h2d.Flow flowContainer = null!;
        internal static void ReleaseSession()
        {
            if (_instance is not { } ui) return;
            ui._boundNet = null;
            ui.ClearSlots();
            lock (SystemMsgSync) PendingSystemMessages.Clear();
            while (ActiveSystemMessages.Count > 0)
                RemoveSystemMessageAt(ActiveSystemMessages.Count - 1);
            try { flowContainer?.remove(); } catch { }
            flowContainer = null!;
        }
        private NetNode? _boundNet;
        public int SlotIndex { get; set; }

        private LifeSlot?[] _slots = System.Array.Empty<LifeSlot?>();
        private bool[] _slotActive = System.Array.Empty<bool>();
        private HUD? _hud;
        private long _hudReadyAfterTicks;

        private int lastLife = 0;
        private int lastMaxLife = 0;
        private int _lastHostConnectedClientCount = -1;

        // Throttle: KingLifeUpdate is hooked on updateLifeBar AND called from OnHeroUpdate, so
        // without this it ran twice per frame during combat. ~33ms keeps HUD response invisible.
        private long _lastKingLifeUpdateTicks;
        private static readonly long KingLifeUpdateMinIntervalTicks =
            System.Diagnostics.Stopwatch.Frequency / 30;

        private static MultiplayerUI? _instance;

        internal static object? TextMetrics()
        {
            var slot = _instance?._slots.FirstOrDefault(s => s?.NameLabel?.Label.parent != null);
            return slot == null ? null : new { name = slot.NameLabel?.TextMetrics(),
                hp = Tools.TestHarness.LabelMetric(slot.StatusText) };
        }

        // Party plate layout (panel-local units), matching the mockup: bronze name plate on the
        // left, long dark bar plate with a segmented HP fill extending to the right.
        private const double PartyChipX = 18.0;
        private const double PartyChipY = 42.0;
        private const double PartyChipGapY = 52.0;
        private const double PlateTotalW = 300.0;
        private const double NamePlateW = 82.0;
        private const double NamePlateH = 42.0;
        private const double BarPlateX = 76.0;
        private const double BarPlateH = 26.0;
        private const double BarPlateY = (NamePlateH - BarPlateH) / 2.0;
        private const double PartyBarX = BarPlateX + 7.0;
        private const double PartyBarY = BarPlateY + 7.0;
        private const double PartyBarW = PlateTotalW - 7.0 - PartyBarX;
        private const double PartyBarH = BarPlateH - 14.0;
        private const int PartyBarSegments = 6;


        public MultiplayerUI(ModEntry Entry, int slotIndex = 0)
        {
            mod = Entry;
            SlotIndex = slotIndex;
            _instance = this;
            EventSystem.AddReceiver(this);
        }

        void IOnAdvancedModuleInitializing.OnAdvancedModuleInitializing(ModEntry entry)
        {

            entry.Logger.Information("\x1b[32m[[ModEntry.MultiplayerUI] Initializing MultiplayerUI...]\x1b[0m ");
            Hook_HUD.initHero += Hook_HUD_initking;
            Hook_Hero.updateLifeBar += Hook_Hero_kinglifupdate;
        }

        private void Hook_HUD_initking(Hook_HUD.orig_initHero orig, HUD self)
        {
            // The custom plate is owned by a vanilla FlowBox, so old HUD disposal owns its
            // render lifecycle. Drop our references before initializing the replacement HUD.
            try { ClearSlots(); } catch { }

            orig(self);

            _hud = self;
            int slotCount = NetNode.MaxClientSlots;
            _slots = new LifeSlot?[slotCount];
            _slotActive = new bool[slotCount];

            // Remote HP is already cached during a level transition. Do not create font-backed
            // custom labels from inside Game.loadMainLevel; wait until the new HUD has settled.
            _hudReadyAfterTicks = System.Diagnostics.Stopwatch.GetTimestamp()
                + (long)(System.Diagnostics.Stopwatch.Frequency * 1.5);
        }
        public bool CanUseJumpHit()
        {
            try
            {
                var fastCheck = ModEntry.me?.cd?.fastCheck;
                if (fastCheck == null)
                    return false;

                int key = Cooldown.Encode(Cooldown.Keys.JUMP_HIT);
                return !fastCheck.exists(key);
            }
            catch { return false; }
        }
        public void Debugkeys()
        {
            // Developer spawn/perk/cooldown hotkeys are intentionally disabled in production.
            // They previously wrote directly into engine-owned fastCheck maps and constructed
            // runtime perk items during combat, both of which can poison Hashlink state.
        }
        private void Hook_Hero_kinglifupdate(Hook_Hero.orig_updateLifeBar orig, Hero self)
        {
            orig(self);
            KingLifeUpdate(self);
        }

        private dc.libs.Process process()
        {
            bool? titleLib = null;
            return new TitleScreen(titleLib);
        }

        public void KingLifeUpdate(Hero self)
        {
            // Driven from both Hook_Hero.updateLifeBar and OnHeroUpdate — in combat that is two
            // full passes per frame (snapshot lock, label Trim/allocations, percent formatting per
            // slot). One pass per rendered frame is enough; HP changes are picked up by the next
            // frame at worst.
            var nowTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            if (nowTicks - _lastKingLifeUpdateTicks < KingLifeUpdateMinIntervalTicks)
                return;
            _lastKingLifeUpdateTicks = nowTicks;

            var net = ModEntry._net;
            if (net == null)
            {
                if (_boundNet != null)
                {
                    _boundNet = null;
                    lastLife = int.MinValue;
                    lastMaxLife = int.MinValue;
                    _lastHostConnectedClientCount = -1;
                    ClearSlots();
                }
                return;
            }

            if (!ReferenceEquals(_boundNet, net))
            {
                _boundNet = net;
                lastLife = int.MinValue;
                lastMaxLife = int.MinValue;
                _lastHostConnectedClientCount = -1;
                ClearSlots();
            }

            if (net.IsHost)
            {
                var connectedClients = NetNode.ConnectedClientCount;
                if (connectedClients != _lastHostConnectedClientCount)
                {
                    _lastHostConnectedClientCount = connectedClients;
                    lastLife = int.MinValue;
                    lastMaxLife = int.MinValue;
                }
            }
            else
            {
                _lastHostConnectedClientCount = -1;
            }


            if (lastLife != self.life || lastMaxLife != self.maxLife)
            {
                net.SendHP(self.life, self.maxLife, self.life, self.bonusLife, self.radius);
                lastLife = self.life;
                lastMaxLife = self.maxLife;
            }

            if (_slots.Length == 0)
                return;

            if (!net.TryGetRemoteHpSnapshots(out var snapshots) || snapshots.Count == 0)
            {
                ClearSlots();
                return;
            }

            try
            {
                System.Array.Clear(_slotActive, 0, _slotActive.Length);
                var localId = net.id;
                var layout = UiScale.GetResolutionScale();
                foreach (var remote in snapshots)
                {
                    if (!ModEntry.TryGetClientIndex(localId, remote.Id, out var slotIndex))
                        continue;
                    if (slotIndex < 0 || slotIndex >= _slots.Length)
                        continue;

                    // Position/name packets can create a remote snapshot before the first HP packet arrives.
                    // Do not render a broken 0 / 0 party frame; wait for real HP data.
                    if (remote.MaxLife <= 0)
                        continue;

                    var slot = _slots[slotIndex];
                    if (slot == null)
                    {
                        if (System.Diagnostics.Stopwatch.GetTimestamp() < _hudReadyAfterTicks)
                            continue;
                        var hud = _hud;
                        if (hud == null)
                            continue;
                        var lifeBar = new dc.ui.hud.LifeBar(new LifeBarColorMode.Normal(), null);
                        slot = initkingLife(hud, slotIndex, lifeBar);
                        _slots[slotIndex] = slot;
                        Log.Information("[NetMod][PartyHUD] created plate slot={Slot}", slotIndex);
                    }

                    var displayName = ModEntry.GetClientLabel(slotIndex);
                    if (string.IsNullOrWhiteSpace(displayName) ||
                        string.Equals(displayName, "Guest", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(displayName, LobbySession.RemoteUsername, StringComparison.Ordinal))
                    {
                        if (!string.IsNullOrWhiteSpace(remote.Username))
                            displayName = remote.Username.Trim();
                    }
                    if (string.IsNullOrWhiteSpace(displayName))
                        displayName = "Guest";
                    slot.UserId = remote.Id;
                    var font = UiScale.FontFactor;
                    if (layout != slot.LayoutScale || font != slot.FontFactor)
                    {
                        slot.LayoutScale = layout;
                        slot.FontFactor = font;
                        slot.LabelBox.scaleX = slot.LabelBox.scaleY = layout;
                        slot.LastLabel = slot.LastStatus = null;
                    }
                    UpdateSlotLabel(slot, displayName);
                    if (slot.UsesArt)
                    {
                        var downed = false;
                        try { downed = ModEntry.IsRemotePlayerDowned(remote.Id); } catch { }
                        if (downed != slot.Downed)
                        {
                            SetArtDowned(slot, downed);
                            slot.LastStatus = null; // force the label to switch to/from DOWNED
                        }
                    }
                    UpdateLifeBar(slot, remote.Life, remote.MaxLife, remote.Lif, remote.BonusLife, remote.Recover, ModEntry.PartnerStatus(remote.Id));
                    _slotActive[slotIndex] = true;
                }
            }
            finally
            {
                NetNode.ReleaseConsumedList(snapshots);
            }

            RemoveInactiveSlots();
            AnimateArtPlates();
        }


        private LifeSlot initkingLife(HUD self, int slotIndex, dc.ui.hud.LifeBar kinglifeui)
        {
            this.toplib = self.topRightFlowT;

            // The OUTER owner is a vanilla-managed FlowBox. The inner panel is a plain Object so
            // its graphics/text keep exact positions, but it cannot outlive the owning HUD.
            FlowBox owner = FlowBox.Class.createBoxValidation(
                null, Ref<double>.Null, Ref<double>.Null, Ref<bool>.Null, null);
            owner.isVertical = false;
            owner.box.alpha = 0;
            owner.set_horizontalAlign(new FlowAlign.Middle());
            owner.set_verticalAlign(new FlowAlign.Middle());

            var panel = new dc.h2d.Object(null);
            owner.addChild(panel);

            var chip = new Graphics(panel);
            chip.visible = true;
            var art = TryBuildArtPlate(panel);
            if (art != null)
                chip.visible = false;

            dc.ui.Text statusText = Assets.Class.makeText(
                "0%".AsHaxeString(),
                dc.ui.Text.Class.COLORS.get("WO".AsHaxeString()),
                false,
                panel);
            statusText.y = BarPlateY + 5.0;
            statusText.textColor = 0xF4F8FF;
            try { kinglifeui.visible = false; } catch { }

            this.toplib.addChild(owner);
            this.toplib.isVertical = true;
            this.toplib.set_verticalAlign(new FlowAlign.Top());
            this.toplib.set_horizontalAlign(new FlowAlign.Right());

            var slot = new LifeSlot(slotIndex, kinglifeui, owner, panel)
            {
                ChipGraphics = art == null ? chip : null,
                StatusText = statusText,
                LastStatus = "0%",
                ArtFill = art?.Fill,
                ArtCap = art?.Cap,
                ArtTrail = art?.Trail,
                ArtPortrait = art?.Portrait,
                ArtSkull = art?.Skull
            };
            if (art == null)
            {
                DrawPartyChip(slot, 0, 1, 0);
            }
            else
            {
                SetArtFill(slot, 0.0);
            }
            return slot;
        }

        // ------------------------------------------------------------------ game-art plate
        //
        // Built from the game's own UI atlas: the bronze name frame used by menus and the very
        // pieces the player's own health bar is made of. Layout is in atlas pixels, drawn 2x.

        private const double ArtScale = 2.0;

        // Portrait medallion (left) and bar block (right), in atlas pixels.
        private const int ArtFrameSize = 36;
        private const int ArtBarX = 40, ArtBarY = 15, ArtBarW = 112, ArtBarH = 15;
        private const int ArtFillX = ArtBarX + 2, ArtFillY = ArtBarY + 2, ArtFillW = ArtBarW - 4, ArtFillH = 11;

        // Where the texts go in panel units (the art is drawn ArtScale times larger).
        private const double ArtNameX = (ArtBarX + 1) * ArtScale;
        private const double ArtNameY = -1.0;
        private const double ArtStatusRegionX = ArtFillX * ArtScale;
        private const double ArtStatusRegionW = ArtFillW * ArtScale;
        private const double ArtStatusY = ArtFillY * ArtScale + 2.0;

        private const double LowLifeRatio = 0.30;

        /// <summary>False once the UI atlas failed to build a plate; the drawn plate is used then.</summary>
        private static bool UiAtlasUsable = true;

        private sealed class ArtPlate
        {
            public Bitmap Fill = null!;
            public Bitmap Cap = null!;
            public Bitmap Trail = null!;
            public Bitmap Portrait = null!;
            public Bitmap Skull = null!;
        }

        private static dc.h2d.Tile UiTile(string name)
        {
            var tile = dc.Assets.Class.ui.getTile(name.AsHaxeString(), Ref<int>.Null, Ref<double>.Null, Ref<double>.Null, null);
            if (tile == null || tile.width <= 0 || tile.height <= 0)
                throw new InvalidOperationException("UI tile missing: " + name);
            return tile;
        }

        private static Bitmap Strip(string tileName, dc.h2d.Object parent, double x, double y, double w, double h)
        {
            var tile = UiTile(tileName);
            var bmp = new Bitmap(tile, parent);
            bmp.x = x;
            bmp.y = y;
            bmp.scaleX = w / tile.width;
            bmp.scaleY = h / tile.height;
            return bmp;
        }

        private static Bitmap Centered(string tileName, dc.h2d.Object parent, double cx, double cy)
        {
            var tile = UiTile(tileName);
            var bmp = new Bitmap(tile, parent);
            bmp.x = System.Math.Round(cx - tile.width / 2.0);
            bmp.y = System.Math.Round(cy - tile.height / 2.0);
            return bmp;
        }

        /// <summary>
        /// The partner plate, made only of the game's own UI art: the Beheaded portrait in a
        /// bronze frame, and the exact pieces the player's own health bar is built from.
        /// </summary>
        private static ArtPlate? TryBuildArtPlate(dc.h2d.Object panel)
        {
            dc.h2d.Object? root = null;
            try
            {
                root = new dc.h2d.Object(panel);
                root.scaleX = ArtScale;
                root.scaleY = ArtScale;

                // Medallion: bronze frame, then the portrait over its navy middle so only the
                // bronze rim shows around it.
                var frame = new ScaleGrid(UiTile("ui/frameBg"), 5, 5, root);
                frame.width = ArtFrameSize;
                frame.height = ArtFrameSize;
                var portraitTop = Centered("ui/portrait", root, ArtFrameSize / 2.0, ArtFrameSize / 2.0);
                var skullTop = Centered("ui/leaderboardDeath", root, ArtFrameSize / 2.0, ArtFrameSize / 2.0);
                skullTop.visible = false;

                // Bar block.
                var barFrame = new ScaleGrid(UiTile("ui/lifeBg"), 3, 3, root);
                barFrame.x = ArtBarX;
                barFrame.y = ArtBarY;
                barFrame.width = ArtBarW;
                barFrame.height = ArtBarH;

                Strip("ui/lifeEmpty", root, ArtFillX, ArtFillY, ArtFillW, ArtFillH);
                var trail = Strip("ui/lifeDecay", root, ArtFillX, ArtFillY, ArtFillW, ArtFillH);
                var fill = Strip("ui/lifeFull", root, ArtFillX, ArtFillY, ArtFillW, ArtFillH);
                var cap = Strip("ui/lifeStartEnd", root, ArtFillX + ArtFillW - 1, ArtFillY, 1, ArtFillH);

                for (var i = 1; i < 4; i++)
                {
                    var sep = new Bitmap(UiTile("ui/lifeSeparator"), root);
                    sep.x = System.Math.Round(ArtFillX + ArtFillW * i / 4.0 - 1.0);
                    sep.y = ArtFillY - 0.5;
                }

                var decoTile = UiTile("ui/lifeDeco");
                var deco = new Bitmap(decoTile, root);
                deco.x = ArtBarX + System.Math.Round((ArtBarW - decoTile.width) / 2.0);
                deco.y = ArtBarY + ArtBarH - 1;

                return new ArtPlate { Fill = fill, Cap = cap, Trail = trail, Portrait = portraitTop, Skull = skullTop };
            }
            catch (Exception ex)
            {
                UiAtlasUsable = false;
                Log.Warning("[NetMod][PartyHUD] game-art plate unavailable, using the drawn one: {Message}", ex.Message);
                try { root?.remove(); } catch { }
                return null;
            }
        }

        private static void PlaceName(LifeSlot slot, string label)
        {
            slot.NameLabel?.Remove();
            var name = NicknameFont.Create(slot.LabelBox, label, UiScale.NicknamePixels(slot.LayoutScale),
                slot.Downed ? 0xFF7468 : 0xFFE5A0);
            slot.NameLabel = name;
            var limit = slot.UsesArt ? ArtStatusRegionW : NamePlateW - 8;
            if (name.Texture is { } texture)
            {
                var item = name.Label;
                var scale = System.Math.Min(1 / slot.LayoutScale, limit / texture.width);
                item.scaleX = item.scaleY = scale;
                var x = slot.UsesArt ? ArtNameX : (NamePlateW - scale * texture.width) / 2;
                var y = ((slot.UsesArt ? ArtBarY * ArtScale : NamePlateH) - scale * texture.height) / 2;
                item.x = System.Math.Round(x * slot.LayoutScale) / slot.LayoutScale;
                item.y = System.Math.Round(y * slot.LayoutScale) / slot.LayoutScale;
            }
            else if (name.Label is dc.ui.Text native)
            {
                native.customScale = (slot.UsesArt ? 0.75 : 0.8) * slot.FontFactor;
                native.onResize();
                UiScale.FitWidth(native, limit);
                if (slot.UsesArt)
                {
                    native.x = ArtNameX;
                    native.y = ArtNameY;
                }
                else
                {
                    native.y = 11;
                    CenterText(native, label, 0.0, NamePlateW);
                }
            }
        }

        private static void PlaceStatus(LifeSlot slot, string status)
        {
            if (slot.StatusText == null)
                return;
            slot.StatusText.customScale = 0.6 * slot.FontFactor;
            slot.StatusText.onResize();
            UiScale.FitWidth(slot.StatusText, slot.UsesArt ? ArtStatusRegionW : PartyBarW);
            if (slot.UsesArt)
            {
                CenterText(slot.StatusText, status, ArtStatusRegionX, ArtStatusRegionW);
                slot.StatusText.y = ArtStatusY;
            }
            else
            {
                CenterText(slot.StatusText, status, PartyBarX, PartyBarW);
            }
        }

        private static void SetArtFill(LifeSlot slot, double ratio)
        {
            ratio = System.Math.Clamp(ratio, 0.0, 1.0);
            var fill = slot.ArtFill;
            var cap = slot.ArtCap;
            if (fill == null || cap == null)
                return;

            var w = System.Math.Round(ArtFillW * ratio);
            if (ratio > 0.0 && w < 1.0)
                w = 1.0;
            fill.visible = w > 0.0;
            if (w > 0.0)
                fill.scaleX = w / System.Math.Max(1, fill.tile.width);
            cap.visible = w >= 1.0 && w < ArtFillW;
            cap.x = ArtFillX + w - 1.0;

            // Losing health leaves the lost part lit for a moment, then it drains away.
            if (ratio < slot.FillRatio)
                slot.TrailHoldUntilTicks = System.Diagnostics.Stopwatch.GetTimestamp() + System.Diagnostics.Stopwatch.Frequency * 45 / 100;
            if (ratio > slot.TrailRatio)
                slot.TrailRatio = ratio;
            slot.FillRatio = ratio;
            ApplyTrail(slot);
            ApplyLowLifeLook(slot, 1.0);
        }

        private static void ApplyTrail(LifeSlot slot)
        {
            var trail = slot.ArtTrail;
            if (trail == null)
                return;
            var w = System.Math.Round(ArtFillW * System.Math.Clamp(slot.TrailRatio, 0.0, 1.0));
            trail.visible = slot.TrailRatio > slot.FillRatio + 0.001 && w > 0.0;
            if (trail.visible)
                trail.scaleX = w / System.Math.Max(1, trail.tile.width);
        }

        private static dc.h2d.Tile? s_fillTile, s_capTile, s_lowFillTile, s_lowCapTile;

        /// <summary>
        /// A partner low on health gets the game's red bar (the boss bar's fill and cap), pulsing;
        /// otherwise the normal green one. <paramref name="pulse"/> is 0..1.
        /// </summary>
        private static void ApplyLowLifeLook(LifeSlot slot, double pulse)
        {
            var fill = slot.ArtFill;
            var cap = slot.ArtCap;
            if (fill == null || cap == null)
                return;
            try
            {
                s_fillTile ??= UiTile("ui/lifeFull");
                s_capTile ??= UiTile("ui/lifeStartEnd");
                s_lowFillTile ??= UiTile("ui/lifeFullBoss");
                s_lowCapTile ??= UiTile("ui/lifeBossStartEnd");

                var low = !slot.Downed && slot.FillRatio <= LowLifeRatio;
                var wantFill = low ? s_lowFillTile : s_fillTile;
                if (!ReferenceEquals(fill.tile, wantFill))
                {
                    fill.tile = wantFill;
                    cap.tile = low ? s_lowCapTile : s_capTile;
                }
                fill.alpha = low ? 0.7 + 0.3 * pulse : 1.0;
                cap.alpha = fill.alpha;
            }
            catch
            {
            }
        }

        private static void SetArtDowned(LifeSlot slot, bool downed)
        {
            if (slot.Downed == downed)
                return;
            slot.Downed = downed;
            if (slot.ArtPortrait != null)
                slot.ArtPortrait.visible = !downed;
            if (slot.ArtSkull != null)
                slot.ArtSkull.visible = downed;
            if (slot.LastLabel != null) PlaceName(slot, slot.LastLabel);
            ApplyLowLifeLook(slot, 1.0);
        }

        private void AnimateArtPlates()
        {
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            var seconds = now / (double)System.Diagnostics.Stopwatch.Frequency;
            foreach (var slot in _slots)
            {
                if (slot == null || !slot.UsesArt)
                    continue;
                var dt = slot.LastAnimTicks == 0 ? 0.0 : (now - slot.LastAnimTicks) / (double)System.Diagnostics.Stopwatch.Frequency;
                slot.LastAnimTicks = now;
                try
                {
                    if (slot.TrailRatio > slot.FillRatio && now >= slot.TrailHoldUntilTicks)
                    {
                        slot.TrailRatio = System.Math.Max(slot.FillRatio, slot.TrailRatio - System.Math.Min(dt, 0.1) * 0.8);
                        ApplyTrail(slot);
                    }

                    if (!slot.Downed && slot.FillRatio <= LowLifeRatio)
                        ApplyLowLifeLook(slot, 0.5 + 0.5 * System.Math.Sin(seconds * 7.0));

                    // A downed partner's skull breathes so the plate reads as "needs help".
                    if (slot.Downed && slot.ArtSkull != null)
                        slot.ArtSkull.alpha = 0.65 + 0.35 * System.Math.Sin(seconds * 4.0);
                }
                catch
                {
                }
            }
        }

        /// <summary>Centers a dc.ui.Text horizontally inside [regionX, regionX + regionW].</summary>
        private static void CenterText(dc.ui.Text? text, string label, double regionX, double regionW)
        {
            if (text == null)
                return;

            double textWidth;
            try
            {
                textWidth = text.textWidth * text.scaleX;
            }
            catch
            {
                textWidth = label.Length * 10.0;
            }

            if (textWidth <= 0)
                textWidth = label.Length * 10.0;

            text.x = System.Math.Max(regionX + 4.0, regionX + (regionW - textWidth) * 0.5);
        }

        /// <summary>The name plate is small; trim long Steam names so they stay inside it.</summary>
        private static string FitDisplayName(string displayName)
        {
            // The game-art plate has the whole bar width for the name; the drawn fallback has
            // only its small name box.
            var maxChars = _instance?._slots.Length > 0 && UiAtlasUsable ? 16 : 9;
            if (string.IsNullOrWhiteSpace(displayName))
                return "Guest";
            displayName = displayName.Trim();
            return displayName.Length <= maxChars ? displayName : displayName[..(maxChars - 1)] + "…";
        }

        private static void UpdateSlotLabel(LifeSlot slot, string displayName)
        {
            if (string.IsNullOrWhiteSpace(displayName))
                displayName = "Guest";
            displayName = FitDisplayName(displayName);

            if (slot.LastLabel != displayName || slot.NameLabel?.Label.parent == null ||
                slot.NameLabel.Label is Bitmap bitmap && bitmap.tile.isDisposed())
            {
                PlaceName(slot, displayName);
                slot.LastLabel = displayName;
            }
        }

        private static void UpdateLifeBar(LifeSlot slot, int life, int maxLife, int lif, int bonusLife, int recover, string? downStatus = null)
        {
            var safeMaxLife = System.Math.Max(1, maxLife);
            var safeLife = System.Math.Max(0, System.Math.Min(life, safeMaxLife));
            var safeLif = System.Math.Max(0, System.Math.Min(lif <= 0 ? safeLife : lif, safeMaxLife));
            var percent = safeMaxLife <= 0 ? 0 : (int)System.Math.Round((safeLife * 100.0) / safeMaxLife);
            var status = downStatus ?? (!slot.UsesArt ? $"{percent}%" : $"{safeLife} / {safeMaxLife}");

            if (slot.LastLife == safeLife &&
                slot.LastMaxLife == safeMaxLife &&
                slot.LastLif == safeLif &&
                slot.LastBonusLife == bonusLife &&
                slot.LastRecover == recover &&
                string.Equals(slot.LastStatus, status, StringComparison.Ordinal))
            {
                return;
            }

            if (slot.ArtFill != null)
            {
                try { SetArtFill(slot, slot.Downed ? 0.0 : safeLife / (double)safeMaxLife); } catch { }
            }
            else
            {
                DrawPartyChip(slot, safeLife, safeMaxLife, percent);
            }

            if (slot.StatusText != null && !string.Equals(slot.LastStatus, status, StringComparison.Ordinal))
            {
                // The colour is taken when the text is rebuilt, so it has to be set first.
                slot.StatusText.textColor = slot.Downed ? 0xFF6B5E : percent <= 25 ? 0xFF9B8A : percent <= 50 ? 0xFFE0A6 : 0xF4F8FF;
                slot.StatusText.set_text(status.AsHaxeString());
                PlaceStatus(slot, status);
                slot.LastStatus = status;
            }

            slot.LastLife = safeLife;
            slot.LastMaxLife = safeMaxLife;
            slot.LastLif = safeLif;
            slot.LastBonusLife = bonusLife;
            slot.LastRecover = recover;
        }

        private static void DrawPartyChip(LifeSlot slot, int life, int maxLife, int percent)
        {
            var g = slot.ChipGraphics;
            if (g == null)
                return;

            try
            {
                g.clear();

                double fullAlpha = 1.0;
                int shadowColor = 0x000000;

                // --- Soft drop shadow under both plates. ---
                double shadowAlpha = 0.38;
                g.beginFill(Ref<int>.From(ref shadowColor), Ref<double>.From(ref shadowAlpha));
                g.drawRect(3.0, BarPlateY + 3.0, PlateTotalW, BarPlateH);
                g.drawRect(3.0, 3.0, NamePlateW, NamePlateH);
                g.endFill();

                // --- Bar plate (drawn first so the name plate overlaps its left edge). ---
                // Thin gold/bronze outline around a near-black panel, like the mockup.
                int barOutline = 0xC98A4B;
                g.beginFill(Ref<int>.From(ref barOutline), Ref<double>.From(ref fullAlpha));
                g.drawRect(BarPlateX, BarPlateY, PlateTotalW - BarPlateX, BarPlateH);
                g.endFill();

                int barPanel = 0x14161F;
                g.beginFill(Ref<int>.From(ref barPanel), Ref<double>.From(ref fullAlpha));
                g.drawRect(BarPlateX + 2.0, BarPlateY + 2.0, PlateTotalW - BarPlateX - 4.0, BarPlateH - 4.0);
                g.endFill();

                // HP bar shell (dark inset).
                int barBorder = 0x07090F;
                g.beginFill(Ref<int>.From(ref barBorder), Ref<double>.From(ref fullAlpha));
                g.drawRect(PartyBarX - 2.0, PartyBarY - 2.0, PartyBarW + 4.0, PartyBarH + 4.0);
                g.endFill();

                int barBackColor = 0x11202A;
                g.beginFill(Ref<int>.From(ref barBackColor), Ref<double>.From(ref fullAlpha));
                g.drawRect(PartyBarX, PartyBarY, PartyBarW, PartyBarH);
                g.endFill();

                // HP fill with pixel-art highlight/shade bands.
                var safeMax = System.Math.Max(1, maxLife);
                var safeLife = System.Math.Max(0, System.Math.Min(life, safeMax));
                var fillW = PartyBarW * safeLife / safeMax;

                if (fillW > 0)
                {
                    int fillColor = percent <= 25 ? 0xC94040 : percent <= 50 ? 0xD89036 : 0x4CBB5E;
                    int fillHighlight = percent <= 25 ? 0xE87B6E : percent <= 50 ? 0xF0BC6E : 0x7FDD82;
                    int fillShade = percent <= 25 ? 0x8C2A2A : percent <= 50 ? 0x9C6420 : 0x2E8F45;

                    g.beginFill(Ref<int>.From(ref fillColor), Ref<double>.From(ref fullAlpha));
                    g.drawRect(PartyBarX, PartyBarY, fillW, PartyBarH);
                    g.endFill();

                    g.beginFill(Ref<int>.From(ref fillHighlight), Ref<double>.From(ref fullAlpha));
                    g.drawRect(PartyBarX, PartyBarY, fillW, 2.0);
                    g.endFill();

                    g.beginFill(Ref<int>.From(ref fillShade), Ref<double>.From(ref fullAlpha));
                    g.drawRect(PartyBarX, PartyBarY + PartyBarH - 2.0, fillW, 2.0);
                    g.endFill();
                }

                // Segment dividers across the whole bar (visible over the fill, near-invisible
                // over the dark empty part), like the notched bar in the mockup.
                for (int i = 1; i < PartyBarSegments; i++)
                {
                    var dividerX = PartyBarX + PartyBarW * i / PartyBarSegments - 1.0;
                    g.beginFill(Ref<int>.From(ref barBorder), Ref<double>.From(ref fullAlpha));
                    g.drawRect(dividerX, PartyBarY, 2.0, PartyBarH);
                    g.endFill();
                }

                // --- Name plate (bronze frame, chamfered pixel-art corners, navy inner). ---
                int plateDark = 0x3A1B12;
                g.beginFill(Ref<int>.From(ref plateDark), Ref<double>.From(ref fullAlpha));
                g.drawRect(4.0, 0.0, NamePlateW - 8.0, NamePlateH);
                g.drawRect(0.0, 4.0, NamePlateW, NamePlateH - 8.0);
                g.drawRect(2.0, 2.0, NamePlateW - 4.0, NamePlateH - 4.0);
                g.endFill();

                int plateBronze = 0xA44E32;
                g.beginFill(Ref<int>.From(ref plateBronze), Ref<double>.From(ref fullAlpha));
                g.drawRect(6.0, 2.0, NamePlateW - 12.0, NamePlateH - 4.0);
                g.drawRect(2.0, 6.0, NamePlateW - 4.0, NamePlateH - 12.0);
                g.drawRect(4.0, 4.0, NamePlateW - 8.0, NamePlateH - 8.0);
                g.endFill();

                // Lighter bronze top edge for that lit-from-above look.
                int plateBronzeLight = 0xC66B42;
                g.beginFill(Ref<int>.From(ref plateBronzeLight), Ref<double>.From(ref fullAlpha));
                g.drawRect(6.0, 2.0, NamePlateW - 12.0, 2.0);
                g.endFill();

                // Navy inner window.
                int plateInnerEdge = 0x2A3A5E;
                g.beginFill(Ref<int>.From(ref plateInnerEdge), Ref<double>.From(ref fullAlpha));
                g.drawRect(7.0, 7.0, NamePlateW - 14.0, NamePlateH - 14.0);
                g.endFill();

                int plateInner = 0x1A2340;
                g.beginFill(Ref<int>.From(ref plateInner), Ref<double>.From(ref fullAlpha));
                g.drawRect(8.0, 8.0, NamePlateW - 16.0, NamePlateH - 16.0);
                g.endFill();
            }
            catch
            {
            }
        }

        private void ClearSlots()
        {
            if (_slots.Length == 0)
                return;

            var removed = 0;
            for (int i = 0; i < _slots.Length; i++)
            {
                var slot = _slots[i];
                if (slot == null)
                    continue;
                try
                {
                    slot.NameLabel?.Remove();
                    toplib?.removeChild(slot.Container);
                    slot.Container.remove();
                    removed++;
                }
                catch { }
                _slots[i] = null;
            }

            if (removed > 0)
                Log.Information("[NetMod][PartyHUD] cleared {Count} plate(s)", removed);
        }

        private void RemoveInactiveSlots()
        {
            if (_slots.Length == 0)
                return;

            for (int i = 0; i < _slots.Length; i++)
            {
                if (_slotActive[i])
                    continue;
                var slot = _slots[i];
                if (slot == null)
                    continue;
                try
                {
                    slot.NameLabel?.Remove();
                    toplib?.removeChild(slot.Container);
                    slot.Container.remove();
                }
                catch { }
                _slots[i] = null;
            }
        }


        private sealed class SystemMessageEntry
        {
            public dc.ui.Text Text = null!;
            public double LifetimeSeconds;
            public double FadeSeconds;
            public double ElapsedSeconds;
        }

        private sealed class PendingSystemMessage
        {
            public string Text = string.Empty;
            public double LifetimeSeconds;
            public double FadeSeconds;
        }

        private static readonly object SystemMsgSync = new();
        private static readonly Queue<PendingSystemMessage> PendingSystemMessages = new();
        private static readonly List<SystemMessageEntry> ActiveSystemMessages = new();

        private const int MaxSystemMessages = 8;
        private const double DefaultSystemMsgLifetimeSeconds = 10.0;
        private const double DefaultSystemMsgFadeSeconds = 2.5;
        private const double SystemMsgXOffsetPx = 20.0;
        private const double SystemMsgYOffsetPx = 250.0;
        private const double SystemMsgScale = 1.2;
        private static double _messageScale, _messageWidth;

        private static void ScaleMessage(dc.ui.Text text)
        {
            text.customScale = _messageScale;
            text.onResize();
            UiScale.FitWidth(text, _messageWidth);
        }

        public static void PushSystemMessage(string message, double lifetimeSeconds = DefaultSystemMsgLifetimeSeconds, double fadeSeconds = DefaultSystemMsgFadeSeconds)
        {
            if (string.IsNullOrWhiteSpace(message))
                return;

            var normalizedLifetime = System.Math.Max(0.25, lifetimeSeconds);
            var normalizedFade = System.Math.Max(0.15, System.Math.Min(fadeSeconds, normalizedLifetime));
            lock (SystemMsgSync)
            {
                PendingSystemMessages.Enqueue(new PendingSystemMessage
                {
                    Text = message.Trim(),
                    LifetimeSeconds = normalizedLifetime,
                    FadeSeconds = normalizedFade
                });
            }
        }

        public void DebugUI(string @string)
        {
            PushSystemMessage(@string, 5.0, 1.5);
        }

        private static bool EnsureSystemMessageFlow()
        {
            var hud = HUD.Class.ME;
            var root = hud?.root;
            if (root == null)
                return false;
            if (hud == null)
                return false;

            if (flowContainer == null || flowContainer.parent == null || !ReferenceEquals(flowContainer.parent, root))
            {
                try { flowContainer?.remove(); } catch { }
                flowContainer = new dc.h2d.Flow(root);
                flowContainer.multiline = true;
                flowContainer.isVertical = true;
                flowContainer.set_verticalAlign(new FlowAlign.Top());
                flowContainer.set_horizontalAlign(new FlowAlign.Left());
            }

            var pixelScale = hud.get_pixelScale.Invoke();
            flowContainer.x = SystemMsgXOffsetPx * pixelScale;
            flowContainer.y = SystemMsgYOffsetPx * pixelScale;
            flowContainer.alpha = 1;
            flowContainer.visible = true;
            root.addChild(flowContainer);
            return true;
        }

        private static void RemoveSystemMessageAt(int index)
        {
            if (index < 0 || index >= ActiveSystemMessages.Count)
                return;

            var entry = ActiveSystemMessages[index];
            try
            {
                flowContainer?.removeChild(entry.Text);
                entry.Text.remove();
            }
            catch
            {
            }
            ActiveSystemMessages.RemoveAt(index);
        }

        private static void EnqueueSystemMessageInternal(PendingSystemMessage pending)
        {
            if (flowContainer == null || pending == null)
                return;

            var text = Assets.Class.makeText(
                pending.Text.AsHaxeString(),
                dc.ui.Text.Class.COLORS.get("WO".AsHaxeString()),
                false,
                flowContainer);
            ScaleMessage(text);
            text.textColor = 0xFFFFFF;
            text.alpha = 1;

            ActiveSystemMessages.Add(new SystemMessageEntry
            {
                Text = text,
                LifetimeSeconds = pending.LifetimeSeconds,
                FadeSeconds = pending.FadeSeconds,
                ElapsedSeconds = 0
            });

            while (ActiveSystemMessages.Count > MaxSystemMessages)
                RemoveSystemMessageAt(0);
        }

        private void UpdateSystemMessages(double dt)
        {
            if (!EnsureSystemMessageFlow())
                return;

            lock (SystemMsgSync)
            {
                if (ActiveSystemMessages.Count == 0 && PendingSystemMessages.Count == 0)
                    return;
                var scale = SystemMsgScale * UiScale.ScreenText(UiScale.GetResolutionScale());
                var width = dc.hxd.Window.Class.getInstance().get_width() - flowContainer.x - 20;
                if (scale != _messageScale || width != _messageWidth)
                {
                    _messageScale = scale;
                    _messageWidth = width;
                    foreach (var entry in ActiveSystemMessages)
                        ScaleMessage(entry.Text);
                }
                while (PendingSystemMessages.Count > 0)
                    EnqueueSystemMessageInternal(PendingSystemMessages.Dequeue());
            }

            if (ActiveSystemMessages.Count == 0)
                return;

            for (int i = ActiveSystemMessages.Count - 1; i >= 0; i--)
            {
                var msg = ActiveSystemMessages[i];
                msg.ElapsedSeconds += dt;

                var fadeStart = System.Math.Max(0.0, msg.LifetimeSeconds - msg.FadeSeconds);
                if (msg.ElapsedSeconds >= fadeStart)
                {
                    var fadeT = (msg.ElapsedSeconds - fadeStart) / System.Math.Max(0.01, msg.FadeSeconds);
                    var alpha = 1.0 - fadeT;
                    if (alpha < 0) alpha = 0;
                    msg.Text.alpha = alpha;
                }

                if (msg.ElapsedSeconds >= msg.LifetimeSeconds)
                    RemoveSystemMessageAt(i);
            }
        }

        void IOnHeroUpdate.OnHeroUpdate(double dt)
        {
            UpdateSystemMessages(dt);
            var hero = ModEntry.me;
            if (hero != null)
                KingLifeUpdate(hero);
            Debugkeys();
        }
    }
}
