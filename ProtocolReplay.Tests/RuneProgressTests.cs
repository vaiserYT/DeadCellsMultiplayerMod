using DeadCellsMultiplayerMod.AdvancedCoop;
using Xunit;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public class RuneProgressTests
{
    [Fact]
    public void ExistingClientRunesAndHostSnapshotAreNeverReported()
    {
        var progress = new RuneProgress();
        Assert.Null(progress.ObserveLocal(["ExploKey", "TeleportKey"], 16));
        progress.ObserveRemote("TeleportKey", added: false, earned: false);
        progress.ObserveRemote("BossRune5", added: true, earned: false);
        progress.ObserveRemote("BossRune5", added: false, earned: false);
        Assert.False(progress.IsBorrowed("TeleportKey"));
        Assert.True(progress.IsBorrowed("BossRune5"));
        Assert.Null(progress.ObserveLocal(["ExploKey", "TeleportKey", "BossRune5"], 16));
    }

    [Fact]
    public void ExplicitGainPromotesBorrowedRuneEvenAfterReplay()
    {
        var progress = new RuneProgress();
        progress.ObserveRemote("LadderKey", added: true, earned: false);
        Assert.True(progress.HasBorrowed);
        progress.ObserveRemote("LadderKey", added: false, earned: true);
        progress.ObserveRemote("LadderKey", added: false, earned: false);
        Assert.False(progress.HasBorrowed);
        Assert.Null(progress.ObserveLocal(["LadderKey"], 16));
        Assert.Null(progress.ObserveLocal(["LadderKey"], 16));
    }

    [Fact]
    public void OnlyNewPickupsLeaveTheLoadedSaveAndOverflowIsRetried()
    {
        var progress = new RuneProgress();
        Assert.Null(progress.ObserveLocal(["ExploKey", "BossRune1"], 1));
        progress.ObserveRemote("WallJumpKey", added: true, earned: true);
        string[] all = ["ExploKey", "BossRune1", "WallJumpKey", "LadderKey", "TeleportKey"];
        Assert.Equal(["LadderKey"], progress.ObserveLocal(all, 1));
        Assert.Equal(["TeleportKey"], progress.ObserveLocal(all, 1));
        Assert.Null(progress.ObserveLocal(all, 1));
        Assert.False(progress.HasBorrowed);
    }
}
