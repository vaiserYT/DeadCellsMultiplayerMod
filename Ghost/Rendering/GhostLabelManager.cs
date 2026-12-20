using dc;
using DeadCellsMultiplayerMod.Core.Abstractions;
using DeadCellsMultiplayerMod.Core.Models;
using DeadCellsMultiplayerMod.Tools;

namespace DeadCellsMultiplayerMod.Ghost.Rendering;

/// <summary>
/// Manages nickname labels for ghost entities.
/// </summary>
public sealed class GhostLabelManager : IGhostRenderer
{
    private readonly Dictionary<dc.Entity, GhostLabelState> _labels = new();
    private readonly List<dc.Entity> _staleLabels = new();
    private readonly IDisplayScaleProvider _scaleProvider;

    internal object? TextMetrics() => _labels.Values.FirstOrDefault()?.TextMetrics();

    private const double LabelYOffset = -68.0;
    private readonly List<(double X, double Y, double Width, double Height)> _occupied = new();
    private readonly List<dc.Entity> _resize = new();

    public GhostLabelManager(IDisplayScaleProvider scaleProvider)
    {
        _scaleProvider = scaleProvider ?? throw new ArgumentNullException(nameof(scaleProvider));
    }

    public void SetLabel(dc.Entity entity, string? text)
    {
        if (entity == null) return;

        var normalizedText = NormalizeText(text);

        if (_labels.TryGetValue(entity, out var existing))
        {
            if (existing.Label.parent != null && existing.TextValue == normalizedText) return;
            existing.Remove();
            _labels.Remove(entity);
        }

        CreateLabel(entity, normalizedText, UiScale.NicknamePixels(UiScale.GetResolutionScale()));
    }

    public void UpdateLabels()
    {
        if (_labels.Count == 0) return;

        int size = UiScale.NicknamePixels(UiScale.GetResolutionScale());
        _resize.Clear();
        _staleLabels.Clear();
        _occupied.Clear();
        // The local tutorial creates a tip at the same anchor as the name.
        if (ModEntry.me is { tutoTip: { destroyed: false, visible: true }, spr: { } body })
        {
            double dx = 0, dy = LabelYOffset;
            var point = dc.Main.Class.ME.localToGlobal(body, ref dx, ref dy);
            if (double.IsFinite(point.x) && double.IsFinite(point.y))
                _occupied.Add((point.x - 5 * size, point.y - size, 10 * size, 2 * size));
        }

        foreach (var pair in _labels)
        {
            var entity = pair.Key;
            var state = pair.Value;
            var label = state.Label;

            if (entity.destroyed || entity.spr == null)
            {
                _staleLabels.Add(entity);
                continue;
            }
            if (size != state.Size || label is dc.h2d.Bitmap bmp && bmp.tile.isDisposed())
            {
                _resize.Add(entity);
                continue;
            }
            UpdateLabelPosition(entity, state);
        }

        foreach (var entity in _resize)
        {
            var text = _labels[entity].TextValue;
            RemoveLabel(entity);
            CreateLabel(entity, text, size);
            UpdateLabelPosition(entity, _labels[entity]);
        }
        _resize.Clear();
        CleanupStaleLabels();
    }

    public void CleanupStaleLabels()
    {
        if (_staleLabels.Count == 0) return;

        foreach (var entity in _staleLabels)
        {
            RemoveLabel(entity);
        }
        _staleLabels.Clear();
    }

    internal void Clear()
    {
        foreach (var state in _labels.Values) state.Remove();
        _labels.Clear();
        _staleLabels.Clear();
        _resize.Clear();
        _occupied.Clear();
    }

    internal void RemoveLabel(dc.Entity entity)
    {
        if (_labels.Remove(entity, out var state)) state.Remove();
    }

    private void CreateLabel(dc.Entity entity, string text, int size)
    {
        var state = NicknameFont.Create(null, text, size);
        _labels[entity] = state;
        state.Label.visible = false;
    }

    private void UpdateLabelPosition(dc.Entity entity, GhostLabelState state)
    {
        var label = state.Label;
        var sprite = entity.spr;
        if (sprite == null) { label.visible = false; return; }
        if (state.Texture is { } tex)
        {
            // The world is rendered at reduced resolution. Project the anchor
            // onto the HUD so the glyphs themselves stay at screen resolution.
            var root = dc.pr.Game.Class.ME?.hud?.root;
            if (root == null || sprite.parent == null || !sprite.visible || sprite.alpha <= 0)
            {
                label.visible = false;
                return;
            }
            if (label.parent?.HashlinkPointer != root.HashlinkPointer) root.addChild(label);
            double x = 0, y = LabelYOffset;
            // Main already returns viewport coordinates (letterboxing removed).
            // Applying globalToLocal again subtracts the black bars twice.
            var local = dc.Main.Class.ME.localToGlobal(sprite, ref x, ref y);
            var scale = System.Math.Abs(root.matD);
            if (!double.IsFinite(local.x) || !double.IsFinite(local.y) || !double.IsFinite(scale) || scale < 0.01) { label.visible = false; return; }
            label.visible = true;
            double leftPx = System.Math.Round(local.x - tex.width * 0.5);
            double topPx = System.Math.Round(local.y - tex.height * 0.5);
            // Keep both names readable when players stand on the same tile.
            for (int i = 0; i < _occupied.Count; i++)
            {
                var other = _occupied[i];
                if (leftPx >= other.X + other.Width + 3 || leftPx + tex.width + 3 <= other.X ||
                    topPx >= other.Y + other.Height + 2 || topPx + tex.height + 2 <= other.Y) continue;
                topPx = other.Y - tex.height - 2;
                i = -1;
            }
            _occupied.Add((leftPx, topPx, tex.width, tex.height));
            var factor = 1 / scale;
            if (label.x != leftPx * factor || label.y != topPx * factor || label.scaleX != factor)
            {
                label.scaleX = label.scaleY = factor;
                label.x = leftPx * factor;
                label.y = topPx * factor;
                label.posChanged = true;
            }
            return;
        }
        label.visible = true;
        if (label.parent?.HashlinkPointer != sprite.HashlinkPointer) sprite.addChild(label);
        int width;
        if (label is dc.ui.Text native)
        {
            var targetScale = _scaleProvider.GetNicknameScale();
            if (state.AppliedScale != targetScale)
            {
                native.customScale = targetScale;
                native.onResize();
                UiScale.FitWidth(native, 120);
                native.y = LabelYOffset - 5;
                state.AppliedScale = targetScale;
            }
            width = native.textWidth;
        }
        else return;
        var signedScale = System.Math.Abs(label.scaleY) * (entity.dir < 0 ? -1 : 1);
        var left = -0.5 * width * signedScale;
        if (label.scaleX != signedScale) label.scaleX = signedScale;
        if (label.x != left) label.x = left;
    }

    private static string NormalizeText(string? text)
    {
        return string.IsNullOrWhiteSpace(text) ? "Guest" : text;
    }
}
