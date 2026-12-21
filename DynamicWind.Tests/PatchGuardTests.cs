// Unit tests for PatchGuard, which lets a patch that both sides apply attach only once per process.

using DynamicWind.Patches;
using Xunit;

namespace DynamicWind.Tests;

public class PatchGuardTests
{
    [Fact]
    public void TryClaim_SecondOwnerIsRefused()
    {
        const string key = "PatchGuardTests.SecondOwner";
        Assert.True(PatchGuard.TryClaim(key, "owner.a"));
        Assert.False(PatchGuard.TryClaim(key, "owner.b"));
        PatchGuard.Release("owner.a");
    }

    [Fact]
    public void Release_LetsTheNextOwnerClaimAgain()
    {
        const string key = "PatchGuardTests.Reclaim";
        Assert.True(PatchGuard.TryClaim(key, "owner.c"));
        PatchGuard.Release("owner.c");
        Assert.True(PatchGuard.TryClaim(key, "owner.c"));
        PatchGuard.Release("owner.c");
    }

    [Fact]
    public void Release_OnlyDropsClaimsOfThatOwner()
    {
        const string keyD = "PatchGuardTests.OwnerD";
        const string keyE = "PatchGuardTests.OwnerE";
        Assert.True(PatchGuard.TryClaim(keyD, "owner.d"));
        Assert.True(PatchGuard.TryClaim(keyE, "owner.e"));

        PatchGuard.Release("owner.d");

        Assert.True(PatchGuard.TryClaim(keyD, "owner.f"));
        Assert.False(PatchGuard.TryClaim(keyE, "owner.f"));
        PatchGuard.Release("owner.e");
        PatchGuard.Release("owner.f");
    }

    [Fact]
    public void Unclaim_DropsOneKeyAfterAFailedPatch()
    {
        const string key = "PatchGuardTests.Unclaim";
        Assert.True(PatchGuard.TryClaim(key, "owner.g"));
        PatchGuard.Unclaim(key, "owner.g");
        Assert.True(PatchGuard.TryClaim(key, "owner.h"));
        PatchGuard.Release("owner.h");
    }

    [Fact]
    public void Unclaim_IgnoresAnotherOwnersClaim()
    {
        const string key = "PatchGuardTests.UnclaimOther";
        Assert.True(PatchGuard.TryClaim(key, "owner.i"));
        PatchGuard.Unclaim(key, "owner.j");
        Assert.False(PatchGuard.TryClaim(key, "owner.j"));
        PatchGuard.Release("owner.i");
    }
}
