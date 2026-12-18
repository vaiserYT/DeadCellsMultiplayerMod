using System.Globalization;
using System.Text;

namespace DeadCellsMultiplayerMod.Tools;

/// <summary>
/// Makes a local LAN link behave like a connection between two players over Steam.
/// </summary>
/// <remarks>
/// Two copies of the game on one PC talk over loopback TCP: no delay, no loss, nothing arrives
/// out of order and no packet is too big. Almost every sync bug this mod has had needs one of
/// those to show, which is why "works locally" has told so little about "works online".
///
/// Restricted to beta test harness processes with an explicit DCCM_NET_SIM value, e.g.
///     DCCM_NET_SIM=delay=120,jitter=40,loss=3
/// (one-way delay and jitter in milliseconds, loss in percent). It then treats every received
/// line the way the Steam transport would have carried it:
///   * lines the mod sends on Steam's UNRELIABLE channel (the same test the real send path uses)
///     are delayed independently, so they can overtake each other and reliable lines, and are
///     dropped at the loss rate - or always, if they exceed what Steam accepts unreliably;
///   * every other line is RELIABLE: never lost and never reordered, but a "lost" one costs a
///     retransmission delay that holds up everything queued behind it.
/// It simulates conditions, not Steam itself: lobby creation, P2P session setup and the Steam
/// worker process are not exercised by this and still need two real accounts.
/// </remarks>
internal static class NetConditionSimulator
{
    internal const string EnvVar = "DCCM_NET_SIM";

    /// <summary>Steam rejects an unreliable P2P send above this many bytes.</summary>
    private const int SteamUnreliableHardLimitBytes = 1200;

    internal static readonly bool Enabled;
    private static readonly int s_delayMs;
    private static readonly int s_jitterMs;
    private static readonly double s_lossRate;
    private static readonly int s_riftShift;

    static NetConditionSimulator()
    {
        try
        {
            if (BuildInfo.Channel != "beta" || !TestHarness.Enabled) return;
            var raw = Environment.GetEnvironmentVariable(EnvVar);
            if (string.IsNullOrWhiteSpace(raw))
                return;

            foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var eq = part.IndexOf('=');
                if (eq <= 0)
                    continue;

                var key = part[..eq].Trim().ToLowerInvariant();
                if (!double.TryParse(part[(eq + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                    continue;

                switch (key)
                {
                    case "riftshift" when TestHarness.Enabled && BuildInfo.Channel == "beta":
                        s_riftShift = (int)Math.Clamp(value, -100, 100);
                        break;
                    case "delay": s_delayMs = (int)Math.Clamp(value, 0, 2000); break;
                    case "jitter": s_jitterMs = (int)Math.Clamp(value, 0, 1000); break;
                    case "loss": s_lossRate = Math.Clamp(value, 0, 50) / 100.0; break;
                }
            }

            Enabled = s_riftShift != 0 || s_delayMs > 0 || s_jitterMs > 0 || s_lossRate > 0;
        }
        catch
        {
            Enabled = false;
        }
    }

    internal static string Describe()
    {
        return string.Create(
            CultureInfo.InvariantCulture,
            $"one-way delay {s_delayMs} ms, jitter +/-{s_jitterMs} ms, loss {s_lossRate * 100:0.#}% (round trip about {2 * s_delayMs} ms)");
    }

    // Reproduce different procedural placement without moving live game entities.
    internal static string ShiftRift(string line, int offset)
    {
        if (!line.StartsWith("INTERFIX|", StringComparison.Ordinal) &&
            !line.StartsWith("EXITREADY|", StringComparison.Ordinal) &&
            !line.StartsWith("EXITCOMMIT|", StringComparison.Ordinal)) return line;
        var fields = line.Split('|');
        var index = fields switch
        {
            ["INTERFIX", _, "btn", _, _, "secret", _] => 3,
            ["EXITREADY", _, _, _, _, _, _, _, _, "Challenge"] => 2,
            ["EXITCOMMIT", _, _, _, _, "Challenge"] => 2,
            _ => -1
        };
        if (index < 0 || !int.TryParse(fields[index], CultureInfo.InvariantCulture, out var x)) return line;
        fields[index] = (x + offset).ToString(CultureInfo.InvariantCulture);
        return string.Join('|', fields);
    }

    /// <summary>One direction of one connection.</summary>
    internal sealed class Link
    {
        private readonly object _gate = new();
        private readonly Queue<(long Release, string Line)> _reliable = new();
        private readonly PriorityQueue<string, long> _unreliable = new();
        private readonly Random _rng = new();
        private readonly string _name;
        private readonly int _riftShift;
        private long _lastReliableRelease;

        private long _reliableDelivered;
        private long _unreliableDelivered;
        private long _unreliableDropped;
        private long _unreliableOversized;
        private long _retransmits;
        private long _maxReliableHeldMs;
        private long _nextStatsTickMs;

        internal Link(string name, bool hostReceiver = false)
        {
            _name = name;
            // A change replayed back to its sender must land on the original cell.
            _riftShift = hostReceiver ? s_riftShift : -s_riftShift;
            _nextStatsTickMs = Environment.TickCount64 + 10_000;
        }

        private long SampleDelay()
        {
            var jitter = s_jitterMs <= 0 ? 0 : _rng.Next(-s_jitterMs, s_jitterMs + 1);
            return Math.Max(0, s_delayMs + jitter);
        }

        internal void Enqueue(string line)
        {
            if (_riftShift != 0)
            {
                var shifted = ShiftRift(line, _riftShift);
                if (shifted != line && !line.StartsWith("EXITREADY|", StringComparison.Ordinal))
                    Serilog.Log.Information("[NetSim] simulated shifted rift {Line}", shifted);
                line = shifted;
            }
            var now = Environment.TickCount64;
            var bytes = Encoding.UTF8.GetByteCount(line) + 1;

            lock (_gate)
            {
                if (NetNode.ShouldSendSteamUnreliable(line, bytes))
                {
                    if (bytes > SteamUnreliableHardLimitBytes)
                    {
                        // Steam would have refused this send outright.
                        _unreliableOversized++;
                        return;
                    }

                    if (_rng.NextDouble() < s_lossRate)
                    {
                        _unreliableDropped++;
                        return;
                    }

                    _unreliable.Enqueue(line, now + SampleDelay());
                    return;
                }

                var release = now + SampleDelay();
                if (_rng.NextDouble() < s_lossRate)
                {
                    // Lost on the wire and sent again: one more round trip, plus the timeout.
                    release += 2L * s_delayMs + 100;
                    _retransmits++;
                }

                // Reliable delivery is ordered: nothing may arrive before what was sent ahead of it.
                if (release < _lastReliableRelease)
                    release = _lastReliableRelease;
                _lastReliableRelease = release;
                _maxReliableHeldMs = Math.Max(_maxReliableHeldMs, release - now);
                _reliable.Enqueue((release, line));
            }
        }

        internal async Task PumpAsync(Func<string, ValueTask> deliver, CancellationToken ct)
        {
            var due = new List<string>();
            while (!ct.IsCancellationRequested)
            {
                due.Clear();
                var now = Environment.TickCount64;
                lock (_gate)
                {
                    while (true)
                    {
                        var reliableDue = _reliable.Count > 0 && _reliable.Peek().Release <= now;
                        var unreliableDue = _unreliable.TryPeek(out _, out var unreliableRelease) && unreliableRelease <= now;
                        if (!reliableDue && !unreliableDue)
                            break;

                        if (reliableDue && (!unreliableDue || _reliable.Peek().Release <= unreliableRelease))
                        {
                            due.Add(_reliable.Dequeue().Line);
                            _reliableDelivered++;
                        }
                        else
                        {
                            due.Add(_unreliable.Dequeue());
                            _unreliableDelivered++;
                        }
                    }
                }

                for (var i = 0; i < due.Count; i++)
                    await deliver(due[i]).ConfigureAwait(false);

                ReportStats(now);
                await Task.Delay(4, ct).ConfigureAwait(false);
            }
        }

        private void ReportStats(long now)
        {
            if (now < _nextStatsTickMs)
                return;
            _nextStatsTickMs = now + 10_000;

            long reliable, unreliable, dropped, oversized, retransmits, held;
            lock (_gate)
            {
                reliable = _reliableDelivered; _reliableDelivered = 0;
                unreliable = _unreliableDelivered; _unreliableDelivered = 0;
                dropped = _unreliableDropped; _unreliableDropped = 0;
                oversized = _unreliableOversized; _unreliableOversized = 0;
                retransmits = _retransmits; _retransmits = 0;
                held = _maxReliableHeldMs; _maxReliableHeldMs = 0;
            }

            Serilog.Log.Information(
                "[NetSim] {Link} last 10s: reliable={Reliable} (retransmitted={Retransmits}, longest held {Held} ms) unreliable delivered={Unreliable} dropped={Dropped} refusedAsTooLarge={Oversized}",
                _name,
                reliable,
                retransmits,
                held,
                unreliable,
                dropped,
                oversized);
        }
    }
}
