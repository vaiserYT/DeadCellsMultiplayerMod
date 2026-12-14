public sealed partial class NetNode
{
    // Full snapshots, including an idle heartbeat. Late packets cannot rewind a combo.
    internal readonly record struct HeroPose(long Sequence, string Level, int Branch, string Group, int Frame, int Dir, string Glow = "")
    {
        internal string Line(int id) => $"POSE|{id}|{Sequence}|{Level}|{Branch}|{Group}|{Frame}|{Dir}|{Glow}";

        private static bool ValidName(string s) =>
            s.Length is > 0 and <= 128 && !string.IsNullOrWhiteSpace(s) && !s.Contains('|') && !s.Any(char.IsControl);

        internal bool Valid => Sequence > 0 && Branch >= 0 && Frame is >= 0 and < 4096 &&
            Dir is -1 or 1 && ValidName(Level) && ValidName(Group) && (Glow.Length == 0 || WeaponGlow.TryRead(Glow, out _));

        internal static bool TryRead(string line, out int owner, out HeroPose pose)
        {
            owner = 0;
            pose = default;
            if (line.Length > 410) return false;
            var p = line.Split('|');
            if (p.Length != 9 || !int.TryParse(p[1], out owner) || owner <= 0 ||
                !long.TryParse(p[2], out var seq) || !int.TryParse(p[4], out var branch) ||
                !int.TryParse(p[6], out var frame) || !int.TryParse(p[7], out var dir)) return false;
            pose = new(seq, p[3], branch, p[5], frame, dir, p[8]);
            return pose.Valid;
        }
    }

    internal readonly record struct WeaponGlow(int Inner, int? Outer, int? Power, int? Key = null)
    {
        internal string Encode() => $"{Inner},{Outer},{Power},{Key}";

        internal static bool TryRead(string raw, out WeaponGlow glow)
        {
            glow = default;
            var p = raw.Split(',');
            int outer = 0, power = 0, key = 0;
            if (p.Length != 4 || (p[3].Length > 0 && !int.TryParse(p[3], out key)) || !int.TryParse(p[0], out var inner) ||
                (p[1].Length > 0 && !int.TryParse(p[1], out outer)) ||
                (p[2].Length > 0 && (!int.TryParse(p[2], out power) || power is < 0 or > 100000))) return false;
            glow = new(inner, p[1].Length == 0 ? null : outer, p[2].Length == 0 ? null : power, p[3].Length == 0 ? null : key);
            return true;
        }
    }

    internal sealed class RemoteLoadout
    {
        private readonly RemoteWeaponSnapshot?[] _slots = new RemoteWeaponSnapshot?[2];
        private int _dirty;

        // New weapons (including StartSword) legitimately have permanentId == -1.
        internal static bool Valid(string? kind, int slot, int permanentId) =>
            slot is 0 or 1 && permanentId >= -1 && !string.IsNullOrWhiteSpace(kind) && kind.Length <= 160;

        internal void Store(RemoteWeaponSnapshot weapon)
        {
            _slots[weapon.Slot] = weapon;
            _dirty |= 1 << weapon.Slot;
        }

        internal void Replay() => _dirty = 3;

        internal void Drain(List<RemoteWeaponSnapshot> output)
        {
            if (_dirty == 0) return;
            for (int slot = 0; slot < 2; slot++)
                if ((_dirty & (1 << slot)) != 0 && _slots[slot] is { } weapon)
                    output.Add(weapon);
            _dirty = 0;
        }
    }

    internal void SendHeroPose(HeroPose pose)
    {
        if (ID > 0 && HasAnyConnection() && pose.Valid) SendRaw(pose.Line(ID));
    }

    internal bool TryGetHeroPose(int owner, out HeroPose pose)
    {
        lock (_sync)
        {
            if (_remotes.TryGetValue(owner, out var state) && state.HasPosition && state.Pose is { } latest)
            {
                pose = latest;
                return true;
            }
        }
        pose = default;
        return false;
    }

    internal void ReplayEquipment(int owner)
    {
        lock (_sync)
            if (_remotes.TryGetValue(owner, out var state))
                state.Loadout.Replay();
    }
}
