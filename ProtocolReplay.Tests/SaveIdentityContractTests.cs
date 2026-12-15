using System.Reflection;
using DeadCellsMultiplayerMod.Tools;
using Xunit;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public sealed class SaveIdentityContractTests
{
    [Fact]
    public void ReleaseNumberDoesNotChangeTheSavedAssemblyIdentity()
    {
        Assert.Equal(new Version(1, 0, 0, 0), typeof(SaveTypeIdentity).Assembly.GetName().Version);
    }

    [Theory]
    [InlineData("0.8.74.0")]
    [InlineData("0.8.95.0")]
    [InlineData("1.0.0.0")]
    public void PreviousSaveAssemblyRequestsStillResolveToThisMod(string version)
    {
        var resolver = typeof(SaveTypeIdentity).GetMethod("Resolve", BindingFlags.NonPublic | BindingFlags.Static)!;
        var resolved = resolver.Invoke(null, [null,
            new ResolveEventArgs($"DeadCellsMultiplayerMod, Version={version}, Culture=neutral, PublicKeyToken=null")]);
        Assert.Same(typeof(SaveTypeIdentity).Assembly, resolved);
    }

    [Fact]
    public void SaveResolverDoesNotSubstituteUnrelatedGameAssemblies()
    {
        var resolver = typeof(SaveTypeIdentity).GetMethod("Resolve", BindingFlags.NonPublic | BindingFlags.Static)!;
        Assert.Null(resolver.Invoke(null, [null, new ResolveEventArgs("GameProxy, Version=1.0.0.0")]));
    }
}
