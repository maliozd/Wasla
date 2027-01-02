using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Admin;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Options;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Services;

namespace Wasla.UnitTests.Admin;

/// <summary>
/// Tests provisioning orchestration using an isolated fake for tenant database creation,
/// migration, and tenant-owner persistence.
/// </summary>
public sealed class PendingRegistrationProvisioningServiceTests : IDisposable
{
    private readonly CentralDbContext _db;

    public PendingRegistrationProvisioningServiceTests()
    {
        var options = new DbContextOptionsBuilder<CentralDbContext>()
            .UseSqlite($"Data Source={Guid.NewGuid():N}.db")
            .Options;
        _db = new CentralDbContext(options);
        _db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _db.Database.EnsureDeleted();
        _db.Dispose();
    }

    [Fact]
    public async Task ProvisionAsync_NotFound_ReturnsNotFound()
    {
        var service = BuildService();

        var result = await service.ProvisionAsync(Guid.NewGuid(), ct: TestContext.Current.CancellationToken);

        Assert.Equal(ProvisioningOutcome.NotFound, result.Outcome);
        Assert.False(result.IsSuccess);
    }

    [Fact]
    public async Task ProvisionAsync_UnpaidRegistration_ReturnsNotEligible()
    {
        var reg = SeedRegistration(PendingRegistrationStatus.AwaitingPayment, "slug1");
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var service = BuildService();

        var result = await service.ProvisionAsync(reg.Id, ct: TestContext.Current.CancellationToken);

        Assert.Equal(ProvisioningOutcome.NotEligible, result.Outcome);
        Assert.False(result.IsSuccess);
    }

    [Fact]
    public async Task ProvisionAsync_DraftRegistration_ReturnsNotEligible()
    {
        var reg = SeedRegistration(PendingRegistrationStatus.Draft, "slug2");
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var service = BuildService();

        var result = await service.ProvisionAsync(reg.Id, ct: TestContext.Current.CancellationToken);

        Assert.Equal(ProvisioningOutcome.NotEligible, result.Outcome);
    }

    [Fact]
    public async Task ProvisionAsync_CancelledRegistration_ReturnsNotEligible()
    {
        var reg = SeedRegistration(PendingRegistrationStatus.Cancelled, "slug3");
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var service = BuildService();

        var result = await service.ProvisionAsync(reg.Id, ct: TestContext.Current.CancellationToken);

        Assert.Equal(ProvisioningOutcome.NotEligible, result.Outcome);
    }

    [Fact]
    public async Task ProvisionAsync_ExpiredRegistration_ReturnsNotEligible()
    {
        var reg = SeedRegistration(PendingRegistrationStatus.Expired, "expiredslug");
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var service = BuildService();

        var result = await service.ProvisionAsync(reg.Id, ct: TestContext.Current.CancellationToken);

        Assert.Equal(ProvisioningOutcome.NotEligible, result.Outcome);
    }

    [Fact]
    public async Task ProvisionAsync_AlreadyProvisioned_WithExistingTenant_ReturnsAlreadyProvisioned()
    {
        var tenantId = Guid.NewGuid();
        var tenant = SeedTenant(tenantId, "slug4");
        var reg = SeedRegistration(PendingRegistrationStatus.Provisioned, "slug4");
        reg.TenantId = tenantId;
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var service = BuildService();

        var result = await service.ProvisionAsync(reg.Id, ct: TestContext.Current.CancellationToken);

        Assert.Equal(ProvisioningOutcome.AlreadyProvisioned, result.Outcome);
        Assert.True(result.IsSuccess);
        Assert.Equal(tenantId, result.TenantId);
    }

    [Fact]
    public async Task ProvisionAsync_AlreadyProvisioned_MissingTenant_WithoutForce_ReturnsNotEligible()
    {
        var reg = SeedRegistration(PendingRegistrationStatus.Provisioned, "slug5");
        reg.TenantId = Guid.NewGuid(); // linked but the tenant doesn't exist in DB
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var service = BuildService();

        var result = await service.ProvisionAsync(reg.Id, force: false, ct: TestContext.Current.CancellationToken);

        Assert.Equal(ProvisioningOutcome.NotEligible, result.Outcome);
    }

    [Fact]
    public async Task ProvisionAsync_PaymentSucceeded_WithLinkedTenant_FixesStatus_ReturnsAlreadyProvisioned()
    {
        var tenantId = Guid.NewGuid();
        SeedTenant(tenantId, "slug6");
        var reg = SeedRegistration(PendingRegistrationStatus.PaymentSucceeded, "slug6");
        reg.TenantId = tenantId;
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var service = BuildService();

        var result = await service.ProvisionAsync(reg.Id, ct: TestContext.Current.CancellationToken);

        Assert.Equal(ProvisioningOutcome.AlreadyProvisioned, result.Outcome);
        Assert.True(result.IsSuccess);

        // Verify status was fixed
        var updated = await _db.PendingRegistrations.FindAsync([reg.Id], TestContext.Current.CancellationToken);
        Assert.Equal(PendingRegistrationStatus.Provisioned, updated!.Status);
    }

    [Fact]
    public async Task ProvisionAsync_PaymentSucceeded_MissingRequiredField_ReturnsValidationError()
    {
        var reg = SeedRegistration(PendingRegistrationStatus.PaymentSucceeded, "slug7");
        reg.BusinessName = ""; // missing required field
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var service = BuildService();

        var result = await service.ProvisionAsync(reg.Id, ct: TestContext.Current.CancellationToken);

        Assert.Equal(ProvisioningOutcome.ValidationError, result.Outcome);
    }

    [Fact]
    public async Task ProvisionAsync_PaymentSucceeded_SlugConflict_ReturnsValidationError()
    {
        SeedTenant(Guid.NewGuid(), "conflictslug");
        var reg = SeedRegistration(PendingRegistrationStatus.PaymentSucceeded, "conflictslug");
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var service = BuildService();

        var result = await service.ProvisionAsync(reg.Id, ct: TestContext.Current.CancellationToken);

        Assert.Equal(ProvisioningOutcome.ValidationError, result.Outcome);
    }

    [Fact]
    public async Task ProvisionAsync_PaymentSucceeded_DatabaseNameConflict_ReturnsValidationError()
    {
        SeedTenant(Guid.NewGuid(), "existingdbslug");
        var reg = SeedRegistration(PendingRegistrationStatus.PaymentSucceeded, "newslug");
        reg.DatabaseName = "Wasla_existingdbslug";
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var service = BuildService();

        var result = await service.ProvisionAsync(reg.Id, ct: TestContext.Current.CancellationToken);

        Assert.Equal(ProvisioningOutcome.ValidationError, result.Outcome);
    }

    [Fact]
    public async Task ProvisionAsync_PaymentSucceeded_ProvisionsSuccessfully()
    {
        var operations = new FakeTenantDatabaseProvisioningOperations();
        var secret = new FakeSecretManager();
        var reg = SeedRegistration(PendingRegistrationStatus.PaymentSucceeded, "successslug");
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var service = BuildService(operations, secret);

        var result = await service.ProvisionAsync(reg.Id, ct: TestContext.Current.CancellationToken);

        Assert.Equal(ProvisioningOutcome.Success, result.Outcome);
        Assert.True(result.IsSuccess);
        Assert.NotNull(result.TenantId);
        Assert.Equal("Business successslug", result.TenantName);
        Assert.Equal("successslug.app.wasla.local", result.TenantDomain);

        var tenant = await _db.Tenants.SingleAsync(TestContext.Current.CancellationToken);
        Assert.Equal(result.TenantId, tenant.Id);
        Assert.Equal("successslug", tenant.Slug);
        Assert.Equal("successslug.app.wasla.local", tenant.PrimaryDomain);
        Assert.Equal("Wasla_successslug", tenant.DatabaseName);
        Assert.Equal("encrypted_base64", tenant.EncryptedConnectionString);
        Assert.Equal(1, tenant.EncryptionKeyVersion);

        var updated = await _db.PendingRegistrations.FindAsync([reg.Id], TestContext.Current.CancellationToken);
        Assert.NotNull(updated);
        Assert.Equal(PendingRegistrationStatus.Provisioned, updated!.Status);
        Assert.Equal(tenant.Id, updated.TenantId);
        Assert.NotNull(updated.ProvisionedAtUtc);

        var membership = await _db.TenantMemberships.SingleAsync(TestContext.Current.CancellationToken);
        Assert.Equal(tenant.Id, membership.TenantId);
        Assert.Equal("starter", membership.PlanCode);
        Assert.Equal("monthly", membership.BillingPeriod);
        Assert.Equal(reg.OwnerEmail, membership.OwnerEmail);
        Assert.Equal(MembershipStatus.Trial, membership.Status);
        Assert.NotNull(membership.TrialEndsAt);
        // The contact fields of the business.
        Assert.Equal("+905551112233", membership.BusinessPhone);
        Assert.Equal("Istanbul", membership.City);
        Assert.Equal("TR", membership.Country);

        Assert.Equal(1, operations.CallCount);
        Assert.Equal(1, operations.OwnerCreateAttempts);
        Assert.Equal("Wasla_successslug", operations.DatabaseNames.Single());
        Assert.Single(secret.EncryptedPlaintexts);
        Assert.Contains("Wasla_successslug", secret.EncryptedPlaintexts.Single(), StringComparison.Ordinal);

        var resultText = string.Join("|", result.Outcome, result.Message, result.TenantId, result.TenantName, result.TenantDomain);
        Assert.DoesNotContain(reg.PasswordHash, resultText, StringComparison.Ordinal);
        Assert.DoesNotContain("Data Source", resultText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("encrypted_base64", resultText, StringComparison.Ordinal);
        Assert.DoesNotContain("token", resultText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret", resultText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ProvisionAsync_DuplicateInvocation_ReturnsAlreadyProvisionedWithoutCreatingAgain()
    {
        var operations = new FakeTenantDatabaseProvisioningOperations();
        var reg = SeedRegistration(PendingRegistrationStatus.PaymentSucceeded, "dupeslug");
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var service = BuildService(operations);

        var first = await service.ProvisionAsync(reg.Id, ct: TestContext.Current.CancellationToken);
        var second = await service.ProvisionAsync(reg.Id, ct: TestContext.Current.CancellationToken);

        Assert.Equal(ProvisioningOutcome.Success, first.Outcome);
        Assert.Equal(ProvisioningOutcome.AlreadyProvisioned, second.Outcome);
        Assert.True(second.IsSuccess);
        Assert.Equal(first.TenantId, second.TenantId);
        Assert.Equal(1, await _db.Tenants.CountAsync(TestContext.Current.CancellationToken));
        Assert.Equal(1, await _db.TenantMemberships.CountAsync(TestContext.Current.CancellationToken));
        Assert.Equal(1, operations.CallCount);
        Assert.Equal(1, operations.OwnerCreateAttempts);
    }

    [Fact]
    public async Task ProvisionAsync_TenantDatabaseFailure_ReturnsSafeFailure()
    {
        var operations = new FakeTenantDatabaseProvisioningOperations
        {
            ExceptionToThrow = new InvalidOperationException("tenant db failed with password=super-secret")
        };
        var reg = SeedRegistration(PendingRegistrationStatus.PaymentSucceeded, "failureslug");
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var service = BuildService(operations);

        var result = await service.ProvisionAsync(reg.Id, ct: TestContext.Current.CancellationToken);

        Assert.Equal(ProvisioningOutcome.Failed, result.Outcome);
        Assert.False(result.IsSuccess);
        Assert.Contains("tenant db failed", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(reg.PasswordHash, result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("super-secret", result.Message, StringComparison.Ordinal);
        Assert.Equal(0, await _db.Tenants.CountAsync(TestContext.Current.CancellationToken));
        Assert.Equal(0, await _db.TenantMemberships.CountAsync(TestContext.Current.CancellationToken));
    }

    // --- WAS-93: fail closed on existing or reserved databases ---------------------------------------

    [Theory]
    [InlineData("main")] // The CentralDb catalog of this SQLite fixture.
    [InlineData("MAIN")]
    [InlineData("master")]
    [InlineData("tempdb")]
    [InlineData("msdb")]
    [InlineData("model")]
    public async Task ProvisionAsync_CentralDbOrSystemDatabaseName_IsRefusedBeforeAnyDatabaseWork(string databaseName)
    {
        var operations = new FakeTenantDatabaseProvisioningOperations();
        var reg = SeedRegistration(PendingRegistrationStatus.PaymentSucceeded, "reservedname");
        reg.DatabaseName = databaseName;
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var service = BuildService(operations);

        var result = await service.ProvisionAsync(reg.Id, ct: TestContext.Current.CancellationToken);

        Assert.Equal(ProvisioningOutcome.ValidationError, result.Outcome);
        Assert.Equal(0, operations.CallCount);
        Assert.Equal(0, await _db.Tenants.CountAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ProvisionAsync_PreExistingUnownedDatabase_FailsWithoutWritingCentralDb()
    {
        var operations = new FakeTenantDatabaseProvisioningOperations
        {
            // What SqlServerTenantDatabases.ClaimAsync raises for a database without this registration's marker.
            ExceptionToThrow = new TenantDatabaseOwnershipException("Wasla_unowned")
        };
        var reg = SeedRegistration(PendingRegistrationStatus.PaymentSucceeded, "unowned");
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var service = BuildService(operations);

        var result = await service.ProvisionAsync(reg.Id, ct: TestContext.Current.CancellationToken);

        Assert.Equal(ProvisioningOutcome.Failed, result.Outcome);
        Assert.Contains("will not adopt", result.Message, StringComparison.Ordinal);
        Assert.Equal(0, await _db.Tenants.CountAsync(TestContext.Current.CancellationToken));
        Assert.Equal(0, await _db.TenantMemberships.CountAsync(TestContext.Current.CancellationToken));
        var stored = await _db.PendingRegistrations.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);
        Assert.Equal(PendingRegistrationStatus.PaymentSucceeded, stored.Status);
        Assert.Null(stored.TenantId);
    }

    [Fact]
    public async Task ProvisionAsync_PaidRegistrationPastOriginalExpiry_StillProvisions()
    {
        var reg = SeedRegistration(PendingRegistrationStatus.PaymentSucceeded, "latepaid");
        reg.ExpiresAtUtc = DateTime.UtcNow.AddDays(-30);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var service = BuildService();

        var result = await service.ProvisionAsync(reg.Id, ct: TestContext.Current.CancellationToken);

        Assert.Equal(ProvisioningOutcome.Success, result.Outcome);
    }

    [Fact]
    public async Task ProvisionAsync_AnotherPaidRegistrationPastExpiry_StillReservesTheSlug()
    {
        var holder = SeedRegistration(PendingRegistrationStatus.PaymentSucceeded, "heldslug");
        holder.ExpiresAtUtc = DateTime.UtcNow.AddDays(-30);
        var reg = SeedRegistration(PendingRegistrationStatus.PaymentSucceeded, "heldslug");
        reg.DatabaseName = "Wasla_other";
        reg.OwnerEmail = "other@test.com";
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var operations = new FakeTenantDatabaseProvisioningOperations();
        var service = BuildService(operations);

        var result = await service.ProvisionAsync(reg.Id, ct: TestContext.Current.CancellationToken);

        Assert.Equal(ProvisioningOutcome.ValidationError, result.Outcome);
        Assert.Equal(0, operations.CallCount);
    }

    [Fact]
    public async Task ProvisionAsync_DatabaseNameOfACancelledRegistration_IsNotReused()
    {
        var earlier = SeedRegistration(PendingRegistrationStatus.Cancelled, "cancelledslug");
        earlier.DatabaseName = "Wasla_shared";
        var reg = SeedRegistration(PendingRegistrationStatus.PaymentSucceeded, "newcomer");
        reg.DatabaseName = "Wasla_shared";
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var operations = new FakeTenantDatabaseProvisioningOperations();
        var service = BuildService(operations);

        var result = await service.ProvisionAsync(reg.Id, ct: TestContext.Current.CancellationToken);

        Assert.Equal(ProvisioningOutcome.ValidationError, result.Outcome);
        Assert.Equal(0, operations.CallCount);
    }

    [Fact]
    public async Task TenantsDatabaseName_IsUnique()
    {
        SeedTenant(Guid.NewGuid(), "first");
        var second = SeedTenant(Guid.NewGuid(), "second");
        second.DatabaseName = "Wasla_first";

        await Assert.ThrowsAsync<DbUpdateException>(() => _db.SaveChangesAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ProvisionAsync_FailureAtTheLastCentralDbWrite_LeavesNoTenantOrMembershipRow()
    {
        var reg = SeedRegistration(PendingRegistrationStatus.PaymentSucceeded, "atomic");
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var connectionString = _db.Database.GetConnectionString()!;
        var operations = new FakeTenantDatabaseProvisioningOperations
        {
            // The registration row disappears while its database is prepared, so its final status update fails after
            // the tenant and membership rows were written in the same transaction.
            OnProvision = () =>
            {
                using var other = new CentralDbContext(new DbContextOptionsBuilder<CentralDbContext>().UseSqlite(connectionString).Options);
                other.PendingRegistrations.Where(r => r.Id == reg.Id).ExecuteDelete();
            }
        };
        var service = BuildService(operations);

        var result = await service.ProvisionAsync(reg.Id, ct: TestContext.Current.CancellationToken);

        Assert.Equal(ProvisioningOutcome.Failed, result.Outcome);
        Assert.Equal(0, await _db.Tenants.AsNoTracking().CountAsync(TestContext.Current.CancellationToken));
        Assert.Equal(0, await _db.TenantMemberships.AsNoTracking().CountAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ProvisionAsync_PilotInvited_PreparesTheTenantWithoutOwnerOrPayment()
    {
        var reg = SeedRegistration(PendingRegistrationStatus.PilotInvited, "pilot1");
        // A pilot registration has no owner email, password or business phone until the invited owner completes the form.
        reg.OwnerEmail = string.Empty;
        reg.PasswordHash = string.Empty;
        reg.BusinessPhone = string.Empty;
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var operations = new FakeTenantDatabaseProvisioningOperations();
        var service = BuildService(operations);

        var result = await service.ProvisionAsync(reg.Id, ct: TestContext.Current.CancellationToken);

        Assert.Equal(ProvisioningOutcome.Success, result.Outcome);
        Assert.Equal([false], operations.CreateOwnerRequests);
        _db.ChangeTracker.Clear();
        var tenant = await _db.Tenants.SingleAsync(t => t.Id == result.TenantId, TestContext.Current.CancellationToken);
        Assert.NotEqual(TenantBillingPaymentStatus.Paid, tenant.BillingPaymentStatus);
        Assert.NotEqual(SubscriptionStatus.Trialing, tenant.SubscriptionStatus);
        var membership = await _db.TenantMemberships.SingleAsync(m => m.TenantId == tenant.Id, TestContext.Current.CancellationToken);
        Assert.Equal((MembershipStatus.Active, (DateTime?)null), (membership.Status, membership.TrialEndsAt));
        Assert.Null(membership.OwnerEmail);
        var stored = await _db.PendingRegistrations.SingleAsync(r => r.Id == reg.Id, TestContext.Current.CancellationToken);
        Assert.Equal((PendingRegistrationStatus.Provisioned, tenant.Id), (stored.Status, stored.TenantId!.Value));
        Assert.Empty(await _db.BillingSubscriptions.ToListAsync(TestContext.Current.CancellationToken));
        Assert.Empty(await _db.BillingPayments.ToListAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ProvisionAsync_PaidRegistration_StillCreatesItsOwner()
    {
        var reg = SeedRegistration(PendingRegistrationStatus.PaymentSucceeded, "paid1");
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var operations = new FakeTenantDatabaseProvisioningOperations();

        var result = await BuildService(operations).ProvisionAsync(reg.Id, ct: TestContext.Current.CancellationToken);

        Assert.Equal(ProvisioningOutcome.Success, result.Outcome);
        Assert.Equal([true], operations.CreateOwnerRequests);
        _db.ChangeTracker.Clear();
        Assert.Equal(TenantBillingPaymentStatus.Paid, (await _db.Tenants.SingleAsync(TestContext.Current.CancellationToken)).BillingPaymentStatus);
    }

    /// <summary>WAS-430: the tenant gets the package its registration named; a value no package has any more becomes Pro.</summary>
    [Theory]
    [InlineData("Starter", TenantPackage.Starter)]
    [InlineData("Pro", TenantPackage.Pro)]
    [InlineData("Enterprise", TenantPackage.Enterprise)]
    [InlineData("Platinum", TenantPackage.Pro)]
    public async Task ProvisionAsync_GivesTheTenantThePackageOfItsPlan(string planCode, TenantPackage package)
    {
        var ct = TestContext.Current.CancellationToken;
        var reg = SeedRegistration(PendingRegistrationStatus.PaymentSucceeded, "package");
        reg.PlanCode = planCode;
        await _db.SaveChangesAsync(ct);

        var result = await BuildService().ProvisionAsync(reg.Id, ct: ct);

        Assert.Equal(ProvisioningOutcome.Success, result.Outcome);
        Assert.Equal(package, await _db.Tenants.AsNoTracking().Where(t => t.Id == result.TenantId).Select(t => t.Package).SingleAsync(ct));
        Assert.False(await _db.TenantPackageChanges.AnyAsync(ct));
    }

    /// <summary>WAS-410: "yes" at signup opens the own order page with the tenant and is recorded once; a retry changes nothing.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProvisionAsync_TheSignupAnswer_OpensTheOwnOrderPage_Once(bool wants)
    {
        var ct = TestContext.Current.CancellationToken;
        var reg = SeedRegistration(PendingRegistrationStatus.PaymentSucceeded, "ownchannel");
        reg.WantsOwnChannel = wants;
        await _db.SaveChangesAsync(ct);

        var result = await BuildService().ProvisionAsync(reg.Id, ct: ct);

        Assert.Equal(ProvisioningOutcome.Success, result.Outcome);
        await AssertOpenedAsync();
        // Provisioned again, and once more with its status lost.
        foreach (var status in new[] { PendingRegistrationStatus.Provisioned, PendingRegistrationStatus.PaymentSucceeded })
        {
            reg.Status = status;
            await _db.SaveChangesAsync(ct);
            Assert.Equal(ProvisioningOutcome.AlreadyProvisioned, (await BuildService().ProvisionAsync(reg.Id, ct: ct)).Outcome);
            await AssertOpenedAsync();
        }

        async Task AssertOpenedAsync()
        {
            Assert.Equal(wants, await _db.Tenants.AsNoTracking().Where(t => t.Id == result.TenantId).Select(t => t.HasOwnChannel).SingleAsync(ct));
            var changes = await _db.OwnChannelRightChanges.AsNoTracking().ToListAsync(ct);
            Assert.Equal(wants ? 1 : 0, changes.Count);
            Assert.All(changes, c => Assert.Equal((result.TenantId!.Value, true, null, null), (c.TenantId, c.Granted, c.AdminUserId, c.UserId)));
            Assert.False(await _db.OwnChannelRequests.AnyAsync(ct));
        }
    }

    private PendingRegistrationProvisioningService BuildService(
        FakeTenantDatabaseProvisioningOperations? operations = null,
        FakeSecretManager? secret = null)
    {
        var opts = Options.Create(new TenantOnboardingOptions
        {
            SqlAuth = "trusted",
            TrialDays = 14
        });
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["TenantDb:ServerInstance"] = "(localdb)\\MSSQLLocalDB" })
            .Build();
        var logger = NullLogger<PendingRegistrationProvisioningService>.Instance;
        var sp = new FakeServiceProvider();
        return new PendingRegistrationProvisioningService(
            _db,
            secret ?? new FakeSecretManager(),
            opts,
            config,
            sp,
            operations ?? new FakeTenantDatabaseProvisioningOperations(),
            logger);
    }

    private PendingRegistration SeedRegistration(PendingRegistrationStatus status, string slug)
    {
        var reg = new PendingRegistration
        {
            Id = Guid.NewGuid(),
            Status = status,
            Slug = slug,
            BusinessName = $"Business {slug}",
            PrimaryDomain = $"{slug}.app.wasla.local",
            DatabaseName = $"Wasla_{slug}",
            BusinessPhone = "+905551112233",
            Country = "TR",
            City = "Istanbul",
            District = "Kadikoy",
            OwnerFullName = "Test Owner",
            OwnerEmail = $"{slug}@test.com",
            PasswordHash = "hash",
            PlanCode = "starter",
            BillingPeriod = "monthly",
            CreatedAtUtc = DateTime.UtcNow
        };
        _db.PendingRegistrations.Add(reg);
        return reg;
    }

    private Tenant SeedTenant(Guid id, string slug)
    {
        var tenant = new Tenant
        {
            Id = id,
            Name = $"Tenant {slug}",
            Slug = slug,
            PrimaryDomain = $"{slug}.app.wasla.local",
            DatabaseName = $"Wasla_{slug}",
            EncryptedConnectionString = "enc",
            EncryptionKeyVersion = 1,
            IsActive = true,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        _db.Tenants.Add(tenant);
        return tenant;
    }

    private sealed class FakeSecretManager : Wasla.Application.Abstractions.Security.ISecretManager
    {
        public List<string> EncryptedPlaintexts { get; } = new();

        public Task<(string EncryptedBase64, int KeyVersion)> EncryptAsync(string plaintext, CancellationToken ct)
        {
            EncryptedPlaintexts.Add(plaintext);
            return Task.FromResult(("encrypted_base64", 1));
        }

        public Task<string> DecryptAsync(string encryptedBase64, int keyVersion, CancellationToken ct)
            => Task.FromResult("decrypted");
    }

    private sealed class FakeTenantDatabaseProvisioningOperations : ITenantDatabaseProvisioningOperations
    {
        public int CallCount { get; private set; }
        public int OwnerCreateAttempts { get; private set; }
        public List<bool> CreateOwnerRequests { get; } = new();
        public List<string> DatabaseNames { get; } = new();
        public Exception? ExceptionToThrow { get; set; }
        public Action? OnProvision { get; set; }

        public Task<TenantDatabaseProvisioningWork> ProvisionAsync(
            PendingRegistration registration,
            string server,
            string sqlAuth,
            string databaseName,
            bool createOwner,
            CancellationToken ct)
        {
            CallCount++;
            DatabaseNames.Add(databaseName);
            CreateOwnerRequests.Add(createOwner);
            OnProvision?.Invoke();

            if (ExceptionToThrow is not null)
                throw ExceptionToThrow;

            OwnerCreateAttempts++;
            return Task.FromResult(new TenantDatabaseProvisioningWork(
                $"Data Source={server};Initial Catalog={databaseName};Integrated Security=True",
                DateTime.UtcNow,
                OwnerCreated: true));
        }
    }

    private sealed class FakeServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }
}
