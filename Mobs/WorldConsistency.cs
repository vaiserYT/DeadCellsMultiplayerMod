using System.Globalization;
using System.Runtime.InteropServices;
using dc.en;
using dc.en.inter;
using dc.pr;
using static DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobSyncPrimitives;

namespace DeadCellsMultiplayerMod;

// Initial generation and the live roster are separate. A native mob can move
// or die before the first registry arrives. Never hash live positions as layout.
internal readonly record struct WorldBaseline(int Width, int Height, int Cells, int Rooms,
    int Exits, int Objects, int Enemies, int BossCells, int Dlc, int LifeTier, int DamageTier,
    int LootLevel, int Infection)
{
    internal static int InstalledDlc()
    {
        try
        {
            var dlc = dc.tool.DLC.Class;
            return dlc == null || dlc.installMaskCacheDirty ? -1 : dlc.installMask;
        }
        catch { return -1; }
    }

    internal static int Digest(List<string> rows)
    {
        rows.Sort(StringComparer.Ordinal);
        int value = 17;
        foreach (var row in rows)
        {
            foreach (var ch in row) value = unchecked(value * 31 + ch);
            value = unchecked(value * 31 + 1);
        }
        return value;
    }

    internal static int Terrain(ReadOnlySpan<int> cells)
    {
        int hash = 17;
        foreach (var cell in cells)
            hash = unchecked(hash * 31 + (cell & (1 | 8 | 16 | 64 | 512)));
        return hash;
    }

    internal static WorldBaseline? Capture(Level level, List<Mob> mobs, out string[]? details)
    {
        details = null;
        try
        {
            var map = level.map;
            int w = map.wid, h = map.hei;
            var grid = map.collisions;
            if (w <= 0 || h <= 0 || (long)w * h > 2000000 || grid.length < w * h || grid.bytes == 0)
                return null;
            var cells = System.Buffers.ArrayPool<int>.Shared.Rent(w * h);
            int terrain;
            try
            {
                Marshal.Copy(grid.bytes, cells, 0, w * h);
                terrain = Terrain(cells.AsSpan(0, w * h));
            }
            finally { System.Buffers.ArrayPool<int>.Shared.Return(cells); }

            var rooms = new List<string>();
            var exits = new List<string>();
            var objects = new List<string>();
            var enemies = new List<string>(mobs.Count);
            var roomList = map.rooms;
            var entities = level.entities;
            for (int i = 0, count = roomList.length; i < count; i++)
                if (roomList.getDyn(i) is dc.level.Room room)
                    rooms.Add(FormattableString.Invariant($"room {room.x},{room.y} {room.wid}x{room.hei} {room.name}"));
            for (int i = 0; i < entities.length; i++)
            {
                if (entities.getDyn(i) is not Interactive obj || obj.destroyed) continue;
                if (obj is Exit exit)
                    exits.Add(FormattableString.Invariant($"exit {exit.cx},{exit.cy} {exit.destLevel}"));
                else
                    objects.Add(FormattableString.Invariant($"object {obj.cx},{obj.cy} {obj.GetType().Name}"));
            }
            foreach (var mob in mobs)
                enemies.Add(FormattableString.Invariant($"mob {mob.cx},{mob.cy} {BuildMobStateTypeSignature(mob)} {mob.elite}"));

            var game = Game.Class.ME;
            var baseline = new WorldBaseline(w, h, terrain, Digest(rooms), Digest(exits), Digest(objects), Digest(enemies),
                game?.user?.bossRuneActivated ?? -1, InstalledDlc(), map.mobLifeTier, map.mobDmgTier,
                map.lootLevel, game?.infection?.infectionTier ?? -1);
#if DCMM_BETA
            if (Tools.TestHarness.Enabled)
                details = [.. rooms, .. exits, .. objects, .. enemies];
#endif
            return baseline;
        }
        catch (Exception ex)
        {
            Tools.HookGuard.Report("WorldConsistency.capture", ex);
            return null;
        }
    }

    internal string FirstDifference(WorldBaseline other)
    {
        if (Dlc != -1 && other.Dlc != -1 && Dlc != other.Dlc) return "dlc";
        if (BossCells != other.BossCells) return "bossCells";
        if (Width != other.Width || Height != other.Height) return "dimensions";
        if (Rooms != other.Rooms) return "rooms";
        if (Cells != other.Cells) return "terrain";
        if (Exits != other.Exits) return "exits";
        if (LifeTier != other.LifeTier || DamageTier != other.DamageTier) return "enemyScaling";
        if (LootLevel != other.LootLevel) return "lootLevel";
        if (Infection != other.Infection) return "infection";
        if (Enemies != other.Enemies) return "enemies";
        return Objects != other.Objects ? "objects" : "match";
    }

    // Profile-specific shops, altars and drops can legitimately differ.
    internal bool OnlyEnemiesAndObjectsDiffer(WorldBaseline host) =>
        Enemies != host.Enemies && (this with { Objects = host.Objects, Enemies = host.Enemies }) == host;
}

// One optional non-numeric row at the end of MOBREG. Older readers skip it.
// No gameplay data is accepted from the client, and a truncated roster cannot
// prove that an enemy is absent.
internal readonly record struct WorldStamp(int Sequence, int Count, WorldBaseline Baseline)
{
    internal const string Prefix = "~wc1:";
    internal string Encode()
    {
        var b = Baseline;
        return FormattableString.Invariant($"{Prefix}{Sequence}:{Count}:{b.Width}:{b.Height}:{b.Cells}:{b.Rooms}:{b.Exits}:{b.Objects}:{b.Enemies}:{b.BossCells}:{b.Dlc}:{b.LifeTier}:{b.DamageTier}:{b.LootLevel}:{b.Infection}");
    }

    internal static bool TryRead(string row, out WorldStamp stamp)
    {
        stamp = default;
        if (row.Length > 192 || !row.StartsWith(Prefix, StringComparison.Ordinal)) return false;
        var parts = row[Prefix.Length..].Split(':');
        Span<int> v = stackalloc int[15];
        if (parts.Length != v.Length) return false;
        for (int i = 0; i < v.Length; i++)
            if (!int.TryParse(parts[i], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out v[i])) return false;
        if (v[0] < 1 || v[1] is < 0 or > 8192 || v[2] <= 0 || v[3] <= 0 || (long)v[2] * v[3] > 2000000)
            return false;
        stamp = new(v[0], v[1], new(v[2], v[3], v[4], v[5], v[6], v[7], v[8], v[9], v[10], v[11], v[12], v[13], v[14]));
        return true;
    }

    internal bool Confirms(WorldStamp? previous) =>
        previous is { } last && last.Sequence + 1 == Sequence && last.Baseline == Baseline;

    internal bool Complete(IReadOnlyList<NetNode.MobRegistryEntry> entries, int generation)
    {
        if (generation <= 0 || Count != entries.Count) return false;
        var ids = new HashSet<int>();
        foreach (var e in entries)
            if (e.Generation != generation || e.NetId <= 0 || !ids.Add(e.NetId) ||
                !e.HasHealth || !double.IsFinite(e.X) || !double.IsFinite(e.Y) || string.IsNullOrWhiteSpace(e.Type))
                return false;
        return true;
    }
}
