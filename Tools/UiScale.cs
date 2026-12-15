using ModCore.Utilities;
using Window = dc.hxd.Window;

namespace DeadCellsMultiplayerMod.Tools;

/// <summary>Screen layout is in window pixels. World labels already inherit the camera transform.</summary>
public static class UiScale
{
    private static double s_lastLayout = 1;
    private static double s_lastPixelScale = 3;
    private static double s_measuredAt;
    private static double s_factor = 1;

    // Reference typography and plate dimensions were authored at 1920x1080, pixelScale 3.
    // Give small windows a little extra space for reading, but keep both columns on screen.
    internal static double Layout(double width, double height)
    {
        var ratio = Math.Min(width / 1920, height / 1080);
        var preferred = ratio < 1 ? Math.Sqrt(ratio) : ratio;
        return Math.Min(preferred, Math.Min(width / 1120, height / 800));
    }

    // TitleScreen already offsets the scene inside the letterbox. Its children
    // use coordinates relative to that offset, including in each split-screen seat.
    internal static int SceneSpan(int window, double inset)
    {
        double visible = window - 2 * inset;
        return inset > 0 && visible >= 160 ? (int)Math.Round(visible) : window;
    }

    public static double GetResolutionScale()
    {
        var window = Window.Class.getInstance();
        if (window == null) return s_lastLayout;
        var w = window.get_width();
        var h = window.get_height();
        if (w > 0 && h > 0) s_lastLayout = Layout(w, h);
        return s_lastLayout;
    }

    internal static double PixelScale
    {
        get
        {
            var scale = dc.Main.Class.ME?.pixelScale ?? 0;
            if (scale > 0) s_lastPixelScale = scale;
            return s_lastPixelScale;
        }
    }

    internal static double TextFactor(double lineHeight, double spriteScale) =>
        30.0 / (lineHeight * Math.Abs(spriteScale));

    // Dead Cells reuses the same atlas at several pixelScale values and can further
    // scale its sprite. Measure once in the UI thread, including that native transform.
    internal static double FontFactor
    {
        get
        {
            var pixelScale = PixelScale;
            if (pixelScale == s_measuredAt) return s_factor;
            var sample = dc.Assets.Class.makeText("Ag".AsHaxeString(), 0xffffff, false, null);
            try
            {
                sample.customScale = 1;
                sample.onResize();
                var factor = TextFactor(sample.textHeight, sample.scaleY);
                if (double.IsFinite(factor) && factor > 0)
                {
                    s_factor = factor;
                    s_measuredAt = pixelScale;
                }
                return s_factor;
            }
            finally { sample.remove(); }
        }
    }

    internal static int NicknamePixels(double layout) => Math.Clamp((int)Math.Round(20 * layout), 18, 40);

    internal static double ScreenText(double layout) => layout * FontFactor;

    internal static double Fit(double scale, double width, double limit) =>
        width > limit && limit > 0 ? scale * limit / width : scale;

    // Measure after onResize: the engine has already selected the font atlas and charset.
    internal static void FitWidth(dc.ui.Text label, double limit)
    {
        var scale = label.customScale;
        var fitted = Fit(scale, label.textWidth * Math.Abs(label.scaleX), limit);
        if (fitted == scale) return;
        label.customScale = fitted;
        label.onResize();
    }
}
