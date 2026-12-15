using System.Collections.Concurrent;
using System.Diagnostics;

namespace DeadCellsMultiplayerMod.Tools;

/// <summary>
/// Reporting for co-op logic that fails inside a game hook.
/// </summary>
/// <remarks>
/// A hook is called from the Hashlink main loop. Anything the mod lets escape from one is an
/// uncaught native exception and the game closes with "Fatal Error" - which is how a problem with
/// one enemy type or one weapon turned into a crash for the whole run. Vanilla's own exceptions
/// must keep propagating untouched, so callers wrap only the mod's work around <c>orig</c>, never
/// <c>orig</c> itself, and hand what they caught to <see cref="Report"/>.
/// </remarks>
internal static class HookGuard
{
    private const double LogCooldownSeconds = 5.0;
    private static readonly long LogCooldownTicks = (long)(Stopwatch.Frequency * LogCooldownSeconds);
    private static readonly ConcurrentDictionary<string, long> LastLogTicksBySite = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, int> SuppressedBySite = new(StringComparer.Ordinal);

    /// <summary>Logs a contained hook failure, rate-limited per site so a per-frame fault cannot flood the log.</summary>
    internal static void Report(string site, Exception ex)
    {
        try
        {
            var now = Stopwatch.GetTimestamp();
            if (LastLogTicksBySite.TryGetValue(site, out var last) && now - last < LogCooldownTicks)
            {
                SuppressedBySite.AddOrUpdate(site, 1, static (_, count) => count + 1);
                return;
            }

            LastLogTicksBySite[site] = now;
            SuppressedBySite.TryRemove(site, out var suppressed);
            ModEntry.Instance?.Logger.Warning(
                ex,
                "[NetMod][HookGuard] contained failure in {Site} (repeats suppressed since last report: {Suppressed})",
                site,
                suppressed);
        }
        catch
        {
            // Reporting must never become the thing that crashes the hook.
        }
    }
}
