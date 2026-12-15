using DeadCellsMultiplayerMod.Tools;
using Xunit;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public class UiScaleTests
{
    [Theory]
    [InlineData(800, 600)]
    [InlineData(1024, 768)]
    [InlineData(1280, 720)]
    [InlineData(1366, 768)]
    [InlineData(1920, 1080)]
    [InlineData(2560, 1440)]
    [InlineData(3440, 1440)]
    [InlineData(3840, 2160)]
    public void MenuFitsBothAxesAndKeepsRelativeTextSize(int width, int height)
    {
        var layout = UiScale.Layout(width, height);
        Assert.InRange(1120 * layout, 1, width + 0.001);
        Assert.InRange(800 * layout, 1, height + 0.001);
        Assert.InRange(33.48 * layout, 20, 0.05 * height);
    }

    [Theory]
    [InlineData(1009, 204.5, 600)]
    [InlineData(720, 0, 720)]
    [InlineData(2560, 320, 1920)]
    [InlineData(720, -5, 720)]
    [InlineData(720, 600, 720)]
    public void MenuFitsTheTitleScene(int window, double inset, int span)
    {
        Assert.Equal(span, UiScale.SceneSpan(window, inset));
    }

    [Fact]
    public void SmallWindowChromeChangesDoNotCauseSteps()
    {
        Assert.Equal(1, UiScale.Layout(1920, 1082));
        Assert.Equal(2, UiScale.Layout(3840, 2160));
        Assert.Equal(UiScale.Layout(2560, 1440), UiScale.Layout(3440, 1440));
        Assert.InRange(UiScale.Layout(1920, 1040), 0.98, 1);
    }

    [Theory]
    [InlineData(20, 1)]
    [InlineData(30, 1)]
    [InlineData(22, 1)]
    [InlineData(33, 1)]
    [InlineData(22, 2)]
    [InlineData(33, 2)]
    public void NativeFontAndSpriteScalingCancelOnce(int height, double scale)
    {
        var line = height * scale * UiScale.TextFactor(height, scale);
        Assert.Equal(30, line, 6);
        Assert.Equal(15, line * Core.Constants.GameConstants.NicknameScale, 6);
    }

    [Theory]
    [InlineData(960, 1032, 18)]
    [InlineData(1920, 1080, 20)]
    [InlineData(3840, 2160, 40)]
    public void NameUsesScreenPixels(int w, int h, int pixels) =>
        Assert.Equal(pixels, UiScale.NicknamePixels(UiScale.Layout(w, h)));

    [Fact]
    public void WidthLimitOnlyReducesOverflowingText()
    {
        Assert.Equal(0.8, UiScale.Fit(0.8, 90, 120));
        Assert.Equal(0.4, UiScale.Fit(0.8, 240, 120), 6);
    }
}
