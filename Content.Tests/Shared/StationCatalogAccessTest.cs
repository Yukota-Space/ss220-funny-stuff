using Content.Shared.SS220.Discord;
using Content.Shared.SS220.Shlepovend;
using NUnit.Framework;

#pragma warning disable RA0039 // SS220-build-fix: unit tests use synthetic prototype data directly

namespace Content.Tests.Shared;

[TestFixture]
public sealed class StationCatalogAccessTest
{
    private static readonly SponsorTier[] NoRoles = [];

    [Test]
    public void PublicCatalogNeedsNoLinkedAccount()
    {
        var catalog = new ShlepaRewardGroupPrototype { PublicCatalog = true };
        Assert.That(SharedShlepovendSystem.CanUseGroup(catalog, NoRoles), Is.True);
        Assert.That(SharedShlepovendSystem.CanUseGroup(new ShlepaRewardGroupPrototype(), NoRoles), Is.False);
    }

    [TestCase(SponsorTier.Mentor, false)]
    [TestCase(SponsorTier.CriticalMassShlopa, false)]
    [TestCase(SponsorTier.None, false)]
    [TestCase(SponsorTier.Moderator, true)]
    public void StaffCatalogRequiresTheExactRole(SponsorTier supplied, bool expected)
    {
        var catalog = new ShlepaRewardGroupPrototype
        {
            PublicCatalog = true,
            RequiredRole = SponsorTier.Moderator,
        };

        Assert.That(SharedShlepovendSystem.CanUseGroup(catalog, [supplied]), Is.EqualTo(expected));
    }

    [Test]
    public void PublicCatalogRetainsJobRestrictions()
    {
        var catalog = new ShlepaRewardGroupPrototype { PublicCatalog = true };
        catalog.RequiredJobs["Uniform"] = ["Captain"];

        Assert.That(SharedShlepovendSystem.IsJobAllowed(catalog, "Uniform", null), Is.False);
        Assert.That(SharedShlepovendSystem.IsJobAllowed(catalog, "Uniform", "Assistant"), Is.False);
        Assert.That(SharedShlepovendSystem.IsJobAllowed(catalog, "Uniform", "Captain"), Is.True);
        Assert.That(SharedShlepovendSystem.IsJobAllowed(catalog, "Hat", null), Is.True);
    }
}
