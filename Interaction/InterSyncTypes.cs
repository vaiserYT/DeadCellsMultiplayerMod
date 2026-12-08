namespace DeadCellsMultiplayerMod.Interaction;

public readonly struct InterDoorEvent
{
    public readonly int UserId;
    public readonly double X;
    public readonly double Y;
    public readonly string Action;
    public readonly bool Broken;
    public readonly string LevelId;

    public InterDoorEvent(int userId, double x, double y, string action, bool broken, string levelId = "")
    {
        UserId = userId;
        X = x;
        Y = y;
        Action = action ?? string.Empty;
        Broken = broken;
        LevelId = levelId ?? string.Empty;
    }
}

public readonly struct InterElevatorEvent
{
    public readonly int UserId;
    public readonly double X;
    public readonly double Y;
    public readonly long Sequence;
    public readonly string LevelId;

    public InterElevatorEvent(int userId, double x, double y, long sequence, string levelId = "")
    {
        UserId = userId;
        X = x;
        Y = y;
        Sequence = sequence;
        LevelId = levelId ?? string.Empty;
    }
}

public readonly struct InterElevatorStateEvent
{
    public readonly int UserId;
    public readonly double AnchorX;
    public readonly double AnchorY;
    public readonly long Sequence;
    public readonly double PlatformX;
    public readonly double PlatformY;
    public readonly bool Moving;
    public readonly string LevelId;

    public InterElevatorStateEvent(
        int userId,
        double anchorX,
        double anchorY,
        long sequence,
        double platformX,
        double platformY,
        bool moving,
        string levelId = "")
    {
        UserId = userId;
        AnchorX = anchorX;
        AnchorY = anchorY;
        Sequence = sequence;
        PlatformX = platformX;
        PlatformY = platformY;
        Moving = moving;
        LevelId = levelId ?? string.Empty;
    }
}

public readonly struct InterPressurePlateEvent
{
    public readonly int UserId;
    public readonly double X;
    public readonly double Y;
    public readonly long Sequence;
    public readonly string LevelId;

    public InterPressurePlateEvent(int userId, double x, double y, long sequence, string levelId = "")
    {
        UserId = userId;
        X = x;
        Y = y;
        Sequence = sequence;
        LevelId = levelId ?? string.Empty;
    }
}

public readonly struct InterTreasureChestEvent
{
    public readonly double X;
    public readonly double Y;
    public readonly string LevelId;

    public InterTreasureChestEvent(double x, double y, string levelId = "")
    {
        X = x;
        Y = y;
        LevelId = levelId ?? string.Empty;
    }
}

public readonly struct InterVineLadderEvent
{
    public readonly double X;
    public readonly double Y;
    public readonly string LevelId;

    public InterVineLadderEvent(double x, double y, string levelId = "")
    {
        X = x;
        Y = y;
        LevelId = levelId ?? string.Empty;
    }
}

public readonly struct InterTeleportEvent
{
    public readonly double X;
    public readonly double Y;
    public readonly string LevelId;

    public InterTeleportEvent(double x, double y, string levelId = "")
    {
        X = x;
        Y = y;
        LevelId = levelId ?? string.Empty;
    }
}

/// <summary>
/// One state change of a level fixture that has no dedicated message: a sub-room door coming
/// unlocked, a secret wall being broken. Fixtures are addressed by grid cell, which is identical
/// on both machines because both build the level from the host's layout.
/// </summary>
public readonly struct InterFixtureEvent
{
    public readonly int UserId;
    public readonly string Kind;
    public readonly int Cx;
    public readonly int Cy;
    public readonly string Action;
    public readonly string LevelId;

    public InterFixtureEvent(int userId, string kind, int cx, int cy, string action, string levelId = "")
    {
        UserId = userId;
        Kind = kind ?? string.Empty;
        Cx = cx;
        Cy = cy;
        Action = action ?? string.Empty;
        LevelId = levelId ?? string.Empty;
    }
}

public readonly struct BossHeroTeleportEvent
{
    public readonly int UserId;
    public readonly double X;
    public readonly double Y;
    public readonly int Dir;

    /// <summary>Level the sender fired the trigger in; empty when the sender did not say.</summary>
    public readonly string LevelId;

    /// <summary>Grid cell of the boss trigger the sender fired, or -1 when it did not say.</summary>
    public readonly int TriggerCx;
    public readonly int TriggerCy;

    /// <summary>
    /// Event id of that trigger. Two triggers can share a cell (the throne room has one per hero
    /// outfit), so the cell alone does not always say which one fired. Empty when not given.
    /// </summary>
    public readonly string TriggerEventId;

    /// <summary>
    /// True when the sender named the exact trigger. Only then can the receiver check its own
    /// copy of that trigger before moving its hero.
    /// </summary>
    public bool HasTrigger => TriggerCx >= 0 && TriggerCy >= 0 && !string.IsNullOrEmpty(LevelId);

    public BossHeroTeleportEvent(int userId, double x, double y, int dir)
        : this(userId, x, y, dir, string.Empty, -1, -1, string.Empty)
    {
    }

    public BossHeroTeleportEvent(
        int userId,
        double x,
        double y,
        int dir,
        string? levelId,
        int triggerCx,
        int triggerCy,
        string? triggerEventId = null)
    {
        UserId = userId;
        X = x;
        Y = y;
        Dir = dir;
        LevelId = levelId ?? string.Empty;
        TriggerCx = triggerCx;
        TriggerCy = triggerCy;
        TriggerEventId = triggerEventId ?? string.Empty;
    }
}

public readonly struct InterBreakableGroundEvent
{
    public readonly double X;
    public readonly double Y;
    public readonly string LevelId;

    public InterBreakableGroundEvent(double x, double y, string levelId = "")
    {
        X = x;
        Y = y;
        LevelId = levelId ?? string.Empty;
    }
}

public readonly struct InterBossRuneUpdateCellsEvent
{
    public readonly double X;
    public readonly double Y;
    public readonly bool Add;
    public readonly string LevelId;

    public InterBossRuneUpdateCellsEvent(double x, double y, bool add, string levelId = "")
    {
        X = x;
        Y = y;
        Add = add;
        LevelId = levelId ?? string.Empty;
    }
}

public readonly struct InterPortalEvent
{
    public readonly double X;
    public readonly double Y;
    public readonly string Action;
    public readonly string LevelId;

    public InterPortalEvent(double x, double y, string action, string levelId = "")
    {
        X = x;
        Y = y;
        Action = action ?? string.Empty;
        LevelId = levelId ?? string.Empty;
    }
}
