using System.Text.Json;
using DeadCellsMultiplayerMod;

public sealed partial class NetNode
{
    private readonly PendingQueue<TeamMessage> _teamInbox = new(96);
    internal bool ReadTeam(out List<TeamMessage> frames) => TryConsumePending(_teamInbox, out frames);

    internal void SendTeam(TeamMessage frame)
    {
        if (ID > 0 && HasAnyConnection()) SendRaw((frame with { From = ID }).Encode());
    }

    private string? ReceiveTeam(string line, int? sender)
    {
        var frame = TeamMessage.Decode(line, sender);
        if (frame == null || frame.From == ID) return null;
        if (frame.To == 0 || frame.To == ID)
            lock (_sync) _teamInbox.AddBounded(frame, 96);
        return sender.HasValue && frame.To != ID ? frame.Encode() + "\n" : null;
    }
}

namespace DeadCellsMultiplayerMod
{
    internal sealed record DropItemData(string Id, bool Skill, int Level, int Ammo, string[] Affixes, string[] Inactive)
    {
        private static bool Key(string? value) => value is { Length: > 0 and <= 80 } &&
            value.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

        internal bool SameAs(DropItemData other) =>
            Id == other.Id && Level == other.Level && Ammo == other.Ammo && Skill == other.Skill &&
            Affixes.SequenceEqual(other.Affixes) && Inactive.SequenceEqual(other.Inactive);

        internal bool Valid => Key(Id) && Level is >= 0 and <= 100 && Ammo is >= -1 and <= 10000 &&
            Affixes is { Length: <= 32 } && Inactive is { Length: <= 32 } &&
            Affixes.All(Key) && Inactive.All(Key);
    }

    // Only bounded primitive data goes over the wire. Native item objects
    // are constructed locally from the recipient's own CDB.
    internal sealed record TeamMessage(string Op, Guid Token, int From, int To, string Room,
        int Seed, int X, int Y, DropItemData? Item = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        FusionPacket? Fusion = null)
    {
        internal string Encode() => "TEAM|" + Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(this));

        internal static TeamMessage? Decode(string line, int? sender)
        {
            if (line.Length > 8192 || !line.StartsWith("TEAM|", StringComparison.Ordinal)) return null;
            try
            {
                var m = JsonSerializer.Deserialize<TeamMessage>(Convert.FromBase64String(line[5..]));
                if (m == null || m.Token == Guid.Empty || m.Room is not { Length: > 0 and <= 160 } ||
                    m.X is < 0 or > 10000 || m.Y is < 0 or > 10000 ||
                    (sender ?? m.From) <= 0 || m.To < 0) return null;
                bool ok = m.Fusion != null ? m.Item == null && m.Fusion.Valid(m.Op, m.To) : m.Op switch
                {
                    "ping" or "sync" => m.To == 0 && m.Item == null,
                    "drop" => m.To == 0 && m.Item?.Valid == true,
                    "gone" => m.To == 0 && m.Item == null,
                    "claim" or "grant" or "deny" or "release" or "taken" => m.To > 0 && m.Item == null,
                    _ => false
                };
                return ok ? m with { From = sender ?? m.From } : null;
            }
            catch (Exception e) when (e is JsonException or FormatException) { return null; }
        }
    }
}
