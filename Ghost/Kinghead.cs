using System;
using dc.en;
using dc.hl.types;
using dc.pr;
using dc.tool;
using dc.tool._AnimationTrack;
using DeadCellsMultiplayerMod.Ghost.GhostBase;
using HaxeProxy.Runtime;
using ModCore.Storage;
using ModCore.Utilities;

namespace DeadCellsMultiplayerMod.KingHead
{
    public class Kinghead : HeroHead, IHxbitSerializable<object>
    {
        private Hero? me;
        private GhostKing? king;
        private Hero? _visualHero;
        internal string? FusionSkin { get; init; }
        private bool _particlesHidden;
        internal string? AnchorGroup { get; private set; }
        internal int AnchorFrame { get; private set; }
        private double _lastForcedPosX = double.NaN;
        private double _lastForcedPosY = double.NaN;
        private const double ForcedPositionEpsilon = 0.05;

        public Kinghead()
        {
        }

        public Kinghead(Hero _me, GhostKing _kingSkin, Level level)
        {
            me = _me;
            king = _kingSkin;
            TryBindHeroField(_me);
        }

        private void TryBindHeroField(Hero? heroRef)
        {
            if (heroRef == null)
                return;

            try
            {
                this.hero = heroRef;
            }
            catch
            {
            }
        }

        object IHxbitSerializable<object>.GetData()
        {
            return new();
        }

        void IHxbitSerializable<object>.SetData(object data)
        {
        }

        // DCCM 35.16 proxies expose the overridable overload with `ref bool` (it was Ref<bool> before).
        public override void init(Level parent, dc.h2d.Object fromUI, ref bool fromUI1)
        {
            if (me == null)
                me = ModEntry.me ?? ModCore.Modules.Game.Instance?.HeroInstance;
            TryBindHeroField(me);

            var requested = FusionSkin ?? king?.RemoteHeadSkinId;
            customHead = false;
            forcedCustomHead = null!;
            _customHeadInfoCache = null!;
            if (string.IsNullOrWhiteSpace(requested) || !TryBindHead(requested))
                TryBindHead("BaseFlame");

            // HeroHead owns the FX atlas, pool and batches. Keep them together:
            // the body sprite supplies coordinates, not the texture for particles.
            base.init(parent, fromUI, ref fromUI1);
            // init binds Game.ME.hero. Never let its movement, sprite or idle
            // state drive the remote head (including callbacks during render).
            // The parameterless proxy does not register a gameplay entity.
            if (king != null && me != null)
            {
                _visualHero = new Hero
                {
                    spr = king.spr, mainSkillsManager = me.mainSkillsManager,
                    affects = king.affects, lastHeadPos = new FPoint(0, 0)
                };
                hero = _visualHero;
            }
            _particlesHidden = false;
            _lastForcedPosX = _lastForcedPosY = double.NaN;
            TintBaseHeadEye(forcedCustomHead?.item?.ToString() == "BaseFlame");
            heroHasHead = true;
            alwaysShowHead = true;
            alwaysShowEye = true;
        }

        private bool TryBindHead(string id)
        {
            var info = ResolveHead(id);
            if (info == null) return false;
            forcedCustomHead = info;
            _customHeadInfoCache = info;
            return true;
        }

        internal static Hashlink.Virtuals.virtual_atlas_glowData_item_particleEffects_properties_? ResolveHead(string id)
        {
            var rows = ModEntry.customHeads;
            if (rows?.array == null)
                return null;
            for (int i = 0; i < rows.array.length; i++)
            {
                var row = rows.getDyn(i);
                if (row is null)
                    continue;
                string? item = row.item?.ToString();
                if (!string.Equals(item, id, StringComparison.Ordinal))
                    continue;

                var info = new Hashlink.Virtuals.virtual_atlas_glowData_item_particleEffects_properties_();
                info.item = id.AsHaxeString();
                string? atlas = row.atlas?.ToString();
                info.atlas = (atlas ?? "customHead").AsHaxeString();
                info.glowData = HeadEntries(row.glowData);
                info.particleEffects = HeadEntries(row.particleEffects);
                info.properties = HeadEntries(row.properties);
                return info;
            }
            return null;
        }

        // CDB collections can be either a native array or an ArrayDyn wrapper.
        // Preserve every entry, including BaseFlame's independent particle layers.
        private static ArrayObj HeadEntries(object? source) => source switch
        {
            ArrayObj array => array,
            ArrayDyn dyn when dyn.array is ArrayObj entries => entries,
            _ => (ArrayObj)ArrayUtils.CreateDyn().array
        };

        private void TintBaseHeadEye(bool isBaseFlameDefault)
        {
            if (!isBaseFlameDefault)
                return;
            try
            {
                var eyeSpr = this.eye;
                if (eyeSpr == null)
                    return;

                // Mirrors the lobby default head: the base homunculus eye star
                // (fxSmallStar, Add blend) is tinted warm-orange 0xFFBF00 when usable.
                var color = eyeSpr.color;
                color.x = 1.0;
                color.y = 191.0 / 255.0;
                color.z = 0.0;
            }
            catch
            {
            }
        }

        internal void DisposeRemote()
        {
            try { base.dispose(); }
            finally
            {
                me = _visualHero = null;
                king = null;
                RetiredProxy<Kinghead>.Clear(this);
            }
        }

        public override void updateHeadFx(double c1)
        {
            if (FusionSkin != null) return; // Driven once by the common body's final pose.
            var sprite = king?.spr;
            if (sprite == null)
                return;

            // The parent is the remote body sprite. Its transform already handles
            // facing and world position, so use the bone in sprite-local space.
            if (king!.Actions.HideHead)
            {
                headNormalSb?.set_visible(false);
                headAddSb?.set_visible(false);
                customHeadSpr?.set_visible(false);
                customBackSpr?.set_visible(false);
                eye?.set_visible(false);
                _particlesHidden = true;
                return;
            }
            var bone = king.ResolveHeadSkeleton();
            if (bone != null && sprite.frameData is { } frameData && sprite.pivot is { } pivot)
            {
                var frame = sprite.frame;
                if (Tools.TestHarness.Enabled)
                {
                    AnchorGroup = sprite.groupName?.ToString();
                    AnchorFrame = frame;
                }
                TrySetForcedPos(
                    AnimationTrack_Impl_.Class.x(bone, frame) - frameData.realWid * pivot.centerFactorX,
                    AnimationTrack_Impl_.Class.y(bone, frame) - frameData.realHei * pivot.centerFactorY - 3);
            }
            else if (forcedPos == null)
            {
                return;
            }

            UpdateHeadFxWithKingContext(c1);
        }

        private void UpdateHeadFxWithKingContext(double c1)
        {
            var ghost = king;
            if (ghost?.spr == null) return;
            UpdateVisual(c1, ghost, ghost.visible);
        }

        internal void UpdateFusion(double dt, dc.Entity driver, double x, double y, bool visible)
        {
            TrySetForcedPos(x, y);
            UpdateVisual(dt, driver, visible);
        }

        private void UpdateVisual(double c1, dc.Entity body, bool visible)
        {
            var actor = _visualHero;
            if (actor == null || body.spr == null) return;
            actor.spr = body.spr;
            actor.visible = visible;
            actor.sprAlpha = body.spr.alpha;
            actor.dir = body.dir;
            actor.dx = MotionX;
            actor.dy = MotionY;
            base.updateHeadFx(c1);
            postUpdate();
            if (_particlesHidden == actor.visible)
            {
                headNormalSb?.set_visible(actor.visible);
                headAddSb?.set_visible(actor.visible);
                _particlesHidden = !actor.visible;
            }
            if (!actor.visible)
            {
                customHeadSpr?.set_visible(false);
                customBackSpr?.set_visible(false);
                eye?.set_visible(false);
            }
        }

        internal bool HasHeadPose { get; set; }
        internal double MotionX { get; set; }
        internal double MotionY { get; set; }

        private void TrySetForcedPos(double x, double y)
        {
            if (global::System.Math.Abs(_lastForcedPosX - x) <= ForcedPositionEpsilon &&
                global::System.Math.Abs(_lastForcedPosY - y) <= ForcedPositionEpsilon)
            {
                return;
            }

            this.setForcedPos(x, y);
            _lastForcedPosX = x;
            _lastForcedPosY = y;
        }

    }



}
