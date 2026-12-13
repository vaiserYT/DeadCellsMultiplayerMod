using System;
using System.Collections.Generic;
using System.Globalization;

namespace DeadCellsMultiplayerMod.PortableCore;

/// <summary>Encodes the wire representation only when an animation actually changes.</summary>
internal sealed class MobAnimationPayloadCache
{
    private const int Capacity = 1024;
    private readonly Dictionary<(string Group, bool Reverse, double Speed), string> entries = new();

    internal string Encode(string group, bool reverse, double speed)
    {
        double rounded = Math.Round(speed, 3);
        var key = (group, reverse, rounded);
        lock (entries)
        {
            if (entries.TryGetValue(key, out string? value))
                return value;

            string escaped;
            try { escaped = Uri.EscapeDataString(group); }
            catch (UriFormatException) { escaped = group; }
            value = string.Create(CultureInfo.InvariantCulture, $"{escaped}~{(reverse ? 1 : 0)}~{rounded:R}");
            if (entries.Count >= Capacity)
                entries.Clear();
            entries[key] = value;
            return value;
        }
    }
}
