using dc;
using dc.en;
using dc.en.inter;
using dc.en.ltrap;
using dc.pr;
using Math = System.Math;

namespace DeadCellsMultiplayerMod.Interaction;

/// <summary>
/// Timed shooters, carnivorous plants, and level buttons/levers (secret exits, DLC bridges,
/// purple elevators).
/// </summary>
/// <remarks>
/// A timed shooter fires whenever <c>(game.ftime - offsetF) / (tickS * 60)</c> crosses a whole
/// number. <c>game.ftime</c> counts from the moment each game started, so the two players' shooters
/// fired at different times: an arrow one player dodged did not exist for the other. The host
/// publishes each shooter's phase; the client moves its own <c>offsetF</c> so its shooter fires
/// with the host's.
///
/// A carnivorous plant snaps shut only for the hero of the game it runs in (or an enemy), so the
/// partner walking into one did nothing on this screen. A plant that closes in either game now
/// closes in both; each player is still only bitten in their own game.
///
/// Buttons and levers ran their effect only in the game of the player who pressed them.
/// </remarks>
public partial class InteractionSync
{
    private const string FixtureKindButton = "btn";
    private const int TimedShooterPhaseIntervalMs = 1000;
    private const int TimedShooterClockWindowMs = 6000;
    private const int TimedShooterPhaseMaxPerRound = 32;
    private const double TimedShooterPhaseToleranceFrames = 2.0;
    // game.ftime advances 60 units per second (TimedShooter multiplies tickS by 60).
    private const double GameFtimePerMs = 60.0 / 1000.0;

    private long _lastTimedShooterPhaseSendTickMs;

    // Client: recent (host ftime at send - this game's ftime at receipt) samples. The largest one
    // came from the least delayed message, so it pins the clock offset between the two games;
    // every other message is late by exactly how far it falls below it. A resent packet
    // (lost once on a lossy link) is a few hundred ms late, and must be projected that far.
    private readonly List<(double Obs, long TickMs)> _timedShooterClockSamples = new();

    private void InstallHazardHooks()
    {
        Hook_CarnivorousPlant.close += Hook_CarnivorousPlant_close;
        Hook_CarnivorousPlant.open += Hook_CarnivorousPlant_open;
        Hook_BridgeLever.onActivate += Hook_BridgeLever_onActivate;
        Hook_PurpleElevatorButton.onActivate += Hook_PurpleElevatorButton_onActivate;
    }

    private void ClearHazardStateForLevel()
    {
        _lastTimedShooterPhaseSendTickMs = 0;
        _timedShooterClockSamples.Clear();
    }

    // ------------------------------------------------------------------ carnivorous plants

    private void Hook_CarnivorousPlant_close(Hook_CarnivorousPlant.orig_close orig, CarnivorousPlant self)
    {
        orig(self);
        if (IsBossSpawnedPlant(self))
            return;
        SendTrapAction(self, "close");
    }

    private void Hook_CarnivorousPlant_open(Hook_CarnivorousPlant.orig_open orig, CarnivorousPlant self)
    {
        orig(self);
        // Track only: a plant reopens on its own timer in each game. Recording the state keeps a
        // later "close" from being treated as a repeat of an older one.
        if (!_applyingRemoteFixtureEvents && self != null)
            _trapLastState[self] = "open";
    }

    // The Gardener boss grows its own plants in each game, aimed at that game's hero.
    private static bool IsBossSpawnedPlant(CarnivorousPlant plant) =>
        plant == null || SafeRead(() => plant.fromGardenerBoss, true);

    private void ApplyRemotePlantClose(CarnivorousPlant plant)
    {
        if (IsBossSpawnedPlant(plant))
            return;
        if (_trapLastState.TryGetValue(plant, out var last) && last == "close")
            return;
        plant.close();
        _trapLastState[plant] = "close";
    }

    // ------------------------------------------------------------------ timed shooters (host)

    private void PollTimedShooterPhases(Level? level, NetNode net)
    {
        if (level?.entities == null || !net.IsHost || !IsNetReadyForSend(net))
            return;

        var now = System.Environment.TickCount64;
        if (now - _lastTimedShooterPhaseSendTickMs < TimedShooterPhaseIntervalMs)
            return;
        _lastTimedShooterPhaseSendTickMs = now;

        try
        {
            var ftime = SafeRead(() => level.game.ftime, double.NaN);
            if (!double.IsFinite(ftime))
                return;

            string? levelKey = null;
            var sent = 0;
            var entities = level.entities;
            for (var i = 0; i < entities.length && sent < TimedShooterPhaseMaxPerRound; i++)
            {
                if (entities.getDyn(i) is not Entity trap || SafeRead(() => trap.destroyed, true))
                    continue;
                if (!TryReadTimedShooter(trap, out var offsetF, out var period))
                    continue;

                var phase = PositiveMod(ftime - offsetF, period);
                levelKey ??= GetFixtureLevelKey();
                net.SendInterFixture(FixtureKindTrap, trap.cx, trap.cy, "ts:" + F4(phase) + ":" + F4(ftime), levelKey);
                sent++;
            }
        }
        catch (Exception ex)
        {
            DeadCellsMultiplayerMod.Tools.HookGuard.Report("InteractionSync.PollTimedShooterPhases", ex);
        }
    }

    private static bool TryReadTimedShooter(Entity trap, out double offsetF, out double period)
    {
        offsetF = 0;
        period = 0;
        double tickS;
        switch (trap)
        {
            case TimedShooter ts:
                offsetF = SafeRead(() => ts.offsetF, double.NaN);
                tickS = SafeRead(() => ts.tickS, double.NaN);
                break;
            case TumulusTimedShooter tts:
                offsetF = SafeRead(() => tts.offsetF, double.NaN);
                tickS = SafeRead(() => tts.tickS, double.NaN);
                break;
            default:
                return false;
        }

        period = tickS * 60.0;
        return double.IsFinite(offsetF) && double.IsFinite(period) && period >= 1.0;
    }

    private static double PositiveMod(double value, double modulus)
    {
        var r = value % modulus;
        return r < 0 ? r + modulus : r;
    }

    // ------------------------------------------------------------------ timed shooters (client)

    private void ApplyTimedShooterPhase(Level level, Entity trap, string action)
    {
        if (LobbySession.NetRef?.IsHost == true)
            return;
        _lastTrapPhaseReceivedTickMs = System.Environment.TickCount64;

        // "ts:<phase>[:<host ftime at send>]"
        var fields = action.Substring(3).Split(':');
        if (!TryParseInvariant(fields[0], out var hostPhase))
            return;
        if (!TryReadTimedShooter(trap, out var offsetF, out var period))
            return;
        var ftime = SafeRead(() => level.game.ftime, double.NaN);
        if (!double.IsFinite(ftime))
            return;

        // Where the host's shooter is in its cycle now, after the time on the wire.
        // The quickest recent message pins the clock offset, so the quickest delay is added back.
        var minOneWayMs = TrapMinOneWayMs;
        var baseDelayFrames = minOneWayMs > 0 ? minOneWayMs * GameFtimePerMs : 0.0;
        if (fields.Length > 1 && TryParseInvariant(fields[1], out var hostFtime))
            hostPhase += baseDelayFrames + ExtraDelayFrames(hostFtime - ftime);
        else
            hostPhase += baseDelayFrames;
        var localPhase = PositiveMod(ftime - offsetF, period);

        // Smallest shift (either way round the cycle) that puts this shooter on the host's phase.
        var shift = PositiveMod(localPhase - hostPhase, period);
        if (shift > period / 2.0)
            shift -= period;
        if (Math.Abs(shift) < TimedShooterPhaseToleranceFrames)
            return;

        // phase = ftime - offsetF, so raising offsetF by `shift` lowers the phase by `shift`.
        switch (trap)
        {
            case TimedShooter ts:
                ts.offsetF = offsetF + shift;
                break;
            case TumulusTimedShooter tts:
                tts.offsetF = offsetF + shift;
                break;
        }
    }

    /// <summary>How much later than the quickest recent message this one arrived, in frames.</summary>
    private double ExtraDelayFrames(double obs)
    {
        var now = System.Environment.TickCount64;
        _timedShooterClockSamples.RemoveAll(s => now - s.TickMs > TimedShooterClockWindowMs);
        _timedShooterClockSamples.Add((obs, now));
        var max = obs;
        foreach (var (o, _) in _timedShooterClockSamples)
            max = Math.Max(max, o);
        var extra = max - obs;
        // A message more than ~1 s late is not worth trusting; the next round corrects it.
        return extra < 60.0 ? extra : 0.0;
    }

    // ------------------------------------------------------------------ buttons and levers

    private void SendButtonAction(Entity? button, string action)
    {
        if (_applyingRemoteFixtureEvents || button == null)
            return;
        try
        {
            var net = LobbySession.NetRef;
            if (!IsNetReadyForSend(net) || !ReferenceEquals(button._level, ModEntry.me?._level))
                return;
            var levelKey = GetFixtureLevelKey();
            RecordWorldChange(FixtureKindButton, button.cx, button.cy, action, levelKey);
            net!.SendInterFixture(FixtureKindButton, button.cx, button.cy, action, levelKey);
        }
        catch (Exception ex)
        {
            DeadCellsMultiplayerMod.Tools.HookGuard.Report("InteractionSync.SendButtonAction", ex);
        }
    }

    private void Hook_BridgeLever_onActivate(Hook_BridgeLever.orig_onActivate orig, BridgeLever self, Hero by, bool longPress)
    {
        orig(self, by, longPress);
        SendButtonAction(self, "bridge");
    }

    private void Hook_PurpleElevatorButton_onActivate(Hook_PurpleElevatorButton.orig_onActivate orig, PurpleElevatorButton self, Hero by, bool longPress)
    {
        orig(self, by, longPress);
        SendButtonAction(self, "purple");
    }

    private void ApplyRemoteRift(Level level, InterFixtureEvent ev)
    {
        // The level and branch were checked by ApplyRemoteFixtureEvents. Placement
        // may differ for both the lever and its portal, even on the same seed.
        SecretLever? match = null;
        var entities = level.entities;
        for (var i = 0; i < entities.length; i++)
        {
            if (entities.getDyn(i) is not SecretLever lever || lever.destroyed ||
                lever.portal is not { destroyed: false } linked) continue;
            if (lever.cx == ev.Cx && lever.cy == ev.Cy)
            {
                match = lever;
                break;
            }
            if (linked.destMap?.id?.ToString() != "Challenge") continue;
            if (match != null) return;
            match = lever;
        }
        if (match?.portal is not { } portal) return;
        var cell = (match.cx, match.cy);
        if (_openedRifts.Contains(cell)) return;
        if (!portal.lightVisible) portal.show();
        if (!portal.lightVisible) return;
        match.isUsed = true;
        _openedRifts.Add(cell);
        _log.Information("[InteractionSync] Applied rift at lever {X},{Y} in {Level}", match.cx, match.cy, ev.LevelId);
    }

    private void ApplyRemoteButtonEvent(Level level, InterFixtureEvent ev)
    {
        var entities = level.entities;
        var hero = ModEntry.me;
        if (entities == null || hero == null || SafeRead(() => hero.destroyed, true))
            return;

        if (ev.Action == "secret")
        {
            ApplyRemoteRift(level, ev);
            return;
        }

        for (var i = 0; i < entities.length; i++)
        {
            if (entities.getDyn(i) is not Entity candidate || candidate.cx != ev.Cx || candidate.cy != ev.Cy)
                continue;
            if (SafeRead(() => candidate.destroyed, true))
                continue;

            switch (candidate)
            {
                case BridgeLever bridge when ev.Action == "bridge":
                    if (SafeRead(() => bridge.canBeActivated(hero), false))
                        bridge.onActivate(hero, false);
                    return;

                case PurpleElevatorButton button when ev.Action == "purple":
                    if (!SafeRead(() => button.isActivated, true) && SafeRead(() => button.canBeActivated(hero), false))
                        button.onActivate(hero, false);
                    return;
            }
        }
    }
}
