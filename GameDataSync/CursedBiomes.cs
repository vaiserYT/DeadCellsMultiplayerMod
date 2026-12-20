using System.Globalization;
using ModCore.Utilities;

namespace DeadCellsMultiplayerMod;

// Run fields only. Do not copy the host's unlocks or reroll the client's loot.
internal readonly record struct CursedBiomes(int Count, string Current, string[] Next)
{
    internal static CursedBiomes Capture(dc.pr.Game game)
    {
        var next = game.nextCursedLevels;
        var ids = new string[next?.length ?? 0];
        for (int i = 0; i < ids.Length; i++)
            ids[i] = ((dc.String)next!.getDyn(i)).ToString();
        return new(game.cursedLevelsCount, game.data.currentCursedLevel?.ToString() ?? "", ids);
    }

    internal void Apply(dc.pr.Game game)
    {
        // loadMainLevel chooses the following exits before entering LevelGen.
        var next = game.nextCursedLevels;
        next.resize(0);
        foreach (var id in Next) next.pushDyn(id.AsHaxeString());
        game.data.currentCursedLevel = Current.Length == 0 ? null! : Current.AsHaxeString();
        game.cursedLevelsCount = Count;
    }

    internal string Encode() => string.Create(CultureInfo.InvariantCulture, $"{Count}|{Current}|{string.Join(',', Next)}");

    internal static bool TryParse(string count, string current, string next, out CursedBiomes state)
    {
        state = default;
        static bool Id(string s) => s.Length is > 0 and <= 128 &&
            s.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
        if (!int.TryParse(count, NumberStyles.None, CultureInfo.InvariantCulture, out int n) ||
            n > 10000 || (current.Length != 0 && !Id(current)) || next.Length > 32 * 129) return false;
        string[] ids = next.Length == 0 ? [] : next.Split(',');
        if (ids.Length > 32 || !ids.All(Id)) return false;
        state = new(n, current, ids);
        return true;
    }
}
