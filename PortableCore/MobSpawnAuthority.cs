namespace DeadCellsMultiplayerMod.PortableCore;

internal static class MobSpawnAuthority
{
    public static bool MaySpawnMalaiseLocally(bool connected, bool isHost, bool hostAbsent) =>
        !connected || isHost || hostAbsent;

    public static string RequireKind(string? typeSignature)
    {
        var separator = typeSignature?.IndexOf('|') ?? -1;
        if (separator <= 0)
            throw new ArgumentException("A template mob requires a host kind|class signature.", nameof(typeSignature));
        var kind = typeSignature![..separator].Trim();
        if (kind.Length == 0)
            throw new ArgumentException("The host mob kind is missing.", nameof(typeSignature));
        return kind;
    }
}
