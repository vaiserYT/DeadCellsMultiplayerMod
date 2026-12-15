namespace DeadCellsMultiplayerMod.PortableCore;

// All times are monotonic milliseconds. A live listener may wait indefinitely for the first guest.
// Slow native loads are diagnostic only: never start a second load or save an incomplete world.
internal sealed class SessionWatchdog
{
    internal enum Action { None, CancelJoin, LostHost, DeadListener, WarnStalled }
    private long _sequence = -1, _phaseSince, _unavailableSince = -1;
    private bool _connected, _warned;

    internal void Reset()
    {
        _sequence = _unavailableSince = -1;
        _connected = _warned = false;
    }

    internal Action Observe(long now, CoopSessionSnapshot state, bool host, bool alive, bool peer)
    {
        if (_sequence != state.TransitionSequence)
        {
            _sequence = state.TransitionSequence;
            _phaseSince = now;
            _warned = false;
        }
        if (alive && (host || peer))
        {
            _connected = true;
            _unavailableSince = -1;
        }
        else
        {
            if (_unavailableSince < 0) _unavailableSince = now;
            var elapsed = now - _unavailableSince;
            if (!host && !_connected && elapsed >= 45000) return Action.CancelJoin;
            if (host && !alive && elapsed >= 5000) return Action.DeadListener;
            if (!host && _connected && !alive && elapsed >= 5000) return Action.LostHost;
        }
        if (!_warned && now - _phaseSince >= 45000 &&
            state.Phase is CoopSessionPhase.LoadingLevel or CoopSessionPhase.LaunchCommitted or CoopSessionPhase.TransitionCommitted)
        {
            _warned = true;
            return Action.WarnStalled;
        }
        return Action.None;
    }
}
