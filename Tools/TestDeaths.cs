#if DCMM_BETA
using dc.en;
using dc.tool.atk;
using System.Runtime.CompilerServices;

namespace DeadCellsMultiplayerMod.Tools;

// Opt-in game-thread probe. Observe the native counter, never grant credit ourselves.
internal static class TestDeaths
{
    private static readonly ConditionalWeakTable<Mob, HitInfo> Hits = new();
    private static readonly Queue<object> Events = new();
    private static bool _enabled, _armed;
    private static int _fallsShown, _fallsFiltered;
    private static long _captureAt;
    private sealed record HitInfo(string? Source, string? Carrier, bool Replay, long Time);
    internal record Death(dc.pr.Level Level, int Before, object Info, bool Visible, int Shown, int Filtered);

    internal static object Set(bool enabled)
    {
        _enabled = enabled;
        _armed = false;
        _captureAt = 0;
        _fallsShown = _fallsFiltered = 0;
        Hits.Clear();
        Events.Clear();
        return "OK";
    }

    internal static object Read() => new
    {
        enabled = _enabled, fallsShown = _fallsShown, fallsFiltered = _fallsFiltered, events = Events.ToArray()
    };

    internal static void FallEffect(bool filtered)
    {
        if (!_enabled) return;
        if (filtered) _fallsFiltered++;
        else _fallsShown++;
    }
    internal static object Arm()
    {
        _enabled = _armed = true;
        return "OK";
    }

    internal static void Tick()
    {
        if (_captureAt == 0 || Environment.TickCount64 < _captureAt) return;
        _captureAt = 0;
        TestShot.Request();
    }

    internal static void Hit(Mob mob, AttackData attack, bool replay)
    {
        if (!_enabled) return;
        try
        {
            Hits.AddOrUpdate(mob, new(attack.source?.GetType().Name, attack.carrier?.GetType().Name,
                replay, Environment.TickCount64));
        }
        catch (Exception e) { HookGuard.Report("deathprobe.hit", e); }
    }

    internal static Death? Before(Mob mob, int id, bool authorized, bool replay)
    {
        if (!_enabled) return null;
        try
        {
            Hits.TryGetValue(mob, out var hit);
            var level = mob._level;
            // The host can force isOnScreen for AI simulation near a distant peer.
            // Use the actual camera when deciding whether to take a picture.
            var view = level.viewport;
            var x = (mob.cx + mob.xr) * 24;
            var y = (mob.cy + mob.yr) * 24 - mob.hei * .5;
            var visible = Math.Abs(x - view.x) <= view.wid * .5 && Math.Abs(y - view.y) <= view.hei * .5;
            return new(level, level.game.data.killCount, new
            {
                id,
                type = mob.GetType().Name,
                mob.cx,
                mob.cy,
                authorized,
                replay,
                // Native Mob.markAsSuicided cooldown in v35.
                suicide = mob.cd.fastCheck.exists(668991488),
                trash = mob.isTrashMob(),
                heroHit = mob.lastHitHero != null,
                source = hit?.Source,
                carrier = hit?.Carrier,
                remoteHit = hit?.Replay,
                ms = hit == null ? -1 : Environment.TickCount64 - hit.Time
            }, visible, _fallsShown, _fallsFiltered);
        }
        catch (Exception e) { HookGuard.Report("deathprobe.before", e); return null; }
    }

    internal static void After(Death? death)
    {
        if (death == null) return;
        try
        {
            if (Events.Count >= 32) Events.Dequeue();
            Events.Enqueue(new
            {
                info = death.Info, visible = death.Visible, before = death.Before, after = death.Level.game.data.killCount,
                fall = _fallsShown > death.Shown ? "shown" : _fallsFiltered > death.Filtered ? "filtered" : "none"
            });
            if (_armed && death.Visible)
            {
                _armed = false;
                _captureAt = Environment.TickCount64 + 110;
            }
        }
        catch (Exception e) { HookGuard.Report("deathprobe.after", e); }
    }
}
#endif
