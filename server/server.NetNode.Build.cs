using System.Globalization;
using DeadCellsMultiplayerMod.Network;


public sealed partial class NetNode
{
    private static string BuildTaggedLine(string tag, int id, string payload)
    {
        return $"{tag}|{id}|{payload}\n";
    }

    private static string BuildReadyLine(int id, bool ready)
    {
        return string.Create(
            CultureInfo.InvariantCulture,
            $"READY|{id}|{(ready ? 1 : 0)}\n");
    }

    private static string BuildCoopStateLine(int id, string? coopId, bool hasContinueSave)
    {
        var safeCoopId = SanitizeProtocolToken(coopId, 128);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"COOPID|{id}|{safeCoopId}|{(hasContinueSave ? 1 : 0)}\n");
    }

    private static string BuildAnimLine(int id, string animName, int? queue, bool? gFlag)
    {
        var queuePart = queue.HasValue ? queue.Value.ToString(CultureInfo.InvariantCulture) : string.Empty;
        var gPart = gFlag.HasValue ? (gFlag.Value ? "1" : "0") : string.Empty;
        return $"ANIM|{id}|{animName}|{queuePart}|{gPart}\n";
    }

    private static string BuildHeadAnimLine(int id, string animName)
    {
        return $"HEADANIM|{id}|{animName}\n";
    }

    private static string BuildRoomLine(int id, string levelId, int roomId)
    {
        var safeLevelId = (levelId ?? string.Empty)
            .Replace("|", "/", StringComparison.Ordinal)
            .Replace("\r", string.Empty, StringComparison.Ordinal)
            .Replace("\n", string.Empty, StringComparison.Ordinal);

        return string.Create(
            CultureInfo.InvariantCulture,
            $"ZROOM|{id}|{safeLevelId}|{roomId}\n");
    }

    private static string BuildWeaponLine(string tag, int id, string kind, int slot, int permanentId, int? ammo)
    {
        if (ammo.HasValue)
            return $"{tag}|{id}|{kind}|{slot}|{permanentId}|{ammo.Value}\n";
        return $"{tag}|{id}|{kind}|{slot}|{permanentId}\n";
    }

    private static string BuildAttackLine(int id, string kind, int slot, int permanentId, int? ammo, RemoteAttackAction action)
    {
        var actionToken = AttackActionToToken(action);
        if (ammo.HasValue)
            return $"ATK|{id}|{kind}|{slot}|{permanentId}|{ammo.Value}|{actionToken}\n";
        return $"ATK|{id}|{kind}|{slot}|{permanentId}|{actionToken}\n";
    }

    private static string AttackActionToToken(RemoteAttackAction action)
    {
        return action == RemoteAttackAction.Interrupt ? "INT" : "ATK";
    }

    private static string BuildHpLine(int id, int life, int maxLife, int lif, int bonusLife, int recover)
    {
        return $"HP|{id}|{life}|{maxLife}|{lif}|{bonusLife}|{recover}\n";
    }

    private static string SanitizeProtocolToken(string? value, int maxLength)
    {
        return ProtocolWire.SanitizeToken(value, maxLength);
    }

    private bool TryBuildLocalHpLine(out string line)
    {
        lock (_sync)
        {
            if (!_hasLocalHpSnapshot)
            {
                line = string.Empty;
                return false;
            }

            var senderId = ID > 0 ? ID : 1;
            line = BuildHpLine(senderId, _localHpLife, _localHpMaxLife, _localHpLif, _localHpBonusLife, _localHpRecover);
            return true;
        }
    }

    private static string BuildExitCommitLine(ExitTransitionCommit commit)
    {
        static string Safe(string? value) => (value ?? string.Empty)
            .Replace("|", "/", StringComparison.Ordinal)
            .Replace("\r", string.Empty, StringComparison.Ordinal)
            .Replace("\n", string.Empty, StringComparison.Ordinal);

        return string.Create(
            CultureInfo.InvariantCulture,
            $"EXITCOMMIT|{commit.Sequence}|{commit.DoorCx}|{commit.DoorCy}|{Safe(commit.FromLevelId)}|{Safe(commit.DestinationLevelId)}\n");
    }

    internal static string BuildExitReadyLine(ExitReadyState state)
    {
        var safeLevelId = (state.LevelId ?? string.Empty)
            .Replace("|", "/", StringComparison.Ordinal)
            .Replace("\r", string.Empty, StringComparison.Ordinal)
            .Replace("\n", string.Empty, StringComparison.Ordinal);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"EXITREADY|{state.UserId}|{state.DoorCx}|{state.DoorCy}|{(state.Pressed ? 1 : 0)}|{(state.InsideCircle ? 1 : 0)}|{(state.IsOutOfGame ? 1 : 0)}|{(state.IsOnScreen ? 1 : 0)}|{safeLevelId}{(state.ChallengeRift ? "|Challenge" : "")}\n");
    }

    internal static string BuildPlayerDownLine(PlayerDownState state)
    {
        var safeLevelId = (state.LevelId ?? string.Empty)
            .Replace("|", "/", StringComparison.Ordinal)
            .Replace("\r", string.Empty, StringComparison.Ordinal)
            .Replace("\n", string.Empty, StringComparison.Ordinal);
        var safeHeadAnim = (state.HeadAnim ?? string.Empty)
            .Replace("|", "/", StringComparison.Ordinal)
            .Replace("\r", string.Empty, StringComparison.Ordinal)
            .Replace("\n", string.Empty, StringComparison.Ordinal);

        // Optional trailing fields leave the original protocol 28 positions intact.
        if (state.DownId > 0)
        {
            if (state.HasHeadPosition)
                return string.Create(CultureInfo.InvariantCulture,
                    $"PDOWN|{state.UserId}|{(state.IsDowned ? 1 : 0)}|{state.X}|{state.Y}|{safeLevelId}|{state.HeadX}|{state.HeadY}|{safeHeadAnim}|{state.DownId}|{state.RevivedBy}\n");
            return string.Create(CultureInfo.InvariantCulture,
                $"PDOWN|{state.UserId}|{(state.IsDowned ? 1 : 0)}|{state.X}|{state.Y}|{safeLevelId}||||{state.DownId}|{state.RevivedBy}\n");
        }

        if (state.HasHeadPosition)
        {
            if (state.HasHeadAnim && !string.IsNullOrWhiteSpace(safeHeadAnim))
            {
                return string.Create(
                    CultureInfo.InvariantCulture,
                    $"PDOWN|{state.UserId}|{(state.IsDowned ? 1 : 0)}|{state.X}|{state.Y}|{safeLevelId}|{state.HeadX}|{state.HeadY}|{safeHeadAnim}\n");
            }

            return string.Create(
                CultureInfo.InvariantCulture,
                $"PDOWN|{state.UserId}|{(state.IsDowned ? 1 : 0)}|{state.X}|{state.Y}|{safeLevelId}|{state.HeadX}|{state.HeadY}\n");
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"PDOWN|{state.UserId}|{(state.IsDowned ? 1 : 0)}|{state.X}|{state.Y}|{safeLevelId}\n");
    }

    internal static string BuildPlayerReviveLine(PlayerReviveRequest request)
    {
        if (request.DownId > 0)
            return string.Create(CultureInfo.InvariantCulture,
                $"PREVIVE|{request.ReviverId}|{request.TargetId}|{request.DownId}\n");
        return string.Create(
            CultureInfo.InvariantCulture,
            $"PREVIVE|{request.ReviverId}|{request.TargetId}\n");
    }

    /// <summary>
    /// <c>id|x|y|dir|level|sequence|senderMs</c>. senderMs is the original sender's clock, used by
    /// the receiver's jitter buffer; peers that predate it ignore the extra field.
    /// </summary>
    internal static string BuildPosLine(int id, double cx, double cy, int dir, string? levelId = null, long positionSequence = 0, double senderMs = double.NaN)
    {
        var safeLevelId = SanitizeWireToken(levelId);
        return double.IsFinite(senderMs)
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"{id}|{cx}|{cy}|{dir}|{safeLevelId}|{positionSequence}|{senderMs:0.#}\n")
            : string.Create(
                CultureInfo.InvariantCulture,
                $"{id}|{cx}|{cy}|{dir}|{safeLevelId}|{positionSequence}\n");
    }

    /// <summary>
    /// Level ids never contain | \r \n in practice, but the protocol needs the guarantee. Checking
    /// for the characters first keeps the position path (one send per hero per frame) allocation
    /// free for the normal case instead of paying three Replace scans per packet.
    /// </summary>
    private static string SanitizeWireToken(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;
        if (value.IndexOf('|') < 0 && value.IndexOf('\r') < 0 && value.IndexOf('\n') < 0)
            return value;

        return value
            .Replace("|", "/", StringComparison.Ordinal)
            .Replace("\r", string.Empty, StringComparison.Ordinal)
            .Replace("\n", string.Empty, StringComparison.Ordinal);
    }

    private static readonly double s_clockMsPerTick = 1000.0 / System.Diagnostics.Stopwatch.Frequency;

    /// <summary>This process's monotonic clock in ms (the sender clock on position lines).</summary>
    internal static double LocalClockMs() => System.Diagnostics.Stopwatch.GetTimestamp() * s_clockMsPerTick;
}
