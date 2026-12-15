namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

internal readonly struct ClientMobState
{
    public readonly double X;
    public readonly double Y;
    public readonly int Dir;
    public readonly int Life;
    public readonly int MaxLife;
    public readonly string AnimPayload;
    public readonly string StatePayload;
    public readonly double Time;
    public readonly double ReceivedFrame;
    public readonly double Dx;
    public readonly double Dy;
    public readonly bool ForcePositionSnap;
    public readonly bool ForceVerticalPositionSnap;

    // MOBMOVE can overtake a reliable state, but it never carries HP or affects.
    // Keep the newer motion sample (including its local prediction clock).
    public ClientMobState WithHealth(int life, int maxLife, string? statePayload = null) =>
        new(X, Y, Dir, life, maxLife > 0 ? maxLife : MaxLife, AnimPayload,
            statePayload ?? StatePayload, Time, Dx, Dy, ReceivedFrame,
            ForcePositionSnap, ForceVerticalPositionSnap);

    // The native game can spawn mobs at maxLife + 1 (elite Zombie 3752/3751,
    // Beholder 412163/412162). Preserve this pair only from the authority.
    internal static int ReplicaLife(int life, int maxLife, bool fromHost)
    {
        if (life <= 0) return 0;
        if (maxLife <= 0 || life <= maxLife || (fromHost && life - maxLife == 1))
            return life;
        return maxLife;
    }

    public ClientMobState(
        double x,
        double y,
        int dir,
        int life,
        int maxLife,
        string animPayload,
        string statePayload,
        double time = 0.0,
        double dx = 0.0,
        double dy = 0.0,
        double receivedFrame = 0.0,
        bool forcePositionSnap = false,
        bool forceVerticalPositionSnap = false)
    {
        X = x;
        Y = y;
        Dir = dir;
        Life = life;
        MaxLife = maxLife;
        AnimPayload = animPayload ?? string.Empty;
        StatePayload = statePayload ?? string.Empty;
        Time = time;
        ReceivedFrame = receivedFrame;
        Dx = dx;
        Dy = dy;
        ForcePositionSnap = forcePositionSnap;
        ForceVerticalPositionSnap = forceVerticalPositionSnap;
    }
}
