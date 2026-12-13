namespace DeadCellsMultiplayerMod.Core.Abstractions;

/// <summary>
/// Provides display scaling information based on the game font scale.
/// </summary>
public interface IDisplayScaleProvider
{
    /// <summary>
    /// Gets the appropriate nickname scale for the current font atlas.
    /// </summary>
    double GetNicknameScale();

    /// <summary>
    /// Forces recalculation of the cached scale value.
    /// </summary>
    void InvalidateCache();
}
