using DeadCellsMultiplayerMod.PortableCore;
using Xunit;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public sealed class LevelHistoryTests
{
    [Theory]
    [InlineData(1, 1, true, true)]   // a duplicate of what is held
    [InlineData(1, 1, false, false)] // dropped since: the resend is needed
    [InlineData(1, 2, false, true)]  // an older generation is never wanted
    [InlineData(3, 2, true, false)]  // a newer generation always is
    public void OnlyAHeldCopyMakesAResendStale(long sequence, long last, bool held, bool stale)
        => Assert.Equal(stale, LevelHistory.IsStale(sequence, last, held));

    [Fact]
    public void AFullRunFits() => Assert.True(LevelHistory.Limit >= 40);
}
