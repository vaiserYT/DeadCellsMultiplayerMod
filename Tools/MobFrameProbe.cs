using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.Json;

namespace DeadCellsMultiplayerMod.Tools;

// TestHarness and mob hooks run on the game thread. Capture complete frame intervals,
// without retaining proxies, sampling vanilla updates or allocating per measurement.
internal static class MobFrameProbe
{
    internal enum Stage { Receive, Activation, Recovery, Dirty, Registry, Resync, Pre, Target, Fixed, Post, Total }

    private struct Sample
    {
        public long Ticks, Bytes;
        public int Calls;
    }

    [ThreadStatic] private static Sample[][]? samples;
    [ThreadStatic] private static int frame;
    [ThreadStatic] private static bool recording;

    internal static string Start(int frames)
    {
        if (frames is < 1 or > 3600)
            return "ERR expected 1..3600 frames";
        if (recording)
            return "ERR already recording";
        samples = new Sample[(int)Stage.Total + 1][];
        for (int i = 0; i < samples.Length; i++)
            samples[i] = new Sample[frames];
        frame = -1;
        recording = true;
        return "OK sampling";
    }

    internal static void NextFrame()
    {
        if (recording && ++frame == samples![0].Length)
            recording = false;
    }

    internal static Scope Measure(Stage stage) =>
        recording && frame >= 0 ? new Scope(stage) : default;

    internal readonly ref struct Scope
    {
        private readonly Stage stage;
        private readonly long start, bytes;

        internal Scope(Stage stage)
        {
            this.stage = stage;
            bytes = GC.GetAllocatedBytesForCurrentThread();
            start = Stopwatch.GetTimestamp();
        }

        public void Dispose()
        {
            if (start == 0) return;
            long ticks = Stopwatch.GetTimestamp() - start;
            long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
            ref var sample = ref samples![(int)stage][frame];
            sample.Ticks += ticks;
            sample.Bytes += allocated;
            sample.Calls++;
        }
    }

    internal static string Report()
    {
        if (samples == null) return "idle";
        if (recording) return "sampling";

        int frames = samples[0].Length;
        var stages = new Dictionary<string, object>();
        var sorted = new long[frames];
        var total = samples[(int)Stage.Total];
        Array.Clear(total);
        foreach (var stage in Enum.GetValues<Stage>())
        {
            long ticks = 0, bytes = 0, calls = 0;
            for (int i = 0; i < frames; i++)
            {
                var sample = samples[(int)stage][i];
                ticks += sorted[i] = sample.Ticks;
                bytes += sample.Bytes;
                calls += sample.Calls;
                if (stage == Stage.Total) continue;
                total[i].Ticks += sample.Ticks;
                total[i].Bytes += sample.Bytes;
                total[i].Calls += sample.Calls;
            }
            if (calls == 0) continue;
            Array.Sort(sorted);
            stages[stage.ToString()] = new
            {
                calls,
                bytesPerFrame = (double)bytes / frames,
                meanUs = ticks * 1e6 / Stopwatch.Frequency / frames,
                p95Us = sorted[(int)Math.Ceiling(.95 * frames) - 1] * 1e6 / Stopwatch.Frequency,
                p99Us = sorted[(int)Math.Ceiling(.99 * frames) - 1] * 1e6 / Stopwatch.Frequency,
                maxUs = sorted[^1] * 1e6 / Stopwatch.Frequency
            };
        }
        return JsonSerializer.Serialize(new { frames, stages });
    }
}
