using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.Plans;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Plans;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Plans;

/// <summary>WAS-430: what each package includes, the gate over the tenant registry, and the one operation that changes a package.</summary>
public sealed class TenantPackageServiceTests : IDisposable
{
    private static readonly TenantPackageActor Admin = TenantPackageActor.CentralAdmin(Guid.Parse("43000000-0000-4000-8000-000000000001"));

    private readonly CentralTestDatabase _central = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _central.Dispose();

    [Theory]
    [InlineData(TenantPackage.Starter, false)]
    [InlineData(TenantPackage.Pro, true)]
    [InlineData(TenantPackage.Enterprise, true)]
    public void StarterLacksAllThree_ProAndEnterpriseHaveThem(TenantPackage package, bool included)
    {
        Assert.All(Enum.GetValues<PackageFeature>(), feature => Assert.Equal(included, package.Includes(feature)));
        Assert.Equal(package, TenantPackages.FromPlanCode(package.PlanCode()));
        Assert.False(package.Includes((PackageFeature)99));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("pro")]
    [InlineData("Platinum")]
    public void AnUnknownPlanCode_IsNoPackage(string? code) => Assert.Null(TenantPackages.FromPlanCode(code));

    /// <summary>The catalog names the same three packages, and only Starter and Pro can be bought online.</summary>
    [Fact]
    public void TheCatalog_NamesTheThreePackages()
    {
        var catalog = new WaslaPlanCatalog();

        Assert.Equal(Enum.GetValues<TenantPackage>().Select(p => p.PlanCode()), catalog.GetPublicPlans().Select(p => p.PlanCode));
        Assert.Equal(["Starter", "Pro"], catalog.GetPublicPlans().Where(p => catalog.IsSelfServicePlan(p.PlanCode)).Select(p => p.PlanCode));
    }

    [Fact]
    public async Task TheGate_ReadsThePackageEachTime_AndOnlyOfAnActiveOrdersTenant()
    {
        var alpha = _central.AddTenant("alpha").Id;
        var beta = _central.AddTenant("beta", planCode: "Starter").Id;
        var inactive = _central.AddTenant("inactive", isActive: false).Id;
        var pos = _central.AddTenant("pos").Id;
        await using (var db = _central.CreateContext())
        {
            db.Tenants.Single(t => t.Id == pos).Product = TenantProduct.Pos;
            await db.SaveChangesAsync(Ct);
        }

        await using var reader = _central.CreateContext();
        var gate = new PackageGate(reader);

        // A tenant stored without naming a package has Pro.
        Assert.Equal(TenantPackage.Pro, await gate.GetPackageAsync(alpha, Ct));
        Assert.Equal(TenantPackage.Starter, await gate.GetPackageAsync(beta, Ct));
        foreach (var unserved in new[] { inactive, pos, Guid.NewGuid(), Guid.Empty })
        {
            Assert.Null(await gate.GetPackageAsync(unserved, Ct));
            Assert.False(await gate.IncludesAsync(unserved, PackageFeature.Reports, Ct));
        }

        await SetAsync(alpha, TenantPackage.Starter);

        Assert.Equal(TenantPackage.Starter, await gate.GetPackageAsync(alpha, Ct));
        Assert.False(await gate.IncludesAsync(alpha, PackageFeature.AutomaticApproval, Ct));
    }

    [Fact]
    public async Task AChange_DownAndUp_IsRecordedWithItsAuthor_AndTouchesNoOtherTenant()
    {
        var alpha = _central.AddTenant("alpha").Id;
        var beta = _central.AddTenant("beta").Id;

        Assert.Equal(new TenantPackageResult(TenantPackageOutcome.Changed, "Restaurant alpha"), await SetAsync(alpha, TenantPackage.Starter));
        Assert.Equal(new TenantPackageResult(TenantPackageOutcome.Unchanged, "Restaurant alpha"), await SetAsync(alpha, TenantPackage.Starter));
        Assert.Equal(TenantPackageOutcome.Changed, (await SetAsync(alpha, TenantPackage.Pro)).Outcome);

        await using var db = _central.CreateContext();
        Assert.Equal(TenantPackage.Pro, db.Tenants.Single(t => t.Id == alpha).Package);
        Assert.Equal(TenantPackage.Pro, db.Tenants.Single(t => t.Id == beta).Package);
        Assert.Equal(
            [(alpha, TenantPackage.Pro, TenantPackage.Starter, TenantPackageActorKind.CentralAdmin, Admin.Id), (alpha, TenantPackage.Starter, TenantPackage.Pro, TenantPackageActorKind.CentralAdmin, Admin.Id)],
            db.TenantPackageChanges.OrderBy(c => c.Id).AsEnumerable().Select(c => (c.TenantId, c.Before, c.After, c.ActorKind, c.ActorId)));
    }

    [Fact]
    public async Task ARefusedChange_WritesNothing()
    {
        var pos = _central.AddTenant("pos").Id;
        await using (var db = _central.CreateContext())
        {
            db.Tenants.Single(t => t.Id == pos).Product = TenantProduct.Pos;
            await db.SaveChangesAsync(Ct);
        }

        Assert.Equal(TenantPackageOutcome.NotOrdersTenant, (await SetAsync(pos, TenantPackage.Starter)).Outcome);
        Assert.Equal(TenantPackageOutcome.TenantNotFound, (await SetAsync(Guid.NewGuid(), TenantPackage.Starter)).Outcome);
        Assert.Equal(TenantPackageOutcome.InvalidPackage, (await SetAsync(pos, (TenantPackage)9)).Outcome);

        await using var check = _central.CreateContext();
        Assert.Empty(check.TenantPackageChanges);
        Assert.Equal(TenantPackage.Pro, check.Tenants.Single().Package);
    }

    private async Task<TenantPackageResult> SetAsync(Guid tenantId, TenantPackage package)
    {
        await using CentralDbContext db = _central.CreateContext();
        return await new TenantPackageService(db, TimeProvider.System, NullLogger<TenantPackageService>.Instance).SetAsync(tenantId, package, Admin, Ct);
    }
}
