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
        private FPoint? kingLastHeadPos;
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

            var requested = king?.RemoteHeadSkinId;
            customHead = false;
            forcedCustomHead = null!;
            _customHeadInfoCache = null!;
            if (string.IsNullOrWhiteSpace(requested) || !TryBindHead(requested))
                TryBindHead("BaseFlame");

            // HeroHead owns the FX atlas, pool and batches. Keep them together:
            // the body sprite supplies coordinates, not the texture for particles.
            base.init(parent, fromUI, ref fromUI1);
            _particlesHidden = false;
            _lastForcedPosX = _lastForcedPosY = double.NaN;
            TintBaseHeadEye(forcedCustomHead?.item?.ToString() == "BaseFlame");
            heroHasHead = true;
            alwaysShowHead = true;
            alwaysShowEye = true;
        }

        private bool TryBindHead(string id)
        {
            var rows = ModEntry.customHeads;
            if (rows?.array == null)
                return false;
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
                forcedCustomHead = info;
                _customHeadInfoCache = info;
                return true;
            }
            return false;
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

        public override void updateHeadFx(double c1)
        {
            var sprite = king?.spr;
            if (sprite == null)
                return;

            // The parent is the remote body sprite. Its transform already handles
            // facing and world position, so use the bone in sprite-local space.
            var bone = king!.ResolveHeadSkeleton();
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
            var hero = me;
            var ghost = king;
            if (hero == null || ghost == null || ghost.spr == null)
            {
                return;
            }

            var savedLastHeadPos = hero.lastHeadPos;
            bool savedHeroVisible;
            try { savedHeroVisible = hero.visible; } catch { savedHeroVisible = true; }
            bool ghostVisible;
            try { ghostVisible = ghost.visible; } catch { ghostVisible = true; }
            if (kingLastHeadPos == null)
            {
                kingLastHeadPos = new FPoint(0, 0);
            }
            hero.lastHeadPos = kingLastHeadPos;
            try { hero.visible = ghostVisible; } catch { }

            try
            {
                // Vanilla emits configured particles on its own cooldown. It
                // restores sprite visibility, but never re-enables our batches.
                base.updateHeadFx(c1);
                postUpdate();
                var hideParticles = !ghostVisible;
                if (_particlesHidden != hideParticles)
                {
                    headNormalSb?.set_visible(ghostVisible);
                    headAddSb?.set_visible(ghostVisible);
                    _particlesHidden = hideParticles;
                }
                if (!ghostVisible)
                {
                    customHeadSpr?.set_visible(false);
                    customBackSpr?.set_visible(false);
                    eye?.set_visible(false);
                }
            }
            finally
            {
                kingLastHeadPos = hero.lastHeadPos;
                hero.lastHeadPos = savedLastHeadPos;
                try { hero.visible = savedHeroVisible; } catch { }
            }
        }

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
