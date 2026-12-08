using dc.en;
using dc.pr;
using ModCore.Utilities;
using Serilog;
using dc;
using HaxeProxy.Runtime;
using dc.shader;
using dc.hl.types;
using Hashlink.Virtuals;
using dc.libs.heaps.slib;
using DeadCellsMultiplayerMod.Ghost.GhostBase;
namespace DeadCellsMultiplayerMod
{
    public class GhostHero
    {
        private sealed class LabelState
        {
            public dc.ui.Text Label { get; }
            public string TextValue { get; set; }
            public int TextLength { get; set; }

            public LabelState(dc.ui.Text label, string textValue)
            {
                Label = label;
                TextValue = textValue;
                TextLength = textValue.Length;
            }
        }

        private const double NickScaleWindowed = 0.8;
        private const double NickScaleFullscreen = 0.5;
        private const int WindowedDisplayMode = 0;
        private const int FullscreenDisplayMode = 1;
        private const int BorderlessDisplayMode = 2;

        private readonly Hero _me;
        private static ILogger? _log;
        private readonly Dictionary<Entity, LabelState> _labels = new();
        private readonly List<Entity> _staleLabels = new();
        private static int _cachedDisplayMode = int.MinValue;
        private static int _cachedFullScreenMode = int.MinValue;
        private static double _cachedNicknameScale = NickScaleWindowed;

        private const double RestartFrameIndex = 0;

        public int PlayerId { get; }

        public GhostKing king = null!;
        public KingHead.Kinghead kinghead = null!;


        public GhostHero(
        int playerId,
        dc.pr.Game game,
        Hero me,
        ILogger logger,
        ModEntry entry)
        {
            PlayerId = playerId;
            _ = game;
            _ = entry;
            _me = me;
            _log = logger;
        }


        public GhostKing CreateGhostKing(Level level, string? label = null)
        {

            king = new GhostKing(level, (int)-1000, (int)-1000);
            king.init();
            king.set_level(level);
            king.set_team(level.teamHero);
            king._targetable = true;
            king.hasWineGlass = false;
            king.lifeBarAbove = true;
            king.initLife(100, 100);
            king.hasRepelling = true;
            king.collisionMode = new CollisionMode.Normal();
            king.hasEntityTouchChecks = true;
            king.onActivate(_me, true);
            king.canBeActivated(_me);
            king.needsLongPress = true;
            king.hasEntityTouchChecks = true;


            bool sics = false;
            king.enableAllPhysics(Ref<bool>.From(ref sics));
            king.visible = true;
            var miniMap = ModEntry.miniMap;
            if (miniMap != null && _me._level == king._level)
            {
                miniMap.track(king, 14888237, "minimapHero".AsHaxeString(), null, true, null, null, null);
            }
            if (!string.IsNullOrWhiteSpace(label))
                SetLabel(king, label);
            king.spr._animManager.play("idle".AsHaxeString(), null, null).loop(null);
            return king;
        }

        public void disposeKing(GhostKing k)
        {
            if (k == null)
                return;

            if (ReferenceEquals(king, k))
                king = null!;

            try
            {
                if (_labels.ContainsKey(k))
                    _labels.Remove(k);
            }
            catch
            {
            }

            DisposeKingRuntime(k);
        }

        public static void DisposeKingRuntime(GhostKing k)
        {
            if (k == null)
                return;

            List<Exception>? failures = null;
            try
            {
                Level? level = null;
                try { level = k._level; } catch { }

                try
                {
                    if (k.spr != null)
                    {
                        ColorMap shader = (ColorMap)k.spr.getShader(ColorMap.Class);
                        if (shader != null)
                        {
                            k.spr.removeShader(shader);
                            k.spr.lib = null;
                        }
                    }
                }
                catch (Exception ex)
                {
                    failures ??= new List<Exception>();
                    failures.Add(ex);
                }

                try
                {
                    if (!k.destroyed)
                        k.destroy();
                }
                catch (Exception ex)
                {
                    failures ??= new List<Exception>();
                    failures.Add(ex);
                }

                if (level != null)
                {
                    try { level.runEntitiesGC(); } catch { }
                    try { RemoveKingFromLevelCollections(level, k); } catch { }
                }
                else
                {
                    try { k.dispose(); } catch { }
                }
            }
            catch (Exception ex)
            {
                failures ??= new List<Exception>();
                failures.Add(ex);
            }

            if (failures != null && failures.Count > 0)
                _log?.Warning("[NetMod] GhostKing dispose reported {Count} step failure(s)", failures.Count);
        }

        private static void RemoveKingFromLevelCollections(Level level, GhostKing k)
        {
            level.entities?.remove(k);
            level.qTreeEntities?.remove(k);
            level.savedEntities?.remove(k);
            level.entitiesGC?.remove(k);

            ArrayBytes_Int? clids = null;
            try { clids = k.getEntityCLIDS(); } catch { }
            if (clids == null || level.entitiesByClass == null)
                return;

            for (var i = 0; i < clids.length; i++)
            {
                var entries = level.entitiesByClass.get(clids.getDyn(i)) as ArrayObj;
                entries?.remove(k);
            }
        }

        /// <summary>
        /// Strip any GhostKing instances from a level's entity collections so they cannot leak into
        /// MSave / Continue. Safe to call during level create and immediately before writeSave.
        /// </summary>
        public static int PurgeGhostKingsFromLevel(Level? level)
        {
            if (level == null)
                return 0;

            ClearSavedReferencesToGhostKings(level);

            var ghosts = new HashSet<GhostKing>();
            CollectGhostKings(level.entities, ghosts);
            CollectGhostKings(level.qTreeEntities, ghosts);
            CollectGhostKings(level.savedEntities, ghosts);
            CollectGhostKings(level.entitiesGC, ghosts);

            foreach (var ghost in ghosts)
                DisposeKingRuntime(ghost);

            return ghosts.Count;
        }

        /// <summary>
        /// Drops what still points at a remote player's avatar from objects that ARE saved.
        /// </summary>
        /// <remarks>
        /// Taking the avatar out of the level's entity lists does not keep it out of a save. The
        /// save follows references, and an enemy chasing the remote player holds one in its target
        /// fields. A live two-instance session showed exactly that: the log reported the avatar
        /// purged, and the save written in the same second still contained it - which is how
        /// saves came to carry this mod's types at all. Enemies re-acquire their target on the
        /// next update, so nothing is lost by clearing it for the instant the save is taken.
        /// </remarks>
        public static int ClearSavedReferencesToGhostKings(Level? level)
        {
            if (level == null)
                return 0;

            var cleared = 0;
            try
            {
                cleared += ClearGhostKingReferences(level.entities);
                cleared += ClearGhostKingReferences(level.savedEntities);
            }
            catch (Exception ex)
            {
                DeadCellsMultiplayerMod.Tools.HookGuard.Report("GhostHero.ClearSavedReferencesToGhostKings", ex);
            }

            if (cleared > 0)
            {
                Log.Information(
                    "[NetMod] Cleared {Count} reference(s) to remote player avatars from saved entities",
                    cleared);
            }

            return cleared;
        }

        private static int ClearGhostKingReferences(ArrayObj? entries)
        {
            if (entries == null)
                return 0;

            var cleared = 0;
            for (var i = 0; i < entries.length; i++)
            {
                switch (entries.getDyn(i))
                {
                    case Mob mob:
                        try
                        {
                            if (mob.aTarget is GhostKing)
                            {
                                mob.setAttackTarget(null);
                                cleared++;
                            }
                        }
                        catch { }

                        try
                        {
                            if (mob.nemesisTarget is GhostKing)
                            {
                                mob.setNemesisTarget(null);
                                cleared++;
                            }
                        }
                        catch { }

                        try
                        {
                            if (mob.revealer is GhostKing)
                            {
                                mob.revealer = null;
                                cleared++;
                            }
                        }
                        catch { }
                        break;

                    case Hero hero:
                        try
                        {
                            if (hero.focused is GhostKing)
                            {
                                hero.focused = null;
                                cleared++;
                            }
                        }
                        catch { }
                        break;
                }
            }

            return cleared;
        }

        public static int PurgeGhostKingsFromCurrentGame()
        {
            try
            {
                // Every level that is loaded, not just the one the local hero stands in. A save
                // writes all of them, and the other player's avatar lives wherever THAT player is:
                // with the host inside a side room and the other player still out in the main
                // level, looking only at the host's room left the avatar - and the enemies holding
                // it as their target - in the save. Observed in a live session.
                var levels = new HashSet<Level>(ReferenceEqualityComparer.Instance);

                void AddWithParents(Level? level)
                {
                    for (var depth = 0; level != null && depth < 8 && levels.Add(level); depth++)
                    {
                        try { level = level.from; }
                        catch { level = null; }
                    }
                }

                try { AddWithParents(ModEntry.me?._level); } catch { }

                dc.pr.Game? game = null;
                try { game = ModEntry.Instance?.game ?? dc.pr.Game.Class.ME; } catch { }
                try { AddWithParents(game?.curLevel); } catch { }
                try
                {
                    var subLevels = game?.subLevels;
                    if (subLevels != null)
                    {
                        for (var i = 0; i < subLevels.length; i++)
                            AddWithParents(subLevels.getDyn(i) as Level);
                    }
                }
                catch
                {
                }

                var purged = 0;
                foreach (var level in levels)
                    purged += PurgeGhostKingsFromLevel(level);
                return purged;
            }
            catch
            {
                return 0;
            }
        }

        private static void CollectGhostKings(ArrayObj? entries, HashSet<GhostKing> ghosts)
        {
            if (entries == null)
                return;

            for (var i = 0; i < entries.length; i++)
            {
                if (entries.getDyn(i) is GhostKing ghost)
                    ghosts.Add(ghost);
            }
        }

        public void SetLabel(Entity entity, string? text)
        {
            if (entity == null) return;
            var normalizedText = string.IsNullOrWhiteSpace(text) ? "Guest" : text;
            if (_labels.TryGetValue(entity, out var existing))
            {
                if (existing.Label.parent != null)
                {
                    if (!string.Equals(existing.TextValue, normalizedText, StringComparison.Ordinal))
                    {
                        try { existing.Label.set_text(normalizedText.AsHaxeString()); } catch { }
                        existing.TextValue = normalizedText;
                        existing.TextLength = normalizedText.Length;
                    }
                    return;
                }

                try { existing.Label.remove(); } catch { }
                _labels.Remove(entity);
            }
            _Assets _Assets = Assets.Class;
            var nicknameColor = dc.ui.Text.Class.COLORS.get("ST".AsHaxeString());
            dc.ui.Text text_h2d = _Assets.makeText(normalizedText.AsHaxeString(), nicknameColor, null, entity.spr);
            var targetScale = GetNicknameScale();
            text_h2d.y -= 80;
            text_h2d.x -= 2.5 * normalizedText.Length;
            text_h2d.alpha = 0.8;
            text_h2d.customScale = targetScale;
            text_h2d.onResize();
            text_h2d.textColor = nicknameColor;
            _labels[entity] = new LabelState(text_h2d, normalizedText);
        }

        public void UpdateLabels()
        {
            if (_labels.Count == 0) 
            {
                return;
            } 
            var targetScale = GetNicknameScale();
            _staleLabels.Clear();
            foreach (var pair in _labels)
            {
                var entity = pair.Key;
                var state = pair.Value;
                var label = state.Label;
                if (entity == null || label == null || entity.spr == null || label.parent == null)
                {
                    if (entity != null)
                        _staleLabels.Add(entity);
                    continue;
                }

                var targetX = -2.5 * state.TextLength;
                var targetY = -80;
                label.customScale = targetScale;
                label.onResize();
                if (entity.dir < 0)
                {
                    label.scaleX = -label.scaleX;
                    label.x = -targetX;
                }
                else
                {
                    label.x = targetX;
                }
                label.y = targetY;
            }

            if (_staleLabels.Count == 0) return;
            for (int i = 0; i < _staleLabels.Count; i++)
            {
                _labels.Remove(_staleLabels[i]);
            }
        }

        private static double GetNicknameScale()
        {
            try
            {
                var win = dc.hxd.Window.Class.getInstance();
                if (win != null)
                {
                    var displayMode = int.MinValue;
                    var sdlWin = win.window;
                    if (sdlWin != null)
                        displayMode = sdlWin.displayMode;

                    var mode = win.fullScreenMode;
                    if (_cachedDisplayMode == displayMode && _cachedFullScreenMode == mode)
                        return _cachedNicknameScale;

                    _cachedDisplayMode = displayMode;
                    _cachedFullScreenMode = mode;
                    _cachedNicknameScale = ResolveNicknameScale(displayMode, mode);
                    return _cachedNicknameScale;
                }
            }
            catch
            {
            }

            return _cachedNicknameScale;
        }

        private static double ResolveNicknameScale(int displayMode, int fullScreenMode)
        {
            if (displayMode == FullscreenDisplayMode || displayMode == BorderlessDisplayMode)
                return NickScaleFullscreen;
            if (displayMode == WindowedDisplayMode)
                return NickScaleWindowed;

            if (fullScreenMode == FullscreenDisplayMode || fullScreenMode == BorderlessDisplayMode)
                return NickScaleFullscreen;
            if (fullScreenMode == WindowedDisplayMode)
                return NickScaleWindowed;

            return NickScaleWindowed;
        }

    }
}
