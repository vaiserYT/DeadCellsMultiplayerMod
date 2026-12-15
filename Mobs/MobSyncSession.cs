namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

/// <summary>
/// One set of mob services per game session. Level changes clear each service's
/// transient state while the registry retains the session's network ID allocator.
/// All *Locked operations use this gate, including the network query ingress.
/// </summary>
internal sealed partial class MobSyncSession
{
    internal object Sync { get; } = new();
    internal MobRegistry Registry { get; }
    internal MobAi Ai { get; }
    internal MobReplication Replication { get; }
    internal MobLifecycle Lifecycle { get; }

    internal MobSyncSession()
    {
        Registry = new MobRegistry(this);
        Ai = new MobAi(this);
        Replication = new MobReplication(this);
        Lifecycle = new MobLifecycle(this);
    }

    // Level state is discarded as one operation. A same-generation rebuild keeps
    // the death ledger until the registry commits the next generation.
    internal void ResetLevelLocked()
    {
        Registry.ResetLevelLocked();
        Ai.ResetLevelLocked();
        Replication.ResetLevelLocked();
        Lifecycle.ResetLevelLocked();
    }
}
