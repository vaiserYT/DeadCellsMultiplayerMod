using System.Globalization;

namespace CoopFixes;

internal static class CoopRules
{
    // Match native Elevator.fixedUpdate, which checks the rider's cell and feet.
    internal static bool Riding(int carX, int width, double carY, int heroX, double heroY) =>
        heroX >= carX - width * .5 && heroX < carX + width * .5 &&
        Math.Abs(heroY - carY) <= 2;

    internal static bool TryTrip(string action, int bottom, int top, bool multi, out int destination)
    {
        destination = -1;
        var parts = action.Split(':');
        return parts.Length == 3 && parts[0] == (multi ? "m" : "s") &&
            int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var end) &&
            end == bottom && top < bottom &&
            int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out destination) &&
            (destination == top || destination == bottom || (multi && destination > top && destination < bottom));
    }

    internal static bool CanStandUp(string? map, bool down, bool livingPartner, bool restarting) =>
        map == "Throne" && down && livingPartner && !restarting;

    internal static bool DeferPredictedFinale(string? map, int clientDamageDepth) =>
        map == "Throne" && clientDamageDepth > 0;

    // The normal launch path already loads the profile on a committed restart
    // and on Boss Rush entry. Do not reapply it during a live sublevel visit.
    internal static bool RestoreAtRestart(int pinned, int selected, bool sameSession,
        bool liveWorld, bool committedRestart, bool bossRush) =>
        pinned >= 0 && pinned == selected && sameSession && !liveWorld && !committedRestart && !bossRush;

    internal const int ReviewMs = 6000;

    internal static bool FocusGuest(bool hostAlive, bool guestAlive, bool damagedByGuest,
        bool followingGuest, double hostTiles, double guestTiles, bool review = false)
    {
        if (!guestAlive || !double.IsFinite(guestTiles) || guestTiles < 0 || guestTiles > 96) return false;
        if (!hostAlive || damagedByGuest || guestTiles + 2 < hostTiles) return true;
        if (hostTiles + 2 < guestTiles) return false;
        // Break a prolonged tie fairly, without turning a boss around mid-swing.
        return review ? !followingGuest : followingGuest;
    }

    internal static (double X, double Y) AimImpulse(double x, double y, double tx, double ty)
    {
        double amount = Math.Sqrt(x * x + y * y);
        double distance = Math.Sqrt(tx * tx + ty * ty);
        if (!double.IsFinite(distance) || distance < 0.001 || !double.IsFinite(amount)) return (x, y);
        return (amount * tx / distance, amount * ty / distance);
    }

    internal static bool ConfirmRune(bool host, int sender, bool defeatedHere, int seed, string action) =>
        !host && sender == 1 && defeatedHere && action == $"hom:{seed}";

    internal readonly record struct Passage(string From, string To, int Id, string? Door, int? Clue);

    internal static bool Paired(IReadOnlyCollection<Passage> links)
    {
        if (links.Count == 0) return false;
        foreach (var group in links.GroupBy(link => link.Id))
        {
            if (group.Key < 0 || group.Count() != 2) return false;
            var a = group.First();
            var b = group.Last();
            if (string.IsNullOrEmpty(a.From) || string.IsNullOrEmpty(a.To) ||
                a.From == a.To || a.From != b.To || a.To != b.From) return false;
        }
        return true;
    }

    internal sealed record GuestProfile(int Slot, string? Skin, string? Head, string[] Achievements)
    {
        private static bool ValidId(string? value) =>
            value is { Length: > 0 and <= 128 } && !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);

        internal static GuestProfile Read(byte[] data, int slot)
        {
            var profile = System.Text.Json.JsonSerializer.Deserialize<GuestProfile>(data);
            if (slot < 0 || profile?.Slot != slot || profile.Achievements is not { Length: <= 512 } ||
                profile.Achievements.Any(id => !ValidId(id)) ||
                (profile.Skin != null && !ValidId(profile.Skin)) || (profile.Head != null && !ValidId(profile.Head)))
                throw new InvalidDataException("Invalid guest profile for this slot");
            return profile;
        }

        internal GuestProfile Merge(string? skin, string? head, IEnumerable<string> earned) =>
            new(Slot, ValidId(skin) ? skin : Skin, ValidId(head) ? head : Head,
                Achievements.Concat(earned.Where(ValidId)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray());
    }

    internal sealed record Purchases(int Slot, string[] Items)
    {
        public static HashSet<string> Read(byte[] data, int slot)
        {
            var record = System.Text.Json.JsonSerializer.Deserialize<Purchases>(data);
            if (record?.Slot != slot || slot < 0 || record.Items is not { Length: <= 4096 } ||
                record.Items.Any(id => string.IsNullOrWhiteSpace(id) || id.Length > 128))
                throw new InvalidDataException("Invalid guest purchases for this slot");
            return new(record.Items, StringComparer.Ordinal);
        }
    }
}
