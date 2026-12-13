using System.Reflection;
using DeadCellsMultiplayerMod.Mobs.MobsSynchronization;
using Xunit;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public sealed class MobSessionTests
{
    [Fact]
    public void IndependentSessionsDoNotShareAuthorityOrPendingWork()
    {
        var first = new MobSyncSession();
        var second = new MobSyncSession();
        Assert.NotSame(first.Sync, second.Sync);
        lock (first.Sync)
        {
            first.Lifecycle.BeginGenerationLocked(23);
            first.Lifecycle.MarkDeadLocked(23, 7);
            first.Replication.SetHostTypeLocked(7, "Zombie");
            first.Replication.EnqueueHostMobDirtyLocked(7, MobReplication.HostMobDirtyFlags.State);
            first.Replication.EnqueueHostMobDirtyLocked(7, MobReplication.HostMobDirtyFlags.Move);
            Assert.Equal(1, first.Replication.HostQueueCount);
        }
        lock (second.Sync)
        {
            second.Lifecycle.BeginGenerationLocked(23);
            Assert.False(second.Lifecycle.IsDeadLocked(23, 7));
            Assert.False(second.Replication.TryGetHostTypeLocked(7, out _));
            Assert.Equal(0, second.Replication.HostQueueCount);
            second.ResetLevelLocked();
        }
        lock (first.Sync)
        {
            Assert.True(first.Lifecycle.IsDeadLocked(23, 7));
            Assert.True(first.Replication.TryGetHostTypeLocked(7, out var type));
            Assert.Equal("Zombie", type);
            Assert.Equal(1, first.Replication.HostQueueCount);
        }
    }

    [Fact]
    public void RebuildFlushesWorkButDeathFenceFollowsGeneration()
    {
        var session = new MobSyncSession();
        lock (session.Sync)
        {
            session.Lifecycle.BeginGenerationLocked(12);
            session.Lifecycle.MarkDeadLocked(12, 8);
            session.Replication.SetHostTypeLocked(8, "Rat");
            session.Replication.EnqueueHostMobDirtyLocked(8, MobReplication.HostMobDirtyFlags.ForceState);
            session.ResetLevelLocked();
            session.Lifecycle.BeginGenerationLocked(12);
            session.Lifecycle.MarkActiveLocked(12, 8);
            Assert.True(session.Lifecycle.IsDeadLocked(12, 8));
            Assert.False(session.Replication.TryGetHostTypeLocked(8, out _));
            Assert.Equal(0, session.Replication.HostQueueCount);
            Assert.Equal(0, session.Registry.Count);
            session.Lifecycle.BeginGenerationLocked(13);
            Assert.False(session.Lifecycle.IsDeadLocked(12, 8));
            session.Lifecycle.MarkDeadLocked(13, 8);
            session.Lifecycle.ClearHistoryLocked();
            Assert.False(session.Lifecycle.IsDeadLocked(13, 8));
        }
    }

    [Fact]
    public void ForgettingAnIdDoesNotEvictItsNeighborOrUndoADeath()
    {
        var session = new MobSyncSession();
        lock (session.Sync)
        {
            session.Lifecycle.BeginGenerationLocked(3);
            session.Lifecycle.MarkDeadLocked(3, 47);
            session.Replication.SetHostTypeLocked(47, "BeholderTtcl");
            session.Replication.SetHostTypeLocked(48, "BeholderTtcl");
            session.Replication.ForgetIdLocked(47);
            Assert.False(session.Replication.TryGetHostTypeLocked(47, out _));
            Assert.True(session.Replication.TryGetHostTypeLocked(48, out _));
            Assert.True(session.Lifecycle.IsDeadLocked(3, 47));
            Assert.False(session.Lifecycle.IsDeadLocked(3, 48));
        }
    }

    [Theory]
    [InlineData(typeof(MobRegistry))]
    [InlineData(typeof(MobAi))]
    [InlineData(typeof(MobReplication))]
    [InlineData(typeof(MobLifecycle))]
    public void ComponentsOwnTheirState(Type component)
    {
        const BindingFlags all = BindingFlags.DeclaredOnly | BindingFlags.NonPublic |
                                 BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance;
        foreach (var field in component.GetFields(all))
        {
            if (field.IsLiteral) continue;
            Assert.True(field.IsPrivate, field.Name);
            if (field.IsStatic)
                Assert.True(field.IsDefined(typeof(ThreadStaticAttribute)), field.Name);
        }
    }
}
