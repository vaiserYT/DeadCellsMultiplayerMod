using System.Diagnostics;
using Xunit;
using static DeadCellsMultiplayerMod.RevivalCoordinator.Result;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public sealed class RevivalTests
{
    [Theory]
    [InlineData(720, 719.5)]
    [InlineData(720.498, 719.5)]
    [InlineData(719.5, 719.5)]
    [InlineData(712, 712)]
    public void HeadStartsInTheWalkableCell(double feet, double expected)
    {
        Assert.Equal(expected, RevivalCoordinator.HeadSpawnY(feet));
    }

    [Theory]
    [InlineData(33, 113, 85, true)]
    [InlineData(113, 33, 85, true)]
    [InlineData(33, 113, 118, false)]
    [InlineData(33, 113, 30, false)]
    [InlineData(33, 33, 85, false)]
    public void HelperCanOnlyOpenGatesOnTheWayToThePile(double entrance, double pile, double gate, bool expected)
    {
        Assert.Equal(expected, RevivalCoordinator.BetweenEntranceAndPile(entrance, pile, gate));
    }

    [Theory]
    [InlineData(64, 0, true)]
    [InlineData(0, -64, true)]
    [InlineData(48, 48, false)]
    [InlineData(double.NaN, 0, false)]
    public void HeadMustBeWithinRadiusOfItsOwnBody(double dx, double dy, bool allowed)
    {
        Assert.Equal(allowed, RevivalCoordinator.HeadInReach(300 + dx, 500 + dy, 300, 500));
    }

    [Fact]
    public void LeavingBodyBehindRejectsEvenMatchingOrLegacyReviveRequests()
    {
        var state = new RevivalCoordinator();
        state.Down(99);
        Assert.True(state.CanAccept(99));
        state.Down(99, leftBodyBehind: true);
        Assert.True(state.Downed);
        Assert.True(state.NeedsBody);
        Assert.False(state.CanAccept(99));
        Assert.False(state.CanAccept(0));
        Assert.Equal(99, state.StandUp());
        Assert.False(state.NeedsBody);
        state.Down(100);
        Assert.True(state.CanAccept(100));
        Assert.False(state.CanAccept(99));
    }

    private static readonly long Second = Stopwatch.Frequency;

    [Fact]
    public void QueuedDeathRestartStillOwnsLaunchAfterTheSeedWasConsumed()
    {
        lock (LobbySession.Sync)
        {
            var saved = (LobbySession._role, LobbySession._inActualRun, LobbySession._pendingClientRestartSeed,
                LobbySession._clientLaunchPhase, LobbySession._autoStartTriggered, LobbySession._pendingAutoStart,
                LobbySession._clientRestartPendingUntilTicks);
            try
            {
                LobbySession._role = NetRole.Client;
                LobbySession._inActualRun = false;
                LobbySession._pendingClientRestartSeed = null;
                LobbySession.MarkClientRestartPending();
                LobbySession.ReevaluateClientLaunchArmLocked();
                Assert.Equal(LobbySession.ClientLaunchPhase.RestartPending, LobbySession._clientLaunchPhase);
                Assert.False(LobbySession._pendingAutoStart);
                Assert.False(LobbySession.TryClaimClientAutoStartLocked());
            }
            finally
            {
                (LobbySession._role, LobbySession._inActualRun, LobbySession._pendingClientRestartSeed,
                    LobbySession._clientLaunchPhase, LobbySession._autoStartTriggered, LobbySession._pendingAutoStart,
                    LobbySession._clientRestartPendingUntilTicks) = saved;
            }
        }
    }

    private static RevivalCoordinator Waiting(long id = 100)
    {
        var r = new RevivalCoordinator();
        Assert.False(r.Hold(2, id, Second));
        Assert.True(r.Hold(2, id, 2 * Second));
        r.Reserve(2 * Second);
        return r;
    }

    [Fact]
    public void ChangingBodyOrReleasingRestartsTheHold()
    {
        var r = new RevivalCoordinator();
        Assert.False(r.Hold(2, 100, 0));
        Assert.False(r.Hold(2, 100, Second / 2));
        r.CancelHold();
        Assert.False(r.Hold(2, 100, Second));
        Assert.False(r.Hold(3, 100, 2 * Second));
        Assert.False(r.Hold(3, 101, 3 * Second));
        Assert.True(r.Hold(3, 101, 4 * Second));
        r.Down(123);
        Assert.Equal(0, r.Holding);
        Assert.False(r.Hold(2, 100, 6 * Second));
        Assert.False(r.CanAccept(122));
        Assert.True(r.CanAccept(123));
        Assert.Equal(123, r.StandUp());
        Assert.False(r.CanAccept(123));
    }

    [Fact]
    public void OnlyTheMatchingAcknowledgementSpendsTheChargeOnce()
    {
        var r = Waiting();
        Assert.False(r.Hold(3, 101, 3 * Second));
        Assert.Equal(None, r.Observe(3, 100, false, 1, 1));
        Assert.Equal(None, r.Observe(2, 99, false, 1, 1));
        Assert.Equal(None, r.Observe(2, 100, true, 0, 1));
        Assert.Equal(Spent, r.Observe(2, 100, false, 1, 1));
        Assert.Equal(None, r.Observe(2, 100, false, 1, 1));
        Assert.Equal(None, r.Tick(10 * Second));
    }

    [Fact]
    public void TimeoutDisconnectNewDeathAndAnotherReviverReturnOneCharge()
    {
        var r = Waiting();
        Assert.Equal(None, r.Tick(6 * Second - 1));
        Assert.Equal(Refund, r.Tick(6 * Second));
        Assert.Equal(None, r.Cancel());
        Assert.Equal(LateSpent, r.Observe(2, 100, false, 1, 1));
        Assert.Equal(None, r.Observe(2, 100, false, 1, 1));
        Assert.Equal(Refund, Waiting().Cancel());
        Assert.Equal(Refund, Waiting().Observe(2, 101, true, 0, 1));
        Assert.Equal(Refund, Waiting().Observe(2, 100, false, 3, 1));
        Assert.Equal(Refund, Waiting().Observe(2, 100, false, 0, 1));
        Assert.Equal(Spent, Waiting(0).Observe(2, 0, false, 0, 1));
    }

    [Fact]
    public void DelayedConfirmationDoesNotStealANewReservation()
    {
        var r = Waiting();
        Assert.Equal(Refund, r.Tick(7 * Second));
        r.Hold(3, 200, 8 * Second);
        Assert.True(r.Hold(3, 200, 9 * Second));
        r.Reserve(9 * Second);
        Assert.Equal(LateSpent, r.Observe(2, 100, false, 1, 1));
        Assert.Equal(3, r.Pending);
        Assert.Equal(Refund, r.Observe(3, 200, false, 2, 1));
    }

    [Fact]
    public void TimeoutRetryChargesOnceAndDisconnectionForgetsOldReplies()
    {
        var r = Waiting();
        r.Tick(7 * Second);
        r.Hold(2, 100, 8 * Second);
        r.Hold(2, 100, 9 * Second);
        r.Reserve(9 * Second);
        Assert.Equal(Spent, r.Observe(2, 100, false, 1, 1));
        Assert.Equal(None, r.Observe(2, 100, false, 1, 1));
        r = Waiting();
        r.Tick(7 * Second);
        r.Reset();
        Assert.Equal(None, r.Observe(2, 100, false, 1, 1));
    }

    [Theory]
    [InlineData(true, true, 0)]
    [InlineData(true, false, 0)]
    [InlineData(false, false, 1)]
    [InlineData(false, false, 0)]
    public void DownStateSurvivesHostForwarding(bool down, bool head, int helper)
    {
        const long id = 160394702992;
        var state = new NetNode.PlayerDownState(4, down, 120, 300, "PrisonStart",
            head, 121, 298, head, "idle", id, helper);
        string line = NetNode.BuildPlayerDownLine(state);
        Assert.True(NetNode.TryParsePlayerDownPayload(line[6..], 2, true, out var parsed));
        Assert.Equal(2, parsed.UserId);
        Assert.Equal(id, parsed.DownId);
        Assert.Equal(helper, parsed.RevivedBy);
        Assert.Equal(head, parsed.HasHeadPosition);
        Assert.Equal(head ? "idle" : null, parsed.HeadAnim);
        Assert.Equal(line.Replace("PDOWN|4|", "PDOWN|2|"), NetNode.BuildPlayerDownLine(parsed));
    }

    [Fact]
    public void ReviveRequestBindsRealSenderAndKeepsLegacyShape()
    {
        Assert.True(NetNode.TryParsePlayerRevivePayload("3|2|123", 1, true, out var request));
        Assert.Equal("PREVIVE|1|2|123\n", NetNode.BuildPlayerReviveLine(request));
        Assert.True(NetNode.TryParsePlayerRevivePayload("1|2", null, false, out var old));
        Assert.Equal("PREVIVE|1|2\n", NetNode.BuildPlayerReviveLine(old));
        Assert.True(NetNode.TryParsePlayerDownPayload("2|0|12|34|PrisonStart", null, false, out var up));
        Assert.Equal("PDOWN|2|0|12|34|PrisonStart\n", NetNode.BuildPlayerDownLine(up));
        Assert.False(NetNode.TryParsePlayerRevivePayload("1|2|0", null, false, out _));
        Assert.False(NetNode.TryParsePlayerRevivePayload("3|2|123", 2, true, out _));
        Assert.False(NetNode.TryParsePlayerDownPayload("2|1|NaN|34|PrisonStart", null, false, out _));
        Assert.False(NetNode.TryParsePlayerDownPayload("2|1|12|34|PrisonStart||||123|1", null, false, out _));
    }
}
