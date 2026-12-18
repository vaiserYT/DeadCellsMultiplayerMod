using Xunit;
using static NetNode;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public class SkillActorTests
{
    private static readonly WeaponFx Cat = new(19,"PrisonStart",0,"trot",WeaponFx.SkillBase,3,-1800,
        -100,100,EffectKind.SkillPart,192,240,9,true,0xff7070,12345,new(0xffffff,2,642,0xffcc00,2,new(0xffaa44,0x551111,1200)));

    [Fact]
    public void SamePetTrackOnDifferentPeersKeepsItsOwnerAndAppearance()
    {
        Assert.True(WeaponFx.TryRead(Cat.Line,1,out var a));
        Assert.True(WeaponFx.TryRead(Cat.Line,2,out var b));
        Assert.Equal(Cat with { Owner=1 },a);
        Assert.Equal(Cat with { Owner=2 },b);
        Assert.True(a.IsSkill);
        Assert.False(b.IsArrow);
        var end = new WeaponFx(19,Cat.Level,0,"end",Cat.Speed,0,0,0,0,EffectKind.SkillEnd);
        Assert.True(WeaponFx.TryRead(end.Line,2,out var stopped));
        Assert.Equal((b.Owner,b.Speed),(stopped.Owner,stopped.Speed));
        Assert.NotEqual((a.Owner,a.Speed),(stopped.Owner,stopped.Speed));
    }

    [Fact]
    public void RejectsForeignTracksAndOutOfRangeSprites()
    {
        var style = Cat.Style!.Value;
        foreach (var fx in new[] { Cat with { Speed=200 }, Cat with { Speed=348 },
            Cat with { Curve=-1 }, Cat with { Curve=12 }, Cat with { OffsetX=0 },
            Cat with { Inner=-1 }, Cat with { SampleAt=0 }, Cat with { Trail=null },
            Cat with { Style=style with { Life=1001 } }, Cat with { Style=style with { Light=3 } },
            Cat with { Style=style with { BarY=-129 } },
            Cat with { Kind=EffectKind.Projectile,Curve=4,Speed=110 } })
            Assert.False(WeaponFx.TryRead(fx.Line,2,out _));
    }

    [Fact]
    public void SawOscillatesWithoutANewNetworkPacket()
    {
        var idle = Cat with { Id="flyingSaw", Style = Cat.Style!.Value with { Fraction=128,SawPhase=0 } };
        Assert.True(WeaponFx.TryRead(idle.Line,1,out var copy));
        var style = copy.Style!.Value;
        Assert.Equal(.5,style.X);
        Assert.Equal(.5,style.Y(0),5);
        Assert.Equal(-.5,style.Y(Math.PI/.4),5);
        Assert.False(WeaponFx.TryRead((idle with { Id="idle" }).Line,1,out _));
    }

    [Fact]
    public void ExplosionRadiusAndTetherAreBoundedSeparately()
    {
        var blast = new WeaponFx(1,"PrisonStart",0,"Blast",1000,0,0xffcc00,80,0,EffectKind.Blast,400,100);
        Assert.True(WeaponFx.TryRead(blast.Line,2,out var parsed));
        Assert.Equal(blast with { Owner=2 },parsed);
        foreach (var r in new[] { -40,0,481 })
            Assert.False(WeaponFx.TryRead((blast with { OffsetX=r }).Line,2,out _));
        var tether = blast with { Kind=EffectKind.PowerLink,OffsetX=-400 };
        Assert.True(WeaponFx.TryRead(tether.Line,2,out _));
        Assert.False(WeaponFx.TryRead((tether with { OffsetY=600 }).Line,2,out _));
    }
}
