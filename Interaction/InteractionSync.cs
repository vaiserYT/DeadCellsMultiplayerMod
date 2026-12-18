using dc;
using dc.en;
using dc.en.inter;
using dc.hl.types;
using dc.pr;
using dc.tool.atk;
using DeadCellsMultiplayerMod.Interface.ModuleInitializing;
using DeadCellsMultiplayerMod.PortableCore;
using HaxeProxy.Runtime;
using ModCore.Events;
using ModCore.Events.Interfaces.Game.Hero;
using Serilog;
using System.Reflection;

namespace DeadCellsMultiplayerMod.Interaction;

public partial class InteractionSync :
    IEventReceiver,
    IOnAdvancedModuleInitializing,
    IOnHeroUpdate
{
    /// <summary>The host always holds network id 1; clients are assigned 2 and up.</summary>
    private const int HostUserId = 1;

    private const double PosTolerance = 1.0;

    private const double PlatePosTolerance = 8.0;

    private const double ChestPosTolerance = 16.0;

    private const double DoorPosTolerance = 16.0;

    private const double TeleportPosTolerance = 48.0;

    private const double BreakableGroundPosTolerance = 24.0;

    private const double SwitchBossRunePosTolerance = 32.0;

    private const double ElevatorPosTolerance = 48.0;

    private const double PortalPosTolerance = 48.0;

    private const double TileSizePx = 24.0;

    private const double DoorProximityRadiusPx = 100.0;

    private static readonly double DoorProximityRadiusSq = DoorProximityRadiusPx * DoorProximityRadiusPx;

    private const int DoorCloseDelayMs = 250;

    private const int DoorStateHeartbeatMs = 2000;

    private readonly ILogger _log;

    private readonly HashSet<Door> _openedDoors = new();

    private readonly Dictionary<Door, bool> _doorHadAutoClose = new();

    private readonly Dictionary<Door, (double X, double Y)> _doorStableAnchors = new();

    private readonly List<Door> _scratchDoorsToRemove = new();

    private readonly List<Door> _scratchDoorsToClose = new();

    private readonly HashSet<Elevator> _scratchAppliedElevators = new();

    private readonly List<(double X, double Y)> _scratchAppliedBreakableGround = new();

    private static readonly PropertyInfo? LevelTriggersProperty = typeof(Level).GetProperty("triggers", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

    private static readonly FieldInfo? LevelTriggersField = typeof(Level).GetField("triggers", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

    private static readonly LevelInteractionCache CachedInteractionLevelData = new();

    private static Level? _cachedInteractionLevel;

    private static int _cachedInteractionEntityCount = -1;

    private static int _cachedInteractionTriggerCount = -1;

    private bool _applyingRemoteDoorEvents;

    private bool _applyingRemoteChestEvents;

    private bool _applyingRemotePressurePlateEvents;

    /// <summary>
    /// Generated GameProxy builds do not expose Hook_Button/Hook_ATSwitch consistently. Track each
    /// button's activation edge from the hero update instead, which keeps this compatible with the
    /// proxy shipped by the current DCCM/game build.
    /// </summary>
    private readonly Dictionary<dc.en.inter.button.Button, bool> _buttonActivationState = new();

    private bool _applyingRemoteVineLadderEvents;

    private bool _applyingRemoteTeleportEvents;

    private bool _applyingRemoteBreakableGroundEvents;

    private bool _applyingRemotePortalEvents;

    private bool _applyingRemoteElevatorEvents;

    private bool _applyingRemoteElevatorStateEvents;

    /// <summary>Throttle elevator activation pulses — onStep can fire every frame while riding.</summary>
    private readonly Dictionary<Elevator, long> _elevatorLastInterSendTickMs = new();

    private readonly Dictionary<(Elevator Elevator, int UserId), long> _elevatorLastAppliedSequence = new();

    /// <summary>
    /// Keyed on Entity rather than PressurePlate: the same INTERPLATE pulse now also carries button
    /// activations, and a button is a different Interactive subclass.
    /// </summary>
    private readonly Dictionary<(Entity Activator, int UserId), long> _pressurePlateLastAppliedSequence = new();

    private readonly Dictionary<Door, string> _lastAuthoritativeDoorState = new();

    private readonly Dictionary<Door, long> _lastDoorStateSentTickMs = new();

    private Level? _interactionRuntimeLevel;

    private long _nextElevatorSequence = SequenceClock.Start();

    private long _nextPressurePlateSequence = SequenceClock.Start();

    private static InteractionSync? s_instance;

    internal static void ReleaseSession()
    {
        if (s_instance is not { } sync) return;
        sync._ledgerRequestedNet = sync._ledgerSession = null;
        sync._ledgerRequestedLevel = null;
        sync._worldLedger.Clear();
        sync.EnsureInteractionRuntimeLevel(null);
    }

    public InteractionSync(ModEntry entry)
    {
        s_instance = this;
        _log = entry.Logger;
        EventSystem.AddReceiver(this);
    }

    void IOnAdvancedModuleInitializing.OnAdvancedModuleInitializing(ModEntry entry)
    {
        entry.Logger.Information("\x1b[32m[[InteractionSync] Initializing InteractionSync...]\x1b[0m ");

        Hook_Door.init += Hook_Door_init;
        dc.en.inter.door.Hook_LockedDoorButton.onActivate += (orig, button, by, longPress) =>
        {
            var door = button.door;
            bool closed = door != null && door._closed;
            orig(button, by, longPress);
            if (closed) OnDoorPaid(door!, by);
        };
        dc.en.inter.door.Hook_MoneyDoor.onActivate += (orig, door, by, longPress) =>
        {
            bool closed = door._closed;
            orig(door, by, longPress);
            if (closed) OnDoorPaid(door, by);
        };
        Hook_Door.open += Hook_Door_open;
        Hook_Door.close += Hook_Door_close;
        Hook_Door.onDamage += Hook_Door_onDamage;
        Hook_Door.onDie += Hook_Door_onDie;
        Hook_Elevator.onStep += Hook_Elevator_onStep;
        Hook_PressurePlate.trigger += Hook_PressurePlate_trigger;
        // Button/ATSwitch generated hook classes are not present in every GameProxy build. Their
        // activation edges are detected in PollLocalButtonActivations from IOnHeroUpdate instead.
        // Don't hook executeOn - it fires every frame when standing, causing infinite event flood
        Hook_TreasureChest.open += Hook_TreasureChest_open;
        Hook_VineLadder.activate += Hook_VineLadder_activate;
        Hook_Teleport.open += Hook_Teleport_open;
        Hook_HiddenTrigger.trigger += Hook_HiddenTrigger_trigger;
        Hook_Portal.show += Hook_Portal_show;
        Hook_Portal.close += Hook_Portal_close;
        Hook_Hero.breakBreakableGround += Hook_Hero_breakBreakableGround;
        Hook_BreakableWall.onDie += Hook_BreakableWall_onDie;
        Hook_SwitchBossRune.canBeActivated += Hook_SwitchBossRune_canBeActivated;
        Hook_SwitchBossRune.close += Hook_SwitchBossRune_close;
        Hook_SwitchBossRune.updateCells += Hook_SwitchBossRune_updateCells;
        InstallTrapHooks();
        InstallHazardHooks();
    }

    private static (double x, double y) GetEntityPixelPos(Entity e)
    {
        if (e?.spr == null)
            return (0, 0);
        try
        {
            return (e.spr.x, e.spr.y);
        }
        catch
        {
            return (0, 0);
        }
    }

    private static bool IsFinitePosition(double x, double y)
    {
        return double.IsFinite(x) && double.IsFinite(y);
    }

    private static string GetCurrentInteractionLevelId()
    {
        try
        {
            return ModEntry.TryGetLocalLevelContext(out var levelId, out var branchToken)
                ? InteractionState.ContextKey(levelId, branchToken)
                : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static bool IsInteractionEventForCurrentLevel(string? eventLevelId)
    {
        return InteractionState.MatchesContext(GetCurrentInteractionLevelId(), eventLevelId);
    }

    private static T SafeRead<T>(Func<T> fn, T fallback)
    {
        return NativeCall.Read(fn, fallback);
    }

    private static void ApplyAndRelease<T>(List<T> events, Action<List<T>> apply)
    {
        try
        {
            apply(events);
        }
        finally
        {
            NetNode.ReleaseConsumedList(events);
        }
    }

    private static bool IsNetReadyForSend(NetNode? net) =>
        net != null && net.IsAlive && net.id > 0;

    private bool TrySendInteractEvent(Entity entity, Action<double, double> send, string logContext)
    {
        if (!IsNetReadyForSend(LobbySession.NetRef))
            return false;
        try
        {
            var (x, y) = GetEntityPixelPos(entity);
            send(x, y);
            return true;
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[InteractionSync] {LogContext} send failed", logContext);
            return false;
        }
    }

    void IOnHeroUpdate.OnHeroUpdate(double dt)
    {
        var net = LobbySession.NetRef;
        if (net == null || !net.IsAlive)
            return;

        GameDataSync.PumpBossRuneHudRefresh();

        EnsureInteractionRuntimeLevel(ModEntry.me?._level);
        PollLocalButtonActivations(ModEntry.me?._level);
        PollLocalDoorUnlocks(ModEntry.me?._level, net);
        PollLocalFixtures(ModEntry.me?._level, net);
        PollTrapPhases(ModEntry.me?._level, net);
        PollTimedShooterPhases(ModEntry.me?._level, net);
        BroadcastPassageGates(net);

        if (net.TryConsumeInterDoorEvents(out var doorEvents))
            ApplyAndRelease(doorEvents, ApplyRemoteDoorEvents);

        if (net.TryConsumeInterElevatorEvents(out var elevEvents))
            ApplyAndRelease(elevEvents, ApplyRemoteElevatorEvents);

        if (net.TryConsumeInterElevatorStateEvents(out var elevatorStateEvents))
            ApplyAndRelease(elevatorStateEvents, ApplyRemoteElevatorStateEvents);

        if (net.TryConsumeInterPressurePlateEvents(out var plateEvents))
            ApplyAndRelease(plateEvents, ApplyRemotePressurePlateEvents);

        if (net.TryConsumeInterTreasureChestEvents(out var chestEvents))
            ApplyAndRelease(chestEvents, ApplyRemoteTreasureChestEvents);

        if (net.TryConsumeInterVineLadderEvents(out var vineLadderEvents))
            ApplyAndRelease(vineLadderEvents, ApplyRemoteVineLadderEvents);

        if (net.TryConsumeInterTeleportEvents(out var teleportEvents))
            ApplyAndRelease(teleportEvents, ApplyRemoteTeleportEvents);

        if (net.TryConsumeInterPortalEvents(out var portalEvents))
            ApplyAndRelease(portalEvents, ApplyRemotePortalEvents);

        if (net.IsHost)
        {
            CheckAndCloseDoorsWhenNoOneNearby();
            BroadcastAuthoritativeDoorStates(net);
            // Same cadence, same reasoning as the door broadcast: keep re-asserting the mechanisms
            // that DRIVE those doors so a missed activation packet, a peer that was still loading,
            // or a late joiner all converge instead of staying permanently out of sync.
            BroadcastAuthoritativePersistentInteractions(net);
        }
        if (net.TryConsumeInterBreakableGroundEvents(out var breakableGroundEvents))
            ApplyAndRelease(breakableGroundEvents, ApplyRemoteBreakableGroundEvents);

        if (net.TryConsumeBossRuneUpdateCells(out var updateCellsEvents))
            ApplyAndRelease(updateCellsEvents, ApplyRemoteBossRuneUpdateCells);

        if (net.TryConsumeInterFixtureEvents(out var fixtureEvents))
            ApplyAndRelease(fixtureEvents, ApplyRemoteFixtureEvents);
    }

    private void EnsureInteractionRuntimeLevel(Level? level)
    {
        if (ReferenceEquals(_interactionRuntimeLevel, level))
            return;

        _interactionRuntimeLevel = level;

        // Door.init runs before the first hero update in a new biome. Preserve entries that already
        // belong to the new level, otherwise we would erase the original autoClose value immediately
        // after the hook captured it. Only stale doors from the disposed level are removed.
        _scratchDoorsToRemove.Clear();
        foreach (var door in _openedDoors)
        {
            if (door == null || level == null || !SafeRead(() => ReferenceEquals(door._level, level), false))
                _scratchDoorsToRemove.Add(door!);
        }
        for (var i = 0; i < _scratchDoorsToRemove.Count; i++)
            _openedDoors.Remove(_scratchDoorsToRemove[i]);

        var staleAutoCloseDoors = new List<Door>();
        foreach (var door in _doorHadAutoClose.Keys)
        {
            if (door == null || level == null || !SafeRead(() => ReferenceEquals(door._level, level), false))
                staleAutoCloseDoors.Add(door!);
        }
        for (var i = 0; i < staleAutoCloseDoors.Count; i++)
            _doorHadAutoClose.Remove(staleAutoCloseDoors[i]);

        var staleDoorAnchors = new List<Door>();
        foreach (var door in _doorStableAnchors.Keys)
        {
            if (door == null || level == null || !SafeRead(() => ReferenceEquals(door._level, level), false))
                staleDoorAnchors.Add(door!);
        }
        for (var i = 0; i < staleDoorAnchors.Count; i++)
            _doorStableAnchors.Remove(staleDoorAnchors[i]);

        ClearRuntimeStateForLevel();
    }

    private void ClearRuntimeStateForLevel()
    {
        _lastAuthoritativeDoorState.Clear();
        _lastDoorStateSentTickMs.Clear();
        _doorLastOpenDir.Clear();
        _doorLockedState.Clear();
        ClearFixtureStateForLevel();
        ClearTrapStateForLevel();
        ClearHazardStateForLevel();
        _elevatorLastInterSendTickMs.Clear();
        _elevatorLastAppliedSequence.Clear();
        _pressurePlateLastAppliedSequence.Clear();
        _buttonActivationState.Clear();
        _plateActive.Clear();
        CachedInteractionLevelData.Clear();
        _cachedInteractionLevel = null;
        _cachedInteractionEntityCount = -1;
        _cachedInteractionTriggerCount = -1;
        ClearPersistentInteractionStateForLevel();
    }

}
