namespace DeadCellsMultiplayerMod;

// Four slots in each offer: primary, secondary, left and right skill.
// Indices 0..3 belong to the proposer, 4..7 to their partner. -1 is empty.
internal sealed record FusionPlan(bool Swap, int[] Slots)
{
    internal bool Same(FusionPlan? other) => other != null && Swap == other.Swap && Slots.SequenceEqual(other.Slots);
    internal bool Valid => Slots is { Length: 4 } &&
        Slots.Select((v, i) => v == -1 || (v is >= 0 and < 8 && v % 4 / 2 == i / 2)).All(ok => ok) &&
        Slots[0] >= 0 && (Slots[2] >= 0 || Slots[3] < 0) &&
        Slots.Where(v => v >= 0).Distinct().Count() == Slots.Count(v => v >= 0);

    internal bool Available(DropItemData?[] pool) => Valid &&
        Slots.All(i => i < 0 || i < pool.Length && pool[i] != null);

    internal static FusionPlan Default(DropItemData?[] pool)
    {
        var result = new[] { -1, -1, -1, -1 };
        foreach (int start in new[] { 0, 2 })
        {
            int pos = start;
            foreach (int offset in new[] { 0, 4, 1, 5 })
                if (pool[start + offset] != null && pos < start + 2) result[pos++] = start + offset;
        }
        return new(false, result);
    }

    internal FusionPlan Cycle(int row, int direction, DropItemData?[] pool)
    {
        if (row == 4) return this with { Swap = !Swap };
        var options = new[] { 0, 1, 4, 5 }.Select(i => i + row / 2 * 2).Where(i => pool[i] != null).Append(-1).ToArray();
        int index = Array.IndexOf(options, Slots[row]);
        for (int step = 1; step < options.Length; step++)
        {
            int next = options[(index + direction * step + options.Length) % options.Length];
            var slots = (int[])Slots.Clone();
            int other = Array.IndexOf(slots, next);
            if (next >= 0 && other >= 0) slots[other] = slots[row];
            slots[row] = next;
            var candidate = this with { Slots = slots };
            if (candidate.Available(pool)) return candidate;
        }
        return this;
    }

    internal static int SplitLife(int current, int total, int personalMax) =>
        Math.Clamp((int)Math.Ceiling((double)current * personalMax / Math.Max(1, total)), 1, personalMax);
}

internal sealed record FusionPacket(DropItemData?[]? Gear = null, FusionPlan? Plan = null,
    int Hp = 0, int Max = 0, int Buttons = 0, bool Ready = false, int Color = 0)
{
    internal bool Valid(string op, int target)
    {
        if (target <= 0 || Buttons is < 0 or > 15 || Color is < 0 or > 0xffffff ||
            Max is < 0 or > 10000000 || Hp < 0 || Hp > Max) return false;
        if (op is "offer" or "accept")
            return Gear is { Length: 4 } && Gear.Select((g, i) => g == null || g.Valid && g.Skill == (i >= 2)).All(v => v)
                && Plan == null;
        return Gear == null && (op switch
        {
            "build" => Plan?.Valid == true,
            "bond" => Plan == null && Hp > 0,
            "split" or "perish" => Plan == null,
            _ => false
        });
    }
}
