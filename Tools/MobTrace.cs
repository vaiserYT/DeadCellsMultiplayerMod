using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace DeadCellsMultiplayerMod.Tools;

/// <summary>
/// Test harness: records one enemy's drawn position every rendered frame, to see exactly how a
/// knockback plays out on this screen (a smooth arc, or a push followed by a snap back).
/// </summary>
internal static class MobTrace
{
    private static dc.en.Mob? s_mob;
    private static long s_start;
    private static long s_end;
    private static readonly List<(double t, double x)> s_points = new();
    private static string s_report = "no trace yet";

    internal static string Start(dc.en.Mob mob, double seconds)
    {
        s_points.Clear();
        s_mob = mob;
        s_start = Stopwatch.GetTimestamp();
        s_end = s_start + (long)(seconds * Stopwatch.Frequency);
        return "OK tracing";
    }

    internal static string Report() => s_report;

    internal static void Frame()
    {
        var mob = s_mob;
        if (mob == null)
            return;
        try
        {
            var now = Stopwatch.GetTimestamp();
            var t = (now - s_start) * 1000.0 / Stopwatch.Frequency;
            if (!mob.destroyed && mob.spr != null)
                s_points.Add((t, mob.spr.x));
            if (now >= s_end || mob.destroyed)
            {
                s_mob = null;
                s_report = Build();
            }
        }
        catch (Exception ex)
        {
            s_mob = null;
            s_report = "ERR " + ex.Message;
        }
    }

    private static string Build()
    {
        if (s_points.Count < 2)
            return "OK frames=" + s_points.Count;

        double maxStep = 0;
        var reversals = 0;
        var lastSign = 0;
        for (var i = 1; i < s_points.Count; i++)
        {
            var step = s_points[i].x - s_points[i - 1].x;
            maxStep = Math.Max(maxStep, Math.Abs(step));
            if (Math.Abs(step) < 0.5)
                continue;
            var sign = Math.Sign(step);
            if (lastSign != 0 && sign != lastSign)
                reversals++;
            lastSign = sign;
        }

        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"OK frames={s_points.Count} maxStepPx={maxStep:0.0} reversals={reversals} net={s_points[^1].x - s_points[0].x:0.0} series=");
        double nextT = 0;
        foreach (var (t, x) in s_points)
        {
            if (t < nextT)
                continue;
            sb.Append(CultureInfo.InvariantCulture, $"{t:0}:{x - s_points[0].x:0} ");
            nextT = t + 33;
        }
        return sb.ToString().TrimEnd();
    }
}
