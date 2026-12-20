using dc.level;
using DeadCellsMultiplayerMod.Tools;

namespace DeadCellsMultiplayerMod;

// Native initPools and shop generation advance LootGen.rseed according to
// personal unlocks. Give each placement pass its own reproducible starting
// point, keeping the native candidate lists, item rolls and collision checks.
internal enum PlacementPass { HiddenBlocks = 1, Legendaries = 2, Gold = 3 }

internal static class WorldPlacement
{
    // Positive input for Rand.initSeed, independent of the process hash seed.
    internal static int Seed(int levelSeed, PlacementPass pass) =>
        1 + (int)(((uint)levelSeed + (int)pass * 104729L) % 2147483646);
}

public partial class ModEntry
{
    private void RegisterWorldPlacement()
    {
        Hook_LootGen.initHiddenBlocks += (orig, gen) =>
        {
            BeginPlacement(gen, PlacementPass.HiddenBlocks);
            orig(gen);
        };
        Hook_LootGen.generateLegendaries += (orig, gen) =>
        {
            BeginPlacement(gen, PlacementPass.Legendaries);
            orig(gen);
        };
        Hook_LootGen.initGold += (orig, gen, rooms) =>
        {
            BeginPlacement(gen, PlacementPass.Gold);
            orig(gen, rooms);
        };
    }

    private void BeginPlacement(LootGen gen, PlacementPass pass)
    {
        if (_netRole == NetRole.None) return;
        try
        {
            gen.rseed.initSeed(WorldPlacement.Seed(gen.baseSeed, pass), null);
        }
        catch (Exception ex) { HookGuard.Report("WorldPlacement.seed", ex); }
    }
}
