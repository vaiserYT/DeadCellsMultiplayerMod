public sealed partial class NetNode
{
    /// <summary>Network-layer state for one remote player, separate from its in-world GhostKing.</summary>
    private sealed class RemotePlayerState
    {
        public int Id { get; }
        public double X;
        public double Y;
        public int Dir = 1;
        public bool HasPosition;
        public long LastPositionSequence;
        /// <summary>When the newest accepted position arrived (Stopwatch ticks).</summary>
        public long LastPositionTicks;
        /// <summary>Jitter buffer the teammate is drawn from (see RemoteMotionSmoother).</summary>
        public readonly DeadCellsMultiplayerMod.Network.RemoteMotionSmoother Motion;
        public bool HasRemote;
        public string? LevelId;
        public string? RoomLevelId;
        public int? RoomId;
        public bool HasRoom;
        public string? Anim;
        public int? AnimQueue;
        public bool? AnimG;
        public bool HasAnim;
        public int Life;
        public int MaxLife;
        public int Lif;
        public int BonusLife;
        public int Recover;
        public string? Username;
        public bool Ready;
        public string? CoopId;
        public bool HasContinueSave;
        public string? Skin;
        public string? Head;
        public string HeadAnim = string.Empty;
        public bool HasHeadAnim;
        public readonly RemoteLoadout Loadout = new();
        public readonly PoseHistory<HeroPose> Poses = new();
        public readonly PoseHistory<HeadPose> Heads = new();
        public ActionTrack? Actions;

        public RemotePlayerState(int id, bool buffered)
        {
            Id = id;
            Motion = new(buffered);
        }
    }
}
