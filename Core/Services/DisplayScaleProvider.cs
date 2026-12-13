using DeadCellsMultiplayerMod.Core.Abstractions;
using DeadCellsMultiplayerMod.Core.Constants;

namespace DeadCellsMultiplayerMod.Core.Services;

/// <summary>The camera already scales world labels. Cancel the extra font-atlas scale.</summary>
public sealed class DisplayScaleProvider : IDisplayScaleProvider
{
    private double _lastScale = GameConstants.NicknameScale;
    public double GetNicknameScale()
    {
        try { _lastScale = GameConstants.NicknameScale * Tools.UiScale.FontFactor; }
        catch { /* A level unload may briefly leave Main unavailable. */ }
        return _lastScale;
    }

    public void InvalidateCache() => _lastScale = GameConstants.NicknameScale;
}
