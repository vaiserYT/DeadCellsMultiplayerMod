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
        progress.ObserveSnapshot("TeleportKey", added: false);
        progress.ObserveSnapshot("BossRune5", added: true);
        progress.ObserveSnapshot("BossRune5", added: false);
        Assert.False(progress.IsBorrowed("TeleportKey"));
        Assert.True(progress.IsBorrowed("BossRune5"));
        Assert.Null(progress.ObserveLocal(["ExploKey", "TeleportKey", "BossRune5"], 16));
    }

    [Fact]
    public void PersonalJournalPromotesBorrowedRuneEvenAfterReplay()
    {
        var progress = new RuneProgress();
        progress.ObserveSnapshot("LadderKey", added: true);
        Assert.True(progress.HasBorrowed);
        progress.RestoreLocal("LadderKey");
        progress.ObserveSnapshot("LadderKey", added: false);
        Assert.False(progress.HasBorrowed);
        Assert.Null(progress.ObserveLocal(["LadderKey"], 16));
        Assert.Null(progress.ObserveLocal(["LadderKey"], 16));
    }

    [Fact]
    public void OnlyNewPickupsLeaveTheLoadedSaveAndOverflowIsRetried()
    {
        var progress = new RuneProgress();
        Assert.Null(progress.ObserveLocal(["ExploKey", "BossRune1"], 1));
        progress.RestoreLocal("WallJumpKey");
        string[] all = ["ExploKey", "BossRune1", "WallJumpKey", "LadderKey", "TeleportKey"];
        Assert.Equal(["LadderKey"], progress.ObserveLocal(all, 1));
        Assert.Equal(["TeleportKey"], progress.ObserveLocal(all, 1));
        Assert.Null(progress.ObserveLocal(all, 1));
        Assert.False(progress.HasBorrowed);
    }
}
