namespace DeadCellsMultiplayerMod.Core.Models;

public sealed class GhostLabelState(dc.h2d.Object label, string textValue, int size, dc.h3d.mat.Texture? texture = null)
{
    public dc.h2d.Object Label { get; } = label;
    public string TextValue { get; } = textValue;
    internal int Size { get; } = size;
    internal dc.h3d.mat.Texture? Texture { get; } = texture;
    internal double AppliedScale { get; set; }

    internal object? TextMetrics()
    {
        if (Label is dc.ui.Text native) return Tools.TestHarness.LabelMetric(native);
        if (Texture is not { } tex || Label.parent == null) return null;
        var t = Label;
        return new { x = t.x, y = t.y, w = tex.width * System.Math.Abs(t.scaleX),
            h = tex.height * System.Math.Abs(t.scaleY), parentScale = System.Math.Abs(t.parent.matD),
            renderedHeight = tex.height * System.Math.Abs(t.matD), face = "Segoe UI", size = Size };
    }

    public void Remove()
    {
        try { Label.remove(); }
        catch { /* Parent may already be gone during a level change. */ }
        try { Texture?.dispose(); }
        catch { /* The renderer may already have shut down. */ }
    }
}
