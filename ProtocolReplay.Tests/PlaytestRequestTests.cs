using System.Text.Json;
using DeadCellsMultiplayerMod.Tools;
using Xunit;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public sealed class PlaytestRequestTests
{
    [Theory]
    [InlineData("{}", true)]
    [InlineData("null", true)]
    [InlineData("{", true)]
    [InlineData("{\"command\":\"die\"}", false)]
    [InlineData("{\"command\":\"die\",\"pid\":-1}", true)]
    [InlineData("{\"command\":\"die\",\"expiresAtMs\":1}", true)]
    [InlineData("{\"command\":\"state\\ndie\"}", true)]
    public void InvalidRequestsNeverTouchTheGame(string json, bool enabled)
    {
        var called = false;
        var result = PlaytestRequest.Dispatch(json, enabled, _ => called = true);
        Assert.False(called);
        Assert.False(JsonSerializer.SerializeToElement(result).GetProperty("ok").GetBoolean());
    }

    [Fact]
    public void ReportsGameFailureWithCorrelationId()
    {
        var result = PlaytestRequest.Dispatch("""{"command":"exit 12 4","id":"abc"}""", true,
            _ => "ERR no exit there");
        var reply = JsonSerializer.SerializeToElement(result);
        Assert.Equal("abc", reply.GetProperty("id").GetString());
        Assert.False(reply.GetProperty("ok").GetBoolean());
        Assert.Equal("ERR no exit there", reply.GetProperty("error").GetString());
    }

    [Fact]
    public void PreservesStructuredResults()
    {
        var result = PlaytestRequest.Dispatch("""{"command":"probe","id":"12"}""", true,
            line => new { line, frame = 123 });
        var data = JsonSerializer.SerializeToElement(result).GetProperty("data");
        Assert.Equal("probe", data.GetProperty("line").GetString());
        Assert.Equal(123, data.GetProperty("frame").GetInt32());
    }

    [Fact]
    public void TimedOutWorkIsSkippedWhenQueueEventuallyDrains()
    {
        var count = 0;
        var work = new GameThreadRequest(() => ++count);
        Assert.True(work.TryCancel());
        work.Run();
        Assert.True(work.Completion.IsCanceled);
        Assert.Equal(0, count);
    }

    [Fact]
    public async Task StartedWorkCannotBeCancelledOrRepeated()
    {
        var calls = 0;
        GameThreadRequest work = null!;
        work = new GameThreadRequest(() =>
        {
            Assert.False(work.TryCancel());
            return ++calls;
        });
        work.Run();
        work.Run();
        Assert.Equal(1, await work.Completion);
        Assert.Equal(1, calls);
    }
}
