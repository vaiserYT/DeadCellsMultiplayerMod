using dc;
using dc.en;
using dc.en.ltrap;
using dc.pr;
using HaxeProxy.Runtime;
using Math = System.Math;

namespace DeadCellsMultiplayerMod.Interaction;

/// <summary>
/// Level traps: crumbling and flipping platforms, lever platforms, pendulum and pulley traps,
/// triggered spikes, and rotating balls/axes.
/// </summary>
/// <remarks>
/// Every one of these reacts only to the hero of the game it runs in. When the other player
/// stepped on a crumbling platform, pulled a pendulum or ran past a spike trigger, nothing
/// happened in this game: the platform the partner had just dropped through was still solid here,
/// the pendulum still hung, the spikes were still out. Rotating traps run on each game's own
/// clock, so their blades were in a different place for each player.
///
/// Two rules keep a replay from doing damage:
///   * states are sent as absolutes ("open", "out") wherever the trap has two states, so a trap
///     that is ALSO moved by an already-synced pressure plate cannot be toggled twice;
///   * one-shot and crumbling traps only fire on the receiver while its own copy is still armed.
/// Damage stays local: each player is hurt by traps in their own game, as before.
/// </remarks>
public partial class InteractionSync
{
    private const string FixtureKindTrap = "trap";
    private const int TrapPhaseIntervalMs = 2000;
    private const int TrapPhaseMaxPerRound = 32;
    private const double TrapPhaseToleranceRad = 0.15;

    private const int TrapPhaseSecondSampleMs = 100;
    private const int TrapPingIntervalMs = 3000;
    private const int TrapPingKeepAliveMs = 10000;

    private readonly Dictionary<Entity, string> _trapLastState = new(ReferenceEqualityComparer.Instance);
    private long _lastTrapPhaseSendTickMs;

    // Host: first angle sample of the current round, per trap. The second sample, taken a moment
    // later, tells whether the trap is turning at all (the game freezes traps no player is near,
    // and a frozen trap's angle is not a phase anyone should copy) and how fast.
    private readonly Dictionary<Entity, double> _trapPhaseFirstSample = new(ReferenceEqualityComparer.Instance);
    private long _trapPhaseFirstSampleTickMs;

    // Client: the angle this game showed at the previous correction, per trap. An unchanged angle
    // means the local copy is frozen, and moving a frozen trap only stores up a jump for later.
    private readonly Dictionary<Entity, double> _trapLocalLastAng = new(ReferenceEqualityComparer.Instance);

    // Client: one-way delay to the host, measured by echo, so a host angle can be projected to now.
    private double _trapOneWayMs = -1;
    // The last few one-way samples; their minimum is the quickest the link gets (no jitter on top).
    private readonly Queue<double> _trapRecentOneWayMs = new();
    private double TrapMinOneWayMs => _trapRecentOneWayMs.Count > 0 ? _trapRecentOneWayMs.Min() : _trapOneWayMs;
    private long _lastTrapPingTickMs;
    private long _lastTrapPhaseReceivedTickMs;

    private void InstallTrapHooks()
    {
        Hook_UnstablePF.open += Hook_UnstablePF_open;
        Hook_UnstableGround.open += Hook_UnstableGround_open;
        Hook_FlipPF.open += Hook_FlipPF_open;
        Hook_TriggeredPF.open += Hook_TriggeredPF_open;
        Hook_TriggeredPF.close += Hook_TriggeredPF_close;
        Hook_TriggerTrap.trigger += Hook_TriggerTrap_trigger;
        Hook_Pulley.trigger += Hook_Pulley_trigger;
        Hook_TriggeredSpikes.goIn += Hook_TriggeredSpikes_goIn;
        Hook_TriggeredSpikes.goOut += Hook_TriggeredSpikes_goOut;
    }

    private void ClearTrapStateForLevel()
    {
        _trapLastState.Clear();
        _lastTrapPhaseSendTickMs = 0;
        _trapPhaseFirstSample.Clear();
        _trapLocalLastAng.Clear();
    }

    // ------------------------------------------------------------------ local actions -> wire

    /// <summary>
    /// Shares a trap change made by this game. Only the level the local hero stands in counts:
    /// a trap reset by level teardown or by a stale sub-room is not a player action.
    /// </summary>
    private void SendTrapAction(Entity? trap, string action)
    {
        if (_applyingRemoteFixtureEvents || trap == null)
            return;

        try
        {
            var net = LobbySession.NetRef;
            if (!IsNetReadyForSend(net))
                return;
            if (!ReferenceEquals(trap._level, ModEntry.me?._level))
                return;

            // Absolute states that did not change are not news (a timer re-asserting "in").
            if (action != "fire")
            {
                if (_trapLastState.TryGetValue(trap, out var last) && last == action)
                    return;
                _trapLastState[trap] = action;
            }

            var levelKey = GetFixtureLevelKey();
            RecordWorldChange(FixtureKindTrap, trap.cx, trap.cy, action, levelKey);
            net!.SendInterFixture(FixtureKindTrap, trap.cx, trap.cy, action, levelKey);
        }
        catch (Exception ex)
        {
            DeadCellsMultiplayerMod.Tools.HookGuard.Report("InteractionSync.SendTrapAction", ex);
        }
    }

    private void Hook_UnstablePF_open(Hook_UnstablePF.orig_open orig, UnstablePF self)
    {
        orig(self);
        SendTrapAction(self, "fire");
    }

    private void Hook_UnstableGround_open(Hook_UnstableGround.orig_open orig, UnstableGround self)
    {
        orig(self);
        SendTrapAction(self, "fire");
    }

    private void Hook_FlipPF_open(Hook_FlipPF.orig_open orig, FlipPF self)
    {
        orig(self);
        SendTrapAction(self, "fire");
    }

    private void Hook_TriggeredPF_open(Hook_TriggeredPF.orig_open orig, TriggeredPF self)
    {
        orig(self);
        SendTrapAction(self, "open");
    }

    private void Hook_TriggeredPF_close(Hook_TriggeredPF.orig_close orig, TriggeredPF self)
    {
        orig(self);
        SendTrapAction(self, "closed");
    }

    private void Hook_TriggerTrap_trigger(Hook_TriggerTrap.orig_trigger orig, TriggerTrap self)
    {
        orig(self);
        SendTrapAction(self, "fire");
    }

    private void Hook_Pulley_trigger(Hook_Pulley.orig_trigger orig, Pulley self, int cx, int cy, Ref<bool> fromHero)
    {
        orig(self, cx, cy, fromHero);
        SendTrapAction(self, "fire");
    }

    private void Hook_TriggeredSpikes_goIn(Hook_TriggeredSpikes.orig_goIn orig, TriggeredSpikes self, bool instant)
    {
        orig(self, instant);
        SendTrapAction(self, "in");
    }

    private void Hook_TriggeredSpikes_goOut(Hook_TriggeredSpikes.orig_goOut orig, TriggeredSpikes self, bool instant, Ref<bool> ignoreOnOut)
    {
        orig(self, instant, ignoreOnOut);
        SendTrapAction(self, "out");
    }

    // ------------------------------------------------------------- rotating trap phase (host)

    /// <summary>
    /// Host: publish where each rotating ball/axe is in its swing. Each game starts its traps at
    /// its own moment, so without this the blades a player dodges are not where the other player
    /// sees them.
    /// </summary>
    private void PollTrapPhases(Level? level, NetNode net)
    {
        if (level?.entities == null || !IsNetReadyForSend(net))
            return;

        if (!net.IsHost)
        {
            PollTrapPing(net);
            return;
        }

        var now = System.Environment.TickCount64;
        try
        {
            if (_trapPhaseFirstSample.Count > 0)
            {
                // Second sample: send only traps that turned since the first one, with their speed.
                var elapsed = now - _trapPhaseFirstSampleTickMs;
                if (elapsed < TrapPhaseSecondSampleMs)
                    return;

                string? levelKey = null;
                foreach (var (trap, first) in _trapPhaseFirstSample)
                {
                    if (SafeRead(() => trap.destroyed, true) || !ReferenceEquals(trap._level, level))
                        continue;
                    var ang = ReadRotatingTrapAngle(trap);
                    if (double.IsNaN(ang))
                        continue;
                    var turned = WrapAngle(ang - first);
                    if (Math.Abs(turned) < 1e-6)
                        continue; // frozen: nobody is near it on the host

                    var radPerSec = turned * 1000.0 / Math.Max(1, elapsed);
                    levelKey ??= GetFixtureLevelKey();
                    net.SendInterFixture(
                        FixtureKindTrap,
                        trap.cx,
                        trap.cy,
                        "rot:" + F4(WrapAngle(ang)) + ":" + F4(radPerSec),
                        levelKey);
                }

                _trapPhaseFirstSample.Clear();
                return;
            }

            if (now - _lastTrapPhaseSendTickMs < TrapPhaseIntervalMs)
                return;
            _lastTrapPhaseSendTickMs = now;
            _trapPhaseFirstSampleTickMs = now;

            var entities = level.entities;
            for (var i = 0; i < entities.length && _trapPhaseFirstSample.Count < TrapPhaseMaxPerRound; i++)
            {
                if (entities.getDyn(i) is not Entity trap || trap is not (RotatingBall or RotatingAxes))
                    continue;
                if (SafeRead(() => trap.destroyed, true))
                    continue;
                var ang = ReadRotatingTrapAngle(trap);
                if (!double.IsNaN(ang))
                    _trapPhaseFirstSample[trap] = ang;
            }
        }
        catch (Exception ex)
        {
            _trapPhaseFirstSample.Clear();
            DeadCellsMultiplayerMod.Tools.HookGuard.Report("InteractionSync.PollTrapPhases", ex);
        }
    }

    /// <summary>
    /// Client: while the host is sending trap phases, echo-time the link now and then so a host
    /// angle can be moved forward by the time it spent on the wire.
    /// </summary>
    private void PollTrapPing(NetNode net)
    {
        var now = System.Environment.TickCount64;
        if (_lastTrapPhaseReceivedTickMs == 0 || now - _lastTrapPhaseReceivedTickMs > TrapPingKeepAliveMs)
            return;
        if (now - _lastTrapPingTickMs < TrapPingIntervalMs)
            return;
        _lastTrapPingTickMs = now;

        try
        {
            net.SendInterFixture(FixtureKindTrap, 0, 0, "ping:" + now.ToString(System.Globalization.CultureInfo.InvariantCulture), GetFixtureLevelKey());
        }
        catch (Exception ex)
        {
            DeadCellsMultiplayerMod.Tools.HookGuard.Report("InteractionSync.PollTrapPing", ex);
        }
    }

    private static string F4(double v) => v.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture);

    private static double ReadRotatingTrapAngle(Entity trap)
    {
        var ang = trap switch
        {
            RotatingBall ball => SafeRead(() => ball.ang, double.NaN),
            RotatingAxes axes => SafeRead(() => axes.ang, double.NaN),
            _ => double.NaN
        };
        return double.IsInfinity(ang) ? double.NaN : ang;
    }

    private static double WrapAngle(double a)
    {
        const double twoPi = Math.PI * 2.0;
        a %= twoPi;
        if (a > Math.PI) a -= twoPi;
        if (a < -Math.PI) a += twoPi;
        return a;
    }

    // ------------------------------------------------------------------ wire -> this game

    private void ApplyRemoteTrapEvent(Level level, InterFixtureEvent ev)
    {
        if (ev.Action.StartsWith("ping:", StringComparison.Ordinal) ||
            ev.Action.StartsWith("pong:", StringComparison.Ordinal))
        {
            HandleTrapPingPong(ev);
            return;
        }

        var entities = level.entities;
        if (entities == null)
            return;

        Entity? trap = null;
        for (var i = 0; i < entities.length; i++)
        {
            if (entities.getDyn(i) is Entity candidate &&
                (candidate is LevelTrap) &&
                candidate.cx == ev.Cx &&
                candidate.cy == ev.Cy &&
                !SafeRead(() => candidate.destroyed, true))
            {
                trap = candidate;
                break;
            }
        }

        if (trap == null)
            return;

        var action = ev.Action ?? string.Empty;
        if (action.StartsWith("ts:", StringComparison.Ordinal))
        {
            // Phase is host-owned, like the rotating traps below.
            if (ev.UserId == HostUserId)
                ApplyTimedShooterPhase(level, trap, action);
            return;
        }

        if (action.StartsWith("rot:", StringComparison.Ordinal))
        {
            // Phase is host-owned; a client never pushes its own clock onto the host.
            if (LobbySession.NetRef?.IsHost == true || ev.UserId != HostUserId)
                return;
            _lastTrapPhaseReceivedTickMs = System.Environment.TickCount64;

            // "rot:<angle>:<rad per second>"; the speed is absent from older senders.
            var fields = action.Substring(4).Split(':');
            if (!TryParseInvariant(fields[0], out var hostAng))
                return;
            if (fields.Length > 1 && _trapOneWayMs > 0 && TryParseInvariant(fields[1], out var radPerSec) &&
                Math.Abs(radPerSec) < 100)
            {
                hostAng += radPerSec * _trapOneWayMs / 1000.0;
            }

            // Only a copy that is turning here is corrected; a frozen one would just store a jump.
            var localAng = ReadRotatingTrapAngle(trap);
            var live = !double.IsNaN(localAng) &&
                       _trapLocalLastAng.TryGetValue(trap, out var previous) &&
                       Math.Abs(WrapAngle(localAng - previous)) > 1e-6;
            if (live)
                ApplyRotatingTrapPhase(trap, hostAng);
            _trapLocalLastAng[trap] = ReadRotatingTrapAngle(trap);
            return;
        }

        switch (trap)
        {
            case CarnivorousPlant plant when action == "close":
                ApplyRemotePlantClose(plant);
                break;

            case UnstablePF pf when action == "fire":
                if (SafeRead(() => pf.ready, false))
                    pf.open();
                break;

            case UnstableGround ground when action == "fire":
                if (SafeRead(() => ground.ready, false))
                    ground.open();
                break;

            case FlipPF flip when action == "fire":
                if (SafeRead(() => flip.closed, false))
                    flip.open();
                break;

            case TriggeredPF lever when action is "open" or "closed":
            {
                var wantOpen = action == "open";
                if (SafeRead(() => lever.isOpen, !wantOpen) != wantOpen)
                    lever.setState(wantOpen);
                _trapLastState[lever] = action;
                break;
            }

            case TriggerTrap pendulum when action == "fire":
                if (!SafeRead(() => pendulum.triggered, true))
                    pendulum.trigger();
                break;

            case Pulley pulley when action == "fire":
                if (!SafeRead(() => pulley.triggered, true))
                {
                    var fromHero = false;
                    pulley.trigger(pulley.cx, pulley.cy, ref fromHero);
                }
                break;

            case TriggeredSpikes spikes when action is "in" or "out":
            {
                // Spikes expose no readable position, so the last state this game saw or applied
                // is the reference: the same state is never replayed (no repeated animation).
                if (_trapLastState.TryGetValue(spikes, out var last) && last == action)
                    break;
                if (action == "in")
                {
                    spikes.goIn(false);
                }
                else
                {
                    var ignoreOnOut = false;
                    spikes.goOut(false, ref ignoreOnOut);
                }
                _trapLastState[spikes] = action;
                break;
            }
        }
    }

    private static bool TryParseInvariant(string text, out double value) =>
        double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out value) &&
        !double.IsNaN(value) && !double.IsInfinity(value);

    /// <summary>
    /// Echo timing for trap phases. The host answers "ping:&lt;t&gt;" with "pong:&lt;user&gt;:&lt;t&gt;"; the
    /// client that sent it halves the round trip and keeps a smoothed one-way delay.
    /// </summary>
    private void HandleTrapPingPong(InterFixtureEvent ev)
    {
        var net = LobbySession.NetRef;
        if (net == null)
            return;

        if (ev.Action.StartsWith("ping:", StringComparison.Ordinal))
        {
            if (!net.IsHost || !IsNetReadyForSend(net))
                return;
            net.SendInterFixture(FixtureKindTrap, 0, 0, "pong:" + ev.UserId.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + ev.Action.Substring(5), ev.LevelId);
            return;
        }

        if (net.IsHost || ev.UserId != HostUserId)
            return;
        var fields = ev.Action.Split(':');
        if (fields.Length != 3 ||
            !int.TryParse(fields[1], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var forUser) ||
            forUser != net.id ||
            !long.TryParse(fields[2], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var sentAt))
        {
            return;
        }

        var rtt = System.Environment.TickCount64 - sentAt;
        if (rtt < 0 || rtt > 5000)
            return;
        var oneWay = rtt / 2.0;
        _trapOneWayMs = _trapOneWayMs <= 0 ? oneWay : _trapOneWayMs * 0.7 + oneWay * 0.3;
        _trapRecentOneWayMs.Enqueue(oneWay);
        while (_trapRecentOneWayMs.Count > 8)
            _trapRecentOneWayMs.Dequeue();
    }

    /// <summary>
    /// Moves a rotating trap onto the host's angle when it has drifted. The correction is applied
    /// to both the running angle and its offset, which is correct whichever of the two the trap's
    /// own update advances from.
    /// </summary>
    private static void ApplyRotatingTrapPhase(Entity trap, double hostAng)
    {
        switch (trap)
        {
            case RotatingBall ball:
            {
                var delta = WrapAngle(hostAng - SafeRead(() => ball.ang, hostAng));
                if (Math.Abs(delta) < TrapPhaseToleranceRad)
                    return;
                ball.ang += delta;
                ball.angOffset += delta;
                break;
            }
            case RotatingAxes axes:
            {
                var delta = WrapAngle(hostAng - SafeRead(() => axes.ang, hostAng));
                if (Math.Abs(delta) < TrapPhaseToleranceRad)
                    return;
                axes.ang += delta;
                axes.angOffset += delta;
                break;
            }
        }
    }
}
