using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;

namespace DeadCellsMultiplayerMod.Tools;

/// <summary>
/// Test harness: measures what "smooth" means to a player, frame by frame.
/// </summary>
/// <remarks>
/// <c>perf start N</c> samples every rendered frame for N seconds; <c>perf report</c> prints
/// frame pacing (median / p95 / p99 / max frame time, frames over 33 and 50 ms) and, for this
/// hero (the baseline), the other player and the enemies near this hero, how their drawn sprites
/// move in real time: how often the position changes while the thing is moving (the game ticks
/// at 60 Hz, ~16.7 ms), gaps over 40 ms without a change (a visible stutter), jumps far above
/// the normal step (snaps) and direction flips (jitter). One branch per frame when idle.
/// </remarks>
internal static class SmoothnessProbe
{
    private const int MaxTrackedMobs = 8;
    private const double MobRadiusPx = 24 * 30;

    private sealed class Track
    {
        public readonly List<(double t, double x, double y)> Points = new();
    }

    private readonly record struct Stats(
        int Updates, double MedianIntervalMs, int Gaps40, int Gaps70, double MaxGapMs,
        int Snaps, int Flips, double MedianStepPx, double MaxStepPx = 0);

    private static bool s_active;
    private static long s_startTimestamp;
    private static long s_endTimestamp;
    private static long s_lastFrameTimestamp;
    private static readonly List<double> s_frameMs = new();
    private static readonly Track s_local = new();
    private static readonly Track s_remote = new();
    private static ConditionalWeakTable<dc.Entity, Track> s_mobTracks = new();
    private static readonly List<Track> s_mobTrackList = new();
    private static string s_lastReport = "no report yet";
    private static int s_heroTicks;

    /// <summary>Counts hero (game logic) updates while sampling.</summary>
    internal static void HeroTick()
    {
        if (s_active)
            s_heroTicks++;
    }

    internal static string Start(double seconds)
    {
        s_frameMs.Clear();
        s_local.Points.Clear();
        s_remote.Points.Clear();
        s_mobTracks = new ConditionalWeakTable<dc.Entity, Track>();
        s_mobTrackList.Clear();
        s_lastFrameTimestamp = 0;
        s_heroTicks = 0;
        s_startTimestamp = Stopwatch.GetTimestamp();
        s_endTimestamp = s_startTimestamp + (long)(seconds * Stopwatch.Frequency);
        s_active = true;
        s_lastReport = "sampling";
        return $"OK sampling {seconds:0.#} s";
    }

    internal static string Report() => s_lastReport;

    internal static void Frame()
    {
        if (!s_active)
            return;

        try
        {
            var now = Stopwatch.GetTimestamp();
            if (s_lastFrameTimestamp != 0)
                s_frameMs.Add((now - s_lastFrameTimestamp) * 1000.0 / Stopwatch.Frequency);
            s_lastFrameTimestamp = now;
            var t = (now - s_startTimestamp) * 1000.0 / Stopwatch.Frequency;

            var hero = ModEntry.me;
            try
            {
                if (hero?.spr != null)
                    s_local.Points.Add((t, hero.spr.x, hero.spr.y));
            }
            catch
            {
            }

            SampleRemote(t);
            SampleMobs(t, hero);

            if (now >= s_endTimestamp)
            {
                s_active = false;
                s_lastReport = BuildReport();
                Serilog.Log.Information("[Perf][Smoothness] {Report}", s_lastReport.Replace('\n', ' '));
            }
        }
        catch (Exception ex)
        {
            s_active = false;
            s_lastReport = "ERR " + ex.Message;
        }
    }

    private static void SampleRemote(double t)
    {
        var clients = ModEntry.clients;
        for (var i = 0; i < clients.Length; i++)
        {
            var remote = clients[i];
            if (remote == null)
                continue;
            try
            {
                if (remote.destroyed || remote.spr == null)
                    continue;
                s_remote.Points.Add((t, remote.spr.x, remote.spr.y));
                return;
            }
            catch
            {
            }
        }
    }

    private static void SampleMobs(double t, dc.en.Hero? hero)
    {
        if (hero == null)
            return;

        double hx, hy;
        try { hx = hero.spr.x; hy = hero.spr.y; } catch { return; }

        foreach (var mob in LevelEntityScan.OfType<dc.en.Mob>(hero._level))
        {
            try
            {
                if (mob.destroyed || mob.spr == null || mob.life <= 0)
                    continue;
                var x = mob.spr.x;
                var y = mob.spr.y;
                if (System.Math.Abs(x - hx) > MobRadiusPx || System.Math.Abs(y - hy) > MobRadiusPx)
                    continue;

                if (!s_mobTracks.TryGetValue(mob, out var track))
                {
                    if (s_mobTrackList.Count >= MaxTrackedMobs)
                        continue;
                    track = new Track();
                    s_mobTracks.Add(mob, track);
                    s_mobTrackList.Add(track);
                }
                track.Points.Add((t, x, y));
            }
            catch
            {
            }
        }
    }

    private static string BuildReport()
    {
        var sb = new StringBuilder();
        var frames = s_frameMs.ToArray();
        Array.Sort(frames);
        sb.Append("frames=").Append(frames.Length);
        if (frames.Length > 0)
        {
            sb.Append(" frameMs p50=").Append(F(Pct(frames, 0.50)))
              .Append(" p95=").Append(F(Pct(frames, 0.95)))
              .Append(" p99=").Append(F(Pct(frames, 0.99)))
              .Append(" max=").Append(F(frames[^1]))
              .Append(" over33=").Append(frames.Count(v => v > 33.4))
              .Append(" over50=").Append(frames.Count(v => v > 50));
        }
        var seconds = (s_endTimestamp - s_startTimestamp) / (double)Stopwatch.Frequency;
        sb.Append(" heroTicksPerSec=").Append(F(s_heroTicks / seconds))
          .Append(" framesPerSec=").Append(F(frames.Length / seconds));
        sb.Append('\n');
        sb.Append("self   ").Append(Describe(Analyse(s_local))).Append('\n');
        sb.Append("remote ").Append(Describe(Analyse(s_remote))).Append('\n');
        try { sb.Append("buffer ").Append(ModEntry._net?.DescribeRemoteMotion() ?? "no net").Append('\n'); } catch { }

        var mobs = s_mobTrackList.Select(Analyse).Where(s => s.Updates > 0).ToList();
        var combined = new Stats(
            mobs.Sum(s => s.Updates),
            mobs.Count > 0 ? Median(mobs.Select(s => s.MedianIntervalMs)) : 0,
            mobs.Sum(s => s.Gaps40),
            mobs.Sum(s => s.Gaps70),
            mobs.Count > 0 ? mobs.Max(s => s.MaxGapMs) : 0,
            mobs.Sum(s => s.Snaps),
            mobs.Sum(s => s.Flips),
            mobs.Count > 0 ? Median(mobs.Select(s => s.MedianStepPx)) : 0,
            mobs.Count > 0 ? mobs.Max(s => s.MaxStepPx) : 0);
        sb.Append("mobs   tracked=").Append(s_mobTrackList.Count).Append(" moving=").Append(mobs.Count).Append(' ')
          .Append(Describe(combined));
        return sb.ToString();
    }

    private static string Describe(Stats s) =>
        $"updates={s.Updates} medianUpdateMs={F(s.MedianIntervalMs)} gapsOver40ms={s.Gaps40} gapsOver70ms={s.Gaps70} " +
        $"maxGapMs={F(s.MaxGapMs)} snaps={s.Snaps} flips={s.Flips} medianStepPx={F(s.MedianStepPx)} maxStepPx={F(s.MaxStepPx)}";

    private static Stats Analyse(Track track)
    {
        var p = track.Points;
        if (p.Count < 12)
            return default;

        // Moving = travelled more than 3 px within the surrounding 150 ms, so a stall inside a
        // walk counts and standing still does not.
        bool IsMoving(int i)
        {
            int a = i, b = i;
            while (a > 0 && p[i].t - p[a - 1].t <= 75) a--;
            while (b < p.Count - 1 && p[b + 1].t - p[i].t <= 75) b++;
            return System.Math.Abs(p[b].x - p[a].x) + System.Math.Abs(p[b].y - p[a].y) > 3.0;
        }

        // Position changes while moving.
        var changes = new List<(double t, double dx, double step)>();
        for (var i = 1; i < p.Count; i++)
        {
            var dx = p[i].x - p[i - 1].x;
            var dy = p[i].y - p[i - 1].y;
            var step = System.Math.Sqrt(dx * dx + dy * dy);
            if (step > 0.001 && IsMoving(i))
                changes.Add((p[i].t, dx, step));
        }
        if (changes.Count < 4)
            return default;

        var intervals = new List<double>();
        var steps = new List<double>();
        int gaps40 = 0, gaps70 = 0, snaps = 0, flips = 0;
        double maxGap = 0;
        for (var i = 1; i < changes.Count; i++)
        {
            var gap = changes[i].t - changes[i - 1].t;
            if (gap > 400)
                continue; // separate movement bursts, not a stall
            intervals.Add(gap);
            steps.Add(changes[i].step);
            if (gap > 40) gaps40++;
            if (gap > 70) gaps70++;
            maxGap = System.Math.Max(maxGap, gap);
        }

        var medianStep = steps.Count > 0 ? Median(steps) : 0;
        var snapLimit = System.Math.Max(12.0, medianStep * 4.0);
        var lastSign = 0;
        foreach (var c in changes)
        {
            if (c.step > 48.0) { lastSign = 0; continue; } // teleport / respawn
            if (c.step > snapLimit) snaps++;
            var sign = c.dx > 0.3 ? 1 : c.dx < -0.3 ? -1 : 0;
            if (sign == 0) continue;
            if (lastSign != 0 && sign != lastSign) flips++;
            lastSign = sign;
        }

        return new Stats(changes.Count, intervals.Count > 0 ? Median(intervals) : 0, gaps40, gaps70, maxGap,
            snaps, flips, medianStep, changes.Max(c => c.step));
    }

    private static double Median(IEnumerable<double> values)
    {
        var a = values.OrderBy(v => v).ToArray();
        return a.Length == 0 ? 0 : a[a.Length / 2];
    }

    private static double Pct(double[] sorted, double q) =>
        sorted[System.Math.Min(sorted.Length - 1, (int)System.Math.Floor(q * (sorted.Length - 1)))];

    private static string F(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);
}
