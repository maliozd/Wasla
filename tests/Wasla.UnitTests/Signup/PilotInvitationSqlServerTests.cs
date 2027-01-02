using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Onboarding.PilotInvitations;
using Wasla.Application.Abstractions.Onboarding.RegistrationDrafts;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Options;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Plans;
using Wasla.Infrastructure.Services;
using Wasla.Infrastructure.Sms;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Signup;

/// <summary>
/// Pilot invitations on a real SQL Server CentralDb (a throwaway <c>Wasla_SignupTest_</c> database from
/// <see cref="SqlServerSignupDatabase"/>): completions of one invitation sent at once from separate connection pools, as
/// separate Web processes would, activate one owner; and the <c>AddPilotInvitations</c> rollback guard. The tenant
/// database is SQLite: the contested row is the invitation in CentralDb. All values are fake.
/// </summary>
public sealed class PilotInvitationSqlServerTests : IClassFixture<SqlServerSignupDatabase>, IDisposable
{
    private const string Migration = "_AddPilotInvitations";
    private const string Password = "Fake-pilot-pass-1";

    private readonly SqlServerSignupDatabase _db;
    private readonly RecordingTenantDbFactory _tenants = new();

    public PilotInvitationSqlServerTests(SqlServerSignupDatabase db) => _db = db;

    public void Dispose() => _tenants.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CompletionsSentAtOnceFromSeparatePools_ActivateOneOwner()
    {
        var (token, tenantId, reference) = await PreparedInvitationAsync("race-burger");
        var drafts = new List<Guid>();
        for (var i = 0; i < 6; i++)
        {
            await using var setup = _db.Open("Setup");
            var opened = await Invitations(setup).OpenAsync(token, null, Ct);
            Assert.Equal(PilotInvitationOpenOutcome.Opened, opened.Outcome);
            await SaveSectionsAsync(opened.DraftId!.Value, reference, $"owner{i}@race.test");
            drafts.Add(opened.DraftId.Value);
        }

        using var start = new Barrier(drafts.Count);
        var results = await Task.WhenAll(drafts.Select((draftId, i) => Task.Run(async () =>
        {
            await using var db = _db.Open($"Caller{i}");
            var service = Drafts(db);
            await db.Database.OpenConnectionAsync(Ct);
            start.SignalAndWait(TimeSpan.FromSeconds(60), Ct);
            return await service.SubmitAsync(draftId, null, Ct);
        }, Ct)));

        Assert.Single(results, r => r.Succeeded);
        Assert.Equal(drafts.Count - 1, results.Count(r => r.ErrorCode == SignupErrorCodes.InvitationUsed));
        await using (var tenantDb = await _tenants.CreateAsync(tenantId, Ct))
            Assert.Single(await tenantDb.AppUsers.ToListAsync(Ct));
        await using var check = _db.Open();
        var invitation = await check.PilotInvitations.AsNoTracking().SingleAsync(i => i.PendingRegistrationId == reference.RegistrationId, Ct);
        Assert.NotNull(invitation.CompletedAtUtc);
        Assert.Single(await check.RegistrationDrafts.AsNoTracking().Where(d => d.PendingRegistrationId == reference.RegistrationId).ToListAsync(Ct));
        Assert.False(await check.BillingSubscriptions.AnyAsync(Ct));
    }

    [Fact]
    public async Task CreationsOfOneAddressSentAtOnce_CreateOneInvitation()
    {
        await CreateAsync("seed-reference");
        const int callers = 6;
        using var start = new Barrier(callers);
        var results = await Task.WhenAll(Enumerable.Range(0, callers).Select(i => Task.Run(async () =>
        {
            await using var db = _db.Open($"Creator{i}");
            await db.Database.OpenConnectionAsync(Ct);
            start.SignalAndWait(TimeSpan.FromSeconds(60), Ct);
            return await Invitations(db).CreateAsync(new PilotInvitationRequest(
                "same-burger", "Same Burger", "Same Owner", "Sakarya", "Akyazı", null, null, null, null, "Pro",
                TimeSpan.FromDays(7)), Ct);
        }, Ct)));

        Assert.Single(results, r => r.Succeeded);
        Assert.Equal(callers - 1, results.Count(r => r.Outcome == PilotInvitationCreateOutcome.SlugUnavailable));
        await using var check = _db.Open();
        Assert.Single(await check.PendingRegistrations.AsNoTracking().Where(r => r.Slug == "same-burger").ToListAsync(Ct));
    }

    [Fact]
    public async Task Rollback_RefusesWhileAPilotInvitationExists_AndWorksOnceItIsRemoved()
    {
        await using var db = _db.Open("Setup");
        var migrations = db.Database.GetMigrations().ToList();
        var pilot = migrations.Single(m => m.EndsWith(Migration, StringComparison.Ordinal));
        var previous = migrations[migrations.IndexOf(pilot) - 1];
        var migrator = db.GetService<IMigrator>();
        await CreateAsync("rollback-burger");

        var refused = await Assert.ThrowsAsync<SqlException>(() => migrator.MigrateAsync(previous, Ct));
        Assert.Equal(50901, refused.Number);
        Assert.Contains(pilot, await db.Database.GetAppliedMigrationsAsync(Ct));

        await db.RegistrationDrafts.Where(d => d.PilotInvitationId != null).ExecuteDeleteAsync(Ct);
        await db.PilotInvitations.ExecuteDeleteAsync(Ct);
        // Still refused: a PilotInvited registration is a status the previous build does not know.
        refused = await Assert.ThrowsAsync<SqlException>(() => migrator.MigrateAsync(previous, Ct));
        Assert.Equal(50901, refused.Number);

        await db.PendingRegistrations.Where(r => r.Status == PendingRegistrationStatus.PilotInvited).ExecuteDeleteAsync(Ct);
        await migrator.MigrateAsync(previous, Ct);
        Assert.DoesNotContain(pilot, await db.Database.GetAppliedMigrationsAsync(Ct));
        Assert.Equal(0, await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM sys.tables WHERE name = 'PilotInvitations'").SingleAsync(Ct));

        await migrator.MigrateAsync(null, Ct);
        Assert.Empty(await db.Database.GetPendingMigrationsAsync(Ct));
    }

    // --- Helpers ------------------------------------------------------------------------------------

    private sealed record Reference(Guid RegistrationId, int CityId, int DistrictId);

    private async Task<(string Token, Guid TenantId, Reference Reference)> PreparedInvitationAsync(string slug)
    {
        var (created, cityId, districtId) = await CreateAsync(slug);
        var tenantId = Guid.NewGuid();
        _tenants.CreateTenantDatabase(tenantId);
        await using var db = _db.Open("Setup");
        db.Tenants.Add(new Tenant
        {
            Id = tenantId,
            Name = "Race Burger",
            Slug = slug,
            PrimaryDomain = created.PrimaryDomain!,
            DatabaseName = "Wasla_RaceBurger_" + tenantId.ToString("N")[..12],
            EncryptedConnectionString = "not-used",
            IsActive = true
        });
        await db.SaveChangesAsync(Ct);
        var registration = await db.PendingRegistrations.SingleAsync(r => r.Id == created.RegistrationId, Ct);
        registration.Status = PendingRegistrationStatus.Provisioned;
        registration.TenantId = tenantId;
        await db.SaveChangesAsync(Ct);
        return (created.Token!, tenantId, new Reference(created.RegistrationId!.Value, cityId, districtId));
    }

    private async Task<(PilotInvitationCreateResult Created, int CityId, int DistrictId)> CreateAsync(string slug)
    {
        await using var db = _db.Open("Setup");
        var city = await db.Cities.FirstOrDefaultAsync(c => c.CountryCode == "TR" && c.Name == "Sakarya", Ct);
        if (city is null)
        {
            city = new City { CountryCode = "TR", Name = "Sakarya", IsActive = true };
            db.Cities.Add(city);
            await db.SaveChangesAsync(Ct);
            db.Districts.Add(new District { CityId = city.Id, Name = "Akyazı", IsActive = true });
            await db.SaveChangesAsync(Ct);
        }

        var district = await db.Districts.SingleAsync(d => d.CityId == city.Id, Ct);
        var created = await Invitations(db).CreateAsync(new PilotInvitationRequest(
            slug, "Race Burger", "Race Owner", "Sakarya", "Akyazı", "İnönü", "Ada Caddesi", null, null, "Starter",
            TimeSpan.FromDays(7)), Ct);
        Assert.True(created.Succeeded, created.Message);
        return (created, city.Id, district.Id);
    }

    private PilotInvitationService Invitations(CentralDbContext db) => PilotInvitationTestServices.Invitations(db, _db.Clock);

    private RegistrationDraftService Drafts(CentralDbContext db) => new(
        db,
        new WaslaPlanCatalog(),
        new SignupReferenceDataService(db),
        _db.Registrations(db),
        new FakeSmsSender(_db.Outbox, _db.Clock),
        PilotInvitationTestServices.Completion(db, _db.Clock, _tenants),
        Options.Create(new SignupOptions()),
        new OwnChannel.OwnChannelRelease(),
        _db.Clock,
        NullLogger<RegistrationDraftService>.Instance);

    private async Task SaveSectionsAsync(Guid draftId, Reference reference, string email)
    {
        await using var db = _db.Open("Setup");
        var restaurant = await Drafts(db).SaveRestaurantAsync(draftId, new RegistrationRestaurantInput(
            "Race Burger", ["burger"], "Mobile", "5321234567", null, "ignored", "Türkiye",
            reference.CityId, reference.DistrictId, null, null, null, null, "İnönü", "Ada Caddesi", null, null, null, null, null, null), Ct);
        Assert.True(restaurant.Succeeded, restaurant.ErrorCode);
        var owner = await Drafts(db).SaveOwnerAsync(draftId, new RegistrationOwnerInput
        {
            FullName = "Race Owner", Email = email, MobilePhone = "0532 123 45 67", Password = Password, ConfirmPassword = Password
        }, Ct);
        Assert.True(owner.Succeeded, owner.ErrorCode);
    }
}
