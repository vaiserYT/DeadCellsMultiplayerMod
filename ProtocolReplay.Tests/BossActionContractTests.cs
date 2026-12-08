using System.Reflection;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using Xunit;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public sealed class BossActionContractTests
{
    public abstract class ActionValue
    {
        public enum Indexes { Idle, Attack, WithTarget }
        public abstract Indexes Index { get; }
        public sealed class Idle : ActionValue { public override Indexes Index => Indexes.Idle; }
        public sealed class Attack : ActionValue { public override Indexes Index => Indexes.Attack; }
        public sealed class WithTarget(int target) : ActionValue
        {
            public int Target { get; } = target;
            public override Indexes Index => Indexes.WithTarget;
        }
    }
    public sealed class Boss { public ActionValue? curAction { get; set; } = new ActionValue.Idle(); }

    [Fact]
    public void ImmutableTagIsReplacedOnBossInsteadOfMutated()
    {
        var boss = new Boss();
        var old = boss.curAction;
        Assert.False(BossReflection.TryWriteMember(old, "Index", 1)); // the former generic sync path
        Assert.True(BossReflection.TryWriteEnumIndex(boss, "curAction", 1));
        Assert.IsType<ActionValue.Attack>(boss.curAction);
        Assert.Equal(ActionValue.Indexes.Idle, old!.Index);
    }

    [Fact]
    public void NullActionCanBeReconstructedFromDeclaredMemberType()
    {
        var boss = new Boss { curAction = null };
        Assert.True(BossReflection.TryWriteEnumIndex(boss, "curAction", 1));
        Assert.IsType<ActionValue.Attack>(boss.curAction);
    }

    [Fact]
    public void SameActionDoesNotAllocateAnotherEnum()
    {
        var boss = new Boss();
        var old = boss.curAction;
        Assert.True(BossReflection.TryWriteEnumIndex(boss, "curAction", 0));
        Assert.Same(old, boss.curAction);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(999)]
    [InlineData(2)] // parameterized variant: an index-only packet lacks its required target
    public void InvalidOrParameterizedVariantsLeaveCurrentStateUntouched(int index)
    {
        var boss = new Boss();
        var old = boss.curAction;
        Assert.False(BossReflection.TryWriteEnumIndex(boss, "curAction", index));
        Assert.Same(old, boss.curAction);
    }

    public static IEnumerable<object[]> NativeActionVariants()
    {
        foreach (var type in new[] { typeof(dc.en.mob.boss.KHAction), typeof(dc.en.mob.boss.DookuAction),
                     typeof(dc.en.mob.boss.DookuBeastAction), typeof(dc.en.mob.boss.death.DeathAction) })
        {
            var indexes = type.GetNestedType("Indexes")!;
            foreach (var field in indexes.GetFields(BindingFlags.Public | BindingFlags.Static))
                yield return new object[] { type, Convert.ToInt32(field.GetRawConstantValue()) };
        }
    }

    [Theory]
    [MemberData(nameof(NativeActionVariants))]
    public void InstalledBossActionVariantsHaveSafeReplacementConstructors(Type actionType, int index)
    {
        // Resolve metadata only. Calling a real variant's constructor requires the running HashLink VM.
        var constructor = BossReflection.ResolveEnumVariantConstructor(actionType, index);
        Assert.NotNull(constructor);
        Assert.Empty(constructor.GetParameters());
        Assert.True(actionType.IsAssignableFrom(constructor.DeclaringType));
    }

    [Fact]
    public void InstalledActionIndexIsActuallyReadOnly()
    {
        Assert.False(typeof(dc.en.mob.boss.DookuAction).GetProperty("Index")!.CanWrite);
        Assert.True(typeof(dc.en.mob.boss.Dooku).GetProperty("curAction")!.CanWrite);
    }
}
