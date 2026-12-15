using dc.pr;

namespace DeadCellsMultiplayerMod.Interaction;

/// <summary>
/// Replays permanent world changes to a player who was not there when they happened.
/// </summary>
/// <remarks>
/// A broken secret wall, an unlocked sub-room door or a pulled lever was announced once. A player
/// who was still loading, standing in another level or not connected yet dropped that single
/// message and kept a world that differed from everybody else's for the rest of the level.
///
/// Every game now remembers the permanent changes of the current run, its own and the ones it was
/// told about. A player who arrives in a level asks for them once, and the others answer with the
/// ordinary messages. All of them are no-ops on a world that already agrees, so an answer from
/// several players, or one that crosses a live change, does no harm.
/// </remarks>
public partial class InteractionSync
{
    private const string FixtureKindSync = "sync";
    private const string LedgerKindGround = "ground";
    private const int WorldLedgerLimitPerLevel = 256;

    private readonly PortableCore.WorldChangeLedger _worldLedger = new(WorldLedgerLimitPerLevel);

    private Level? _ledgerRequestedLevel;
    private NetNode? _ledgerRequestedNet;

    private NetNode? _ledgerSession;

    private void EnsureLedgerRun()
    {
        // A new session may continue a different save, where the same cells mean something else.
        var net = LobbySession.NetRef;
        if (!ReferenceEquals(_ledgerSession, net))
        {
            _ledgerSession = net;
            _worldLedger.Clear();
        }
        _worldLedger.EnsureRun(GameDataSync.Seed, GameDataSync.RunStartCount);
    }

    private void RecordWorldChange(string kind, int cx, int cy, string action, string levelKey)
    {
        EnsureLedgerRun();
        if (kind == LedgerKindGround || IsPermanentFixtureChange(kind, action))
            _worldLedger.Record(levelKey, kind, cx, cy, action);
    }

    /// <summary>
    /// Only changes that never undo themselves and that the receiver checks before applying.
    /// Crumbling platforms grow back, spikes and plants run on their own timers, and pressing an
    /// elevator button again would move the elevator.
    /// </summary>
    private static bool IsPermanentFixtureChange(string kind, string action) => kind switch
    {
        FixtureKindZDoor => action is "open" or "unlock",
        FixtureKindWall => action == "break",
        FixtureKindButton => action is "secret" or "bridge",
        // A two-way platform lever keeps its latest position.
        FixtureKindTrap => action is "open" or "closed",
        _ => false
    };

    /// <summary>Asks once per level and per connection, so a reconnect asks again.</summary>
    private void RequestWorldChanges(Level level, NetNode net)
    {
        if (ReferenceEquals(_ledgerRequestedLevel, level) && ReferenceEquals(_ledgerRequestedNet, net))
            return;

        var levelKey = GetFixtureLevelKey();
        if (string.IsNullOrWhiteSpace(levelKey))
            return;

        _ledgerRequestedLevel = level;
        _ledgerRequestedNet = net;
        net.SendInterFixture(FixtureKindSync, 0, 0, "req", levelKey);
    }

    private void AnswerWorldChangeRequest(string levelKey)
    {
        var net = LobbySession.NetRef;
        if (!IsNetReadyForSend(net))
            return;

        EnsureLedgerRun();
        foreach (var change in _worldLedger.ForLevel(levelKey))
        {
            if (change.Kind == LedgerKindGround)
                net!.SendInterBreakableGround(change.Cx, change.Cy, levelKey);
            else
                net!.SendInterFixture(change.Kind, change.Cx, change.Cy, change.Action, levelKey);
        }
    }
}
