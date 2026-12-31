using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.Printing;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Security;
using Wasla.Infrastructure.Services;

namespace Wasla.PrintBridge.Tests;

public sealed class PrintBridgeDeviceManagementServiceTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly CentralDbContext _db;
    private readonly PrintBridgeDeviceManagementService _service;
    private readonly TestActivePrintJobChecker _activePrintJobChecker;
    private readonly Guid _tenantId;

    public PrintBridgeDeviceManagementServiceTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        var options = new DbContextOptionsBuilder<CentralDbContext>()
            .UseSqlite(_connection)
            .Options;

        _db = new CentralDbContext(options);
        _db.Database.EnsureCreated();
        _tenantId = SeedTenant("sushim", "sushim.wasla.local");
        _activePrintJobChecker = new TestActivePrintJobChecker();
        _service = new PrintBridgeDeviceManagementService(
            _db,
            NullLogger<PrintBridgeDeviceManagementService>.Instance,
            _activePrintJobChecker,
            new SqlServerPrintBridgeSetupTenantLock(_db));
    }

    [Fact]
    public async Task GetDeviceDetails_TenantDevice_ReturnsSafeDeviceDetails()
    {
        var deviceId = await SeedDeviceAsync("Ana Mutfak");

        var details = await _service.GetDeviceDetailsAsync(_tenantId, deviceId, CancellationToken.None);

        Assert.NotNull(details);
        Assert.Equal("Ana Mutfak", details.Name);
        Assert.Equal("DESKTOP-CTFGHRE", details.MachineName);
        Assert.Null(details.LocalAlias);
        Assert.Equal("POS-58", details.PrinterName);
        Assert.Equal("1.0.0", details.AppVersion);
        Assert.True(details.IsActive);
        Assert.True(details.HasToken);
    }

    /// <summary>
    /// The answer with the token was lost and the button is pressed again: the same device, with a new token. The token
    /// nobody received stops working.
    /// </summary>
    [Fact]
    public async Task ARepeatedSetupAttempt_GivesBackTheSameDevice_WithANewToken()
    {
        var attempt = Guid.NewGuid();
        var lost = await _service.CreateDeviceAsync(_tenantId, string.Empty, attempt, CancellationToken.None);

        var repeated = await _service.CreateDeviceAsync(_tenantId, string.Empty, attempt, CancellationToken.None);

        Assert.Equal((lost.DeviceId, lost.DeviceName), (repeated.DeviceId, repeated.DeviceName));
        Assert.NotEqual(lost.RawToken, repeated.RawToken);
        var device = Assert.Single(await _service.ListDevicesAsync(_tenantId, CancellationToken.None));
        Assert.Equal(PrintBridgeTokenHasher.HashToken(repeated.RawToken), await StoredHashAsync(device.Id));

        // Another attempt is another computer, and the same attempt id in another tenant is another device.
        var other = await _service.CreateDeviceAsync(_tenantId, string.Empty, Guid.NewGuid(), CancellationToken.None);
        var foreign = await _service.CreateDeviceAsync(SeedTenant("bahce", "bahce.wasla.local"), string.Empty, attempt, CancellationToken.None);
        Assert.Equal(3, new[] { lost.DeviceId, other.DeviceId, foreign.DeviceId }.Distinct().Count());
        Assert.Equal(PrintBridgeTokenHasher.HashToken(repeated.RawToken), await StoredHashAsync(device.Id));

        // Read past the context: the renewal writes the row directly.
        Task<string> StoredHashAsync(Guid id) => _db.PrintBridgeDevices.Where(d => d.Id == id).Select(d => d.TokenHash).SingleAsync();
    }

    /// <summary>Repeating an attempt never takes the token from a device that is in use, and never brings a device back.</summary>
    [Theory]
    [InlineData("seen")]
    [InlineData("bound")]
    [InlineData("removed")]
    [InlineData("off")]
    public async Task ASetupAttempt_WhoseDeviceIsNoLongerUnused_IsClosed_AndChangesNothing(string state)
    {
        var attempt = Guid.NewGuid();
        var created = await _service.CreateDeviceAsync(_tenantId, string.Empty, attempt, CancellationToken.None);
        DateTime? seenAt = state == "seen" ? DateTime.UtcNow : null;
        Guid? installation = state == "bound" ? Guid.NewGuid() : null;
        DateTime? removedAt = state == "removed" ? DateTime.UtcNow : null;
        var isActive = state is not ("removed" or "off");
        await _db.PrintBridgeDevices.Where(d => d.Id == created.DeviceId).ExecuteUpdateAsync(set => set
            .SetProperty(d => d.LastSeenAt, seenAt)
            .SetProperty(d => d.InstallationId, installation)
            .SetProperty(d => d.RemovedAtUtc, removedAt)
            .SetProperty(d => d.IsActive, isActive));

        await Assert.ThrowsAsync<PrintBridgeSetupAttemptClosedException>(() =>
            _service.CreateDeviceAsync(_tenantId, string.Empty, attempt, CancellationToken.None));

        var stored = await _db.PrintBridgeDevices.AsNoTracking().SingleAsync();
        Assert.Equal(PrintBridgeTokenHasher.HashToken(created.RawToken), stored.TokenHash);
    }

    /// <summary>A setup that was left after its token was made goes on with its newest unused device (WAS-400).</summary>
    [Fact]
    public async Task AnUnfinishedSetup_GoesOnWithItsUnusedDevice_AndANewToken()
    {
        Assert.Null(await _service.RenewUnusedDeviceAsync(_tenantId, CancellationToken.None));
        var foreign = await _service.CreateDeviceAsync(SeedTenant("bahce", "bahce.wasla.local"), string.Empty, Guid.NewGuid(), CancellationToken.None);
        Assert.Null(await _service.RenewUnusedDeviceAsync(_tenantId, CancellationToken.None));
        var left = await _service.CreateDeviceAsync(_tenantId, "Counter", Guid.NewGuid(), CancellationToken.None);

        var renewed = await _service.RenewUnusedDeviceAsync(_tenantId, CancellationToken.None);

        Assert.Equal((left.DeviceId, left.DeviceName), (renewed!.DeviceId, renewed.DeviceName));
        Assert.NotEqual(left.RawToken, renewed.RawToken);
        Assert.Single(await _service.ListDevicesAsync(_tenantId, CancellationToken.None));
        var hashes = await _db.PrintBridgeDevices.AsNoTracking().ToDictionaryAsync(d => d.Id, d => d.TokenHash);
        Assert.Equal(PrintBridgeTokenHasher.HashToken(renewed.RawToken), hashes[left.DeviceId]);
        Assert.Equal(PrintBridgeTokenHasher.HashToken(foreign.RawToken), hashes[foreign.DeviceId]);
    }

    /// <summary>
    /// A device that was ever used keeps its token, and so does an unused one beside it: that business is past its first
    /// setup. One that was switched off or removed is not brought back.
    /// </summary>
    [Theory]
    [InlineData("seen")]
    [InlineData("bound")]
    [InlineData("removed")]
    [InlineData("off")]
    public async Task ADeviceThatIsNotUnused_IsNeverRenewed(string state)
    {
        var device = await _service.CreateDeviceAsync(_tenantId, string.Empty, Guid.NewGuid(), CancellationToken.None);
        if (state is "seen" or "bound")
            await _service.CreateDeviceAsync(_tenantId, "Waiting", Guid.NewGuid(), CancellationToken.None);
        DateTime? seenAt = state == "seen" ? DateTime.UtcNow.AddDays(-30) : null;
        Guid? installation = state == "bound" ? Guid.NewGuid() : null;
        DateTime? removedAt = state == "removed" ? DateTime.UtcNow : null;
        var isActive = state is not ("removed" or "off");
        await _db.PrintBridgeDevices.Where(d => d.Id == device.DeviceId).ExecuteUpdateAsync(set => set
            .SetProperty(d => d.LastSeenAt, seenAt)
            .SetProperty(d => d.InstallationId, installation)
            .SetProperty(d => d.RemovedAtUtc, removedAt)
            .SetProperty(d => d.IsActive, isActive));
        var before = await HashesAsync();

        Assert.Null(await _service.RenewUnusedDeviceAsync(_tenantId, CancellationToken.None));

        Assert.Equal(before, await HashesAsync());

        Task<List<string>> HashesAsync() => _db.PrintBridgeDevices.AsNoTracking().OrderBy(d => d.Id).Select(d => d.TokenHash).ToListAsync();
    }

    [Fact]
    public async Task IssuedTokens_AreStoredOnlyAsHashes_AndNoReadReturnsThemAgain()
    {
        var created = await _service.CreateDeviceAsync(_tenantId, string.Empty, Guid.NewGuid(), CancellationToken.None);
        var stored = await LoadDeviceAsync(created.DeviceId);

        Assert.Equal("Print Bridge", created.DeviceName);
        Assert.Equal(PrintBridgeTokenHasher.HashToken(created.RawToken), stored.TokenHash);
        Assert.NotEqual(created.RawToken, stored.TokenHash);
        Assert.DoesNotContain(typeof(PrintBridgeDevice).GetProperties(),
            p => p.Name.Contains("Token", StringComparison.Ordinal) && p.Name != nameof(PrintBridgeDevice.TokenHash));

        var regenerated = await _service.RegenerateTokenAsync(_tenantId, created.DeviceId, CancellationToken.None);
        Assert.NotEqual(created.RawToken, regenerated.RawToken);
        Assert.Equal(PrintBridgeTokenHasher.HashToken(regenerated.RawToken), (await LoadDeviceAsync(created.DeviceId)).TokenHash);

        // Reads only say whether a token exists.
        var details = await _service.GetDeviceDetailsAsync(_tenantId, created.DeviceId, CancellationToken.None);
        Assert.True(details!.HasToken);
        foreach (var type in new[] { typeof(PrintBridgeDeviceSummaryDto), typeof(PrintBridgeDeviceDetailsDto) })
            Assert.DoesNotContain(type.GetProperties(), p => p.PropertyType == typeof(string) && p.Name.Contains("Token", StringComparison.OrdinalIgnoreCase));

        // Another tenant cannot replace this device's token.
        var foreignTenantId = SeedTenant("foreign-token", "foreign-token.wasla.local");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.RegenerateTokenAsync(foreignTenantId, created.DeviceId, CancellationToken.None));
        Assert.Equal(PrintBridgeTokenHasher.HashToken(regenerated.RawToken), (await LoadDeviceAsync(created.DeviceId)).TokenHash);
    }

    [Fact]
    public async Task CreateDevice_BeyondThreeActiveDevices_AddsWorkingDevicesOfThisTenantOnly()
    {
        var foreignTenantId = SeedTenant("foreign", "foreign.wasla.local");
        var auth = new PrintBridgeAuthService(_db, NullLogger<PrintBridgeAuthService>.Instance);
        var created = new List<GeneratePrintBridgeTokenResult>();
        for (var i = 1; i <= 6; i++)
            created.Add(await _service.CreateDeviceAsync(_tenantId, $"Station {i}", Guid.NewGuid(), CancellationToken.None));

        var list = await _service.ListDevicesAsync(_tenantId, CancellationToken.None);
        Assert.Equal(6, list.Count(d => d.IsActive));
        Assert.Empty(await _service.ListDevicesAsync(foreignTenantId, CancellationToken.None));
        foreach (var device in created)
        {
            var context = await auth.AuthenticateAsync(
                device.RawToken, new PrintBridgeClientInfo("PC", "1.0.0", "POS-80", "127.0.0.1", Guid.NewGuid()), CancellationToken.None);
            Assert.NotNull(context);
            Assert.Equal((_tenantId, device.DeviceId), (context!.TenantId, context.DeviceId));
        }
    }

    [Fact]
    public async Task Reactivate_BeyondThreeActiveDevices_TurnsTheDeviceOn()
    {
        for (var i = 1; i <= 4; i++)
            await SeedDeviceAsync($"Station {i}");
        var passive = await SeedDeviceAsync("Passive");
        Assert.True(await _service.SetDeviceActiveAsync(_tenantId, passive, false, CancellationToken.None));

        Assert.True(await _service.SetDeviceActiveAsync(_tenantId, passive, true, CancellationToken.None));

        Assert.True((await LoadDeviceAsync(passive)).IsActive);
        Assert.Equal(5, (await _service.ListDevicesAsync(_tenantId, CancellationToken.None)).Count(d => d.IsActive));
    }

    [Fact]
    public async Task SetDeviceActive_ForeignTenantDevice_ChangesNothing()
    {
        var foreignTenantId = SeedTenant("foreign", "foreign.wasla.local");
        var foreignDeviceId = await SeedDeviceAsync("Foreign", foreignTenantId);
        Assert.True(await _service.SetDeviceActiveAsync(foreignTenantId, foreignDeviceId, false, CancellationToken.None));

        Assert.False(await _service.SetDeviceActiveAsync(_tenantId, foreignDeviceId, true, CancellationToken.None));
        Assert.False(await _service.SetDeviceActiveAsync(_tenantId, foreignDeviceId, false, CancellationToken.None));

        Assert.False((await LoadDeviceAsync(foreignDeviceId)).IsActive);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.RegenerateTokenAsync(_tenantId, foreignDeviceId, CancellationToken.None));
    }

    [Fact]
    public async Task BeyondThreeActiveDevices_RevokedRemovedAndPassiveTokensStillFail()
    {
        var auth = new PrintBridgeAuthService(_db, NullLogger<PrintBridgeAuthService>.Instance);
        var devices = new List<GeneratePrintBridgeTokenResult>();
        for (var i = 1; i <= 5; i++)
            devices.Add(await _service.CreateDeviceAsync(_tenantId, $"Station {i}", Guid.NewGuid(), CancellationToken.None));

        var regenerated = await _service.RegenerateTokenAsync(_tenantId, devices[0].DeviceId, CancellationToken.None);
        await _service.RemoveDeviceAsync(_tenantId, devices[1].DeviceId, CancellationToken.None);
        await _service.SetDeviceActiveAsync(_tenantId, devices[2].DeviceId, false, CancellationToken.None);

        Task<PrintBridgeAuthContext?> Authenticate(string token) => auth.AuthenticateAsync(
            token, new PrintBridgeClientInfo("PC", "1.0.0", null, "127.0.0.1", Guid.NewGuid()), CancellationToken.None);
        Assert.Null(await Authenticate(devices[0].RawToken));
        Assert.Null(await Authenticate(devices[1].RawToken));
        Assert.Null(await Authenticate(devices[2].RawToken));
        Assert.Null(await Authenticate("not-a-token-of-any-device"));
        Assert.NotNull(await Authenticate(regenerated.RawToken));
        Assert.NotNull(await Authenticate(devices[3].RawToken));
    }

    [Fact]
    public async Task GetDeviceDetails_ForeignTenantDevice_ReturnsNull()
    {
        var foreignTenantId = SeedTenant("foreign", "foreign.wasla.local");
        var foreignDeviceId = await SeedDeviceAsync("Foreign", foreignTenantId);

        var details = await _service.GetDeviceDetailsAsync(_tenantId, foreignDeviceId, CancellationToken.None);

        Assert.Null(details);
    }

    [Fact]
    public async Task ListDevices_UsesWebDisplayNameAsPrimaryName()
    {
        await SeedDeviceAsync("Ana Mutfak");

        var devices = await _service.ListDevicesAsync(_tenantId, CancellationToken.None);

        var device = Assert.Single(devices);
        Assert.Equal("Ana Mutfak", device.Name);
        Assert.Equal("DESKTOP-CTFGHRE", device.MachineName);
        Assert.Null(device.LocalAlias);
    }

    [Fact]
    public async Task RenameDevice_TenantDevice_ChangesOnlyWebDisplayName()
    {
        var deviceId = await SeedDeviceAsync("Ana Mutfak");
        var before = await LoadDeviceAsync(deviceId);
        var tokenHashBefore = before.TokenHash;
        var machineNameBefore = before.MachineName;
        var printerNameBefore = before.PrinterName;
        var appVersionBefore = before.AppVersion;
        var lastSeenBefore = before.LastSeenAt;
        var isActiveBefore = before.IsActive;

        var result = await _service.UpdateDeviceNameAsync(
            _tenantId,
            deviceId,
            "  Bar Yazıcısı  ",
            CancellationToken.None);

        Assert.True(result.Success);
        var after = await LoadDeviceAsync(deviceId);
        Assert.Equal("Bar Yazıcısı", after.Name);
        Assert.Equal(tokenHashBefore, after.TokenHash);
        Assert.Equal(machineNameBefore, after.MachineName);
        Assert.Equal(printerNameBefore, after.PrinterName);
        Assert.Equal(appVersionBefore, after.AppVersion);
        Assert.Equal(lastSeenBefore, after.LastSeenAt);
        Assert.Equal(isActiveBefore, after.IsActive);

        var details = await _service.GetDeviceDetailsAsync(_tenantId, deviceId, CancellationToken.None);
        Assert.Null(details!.LocalAlias);
        Assert.True(details.IsConnected);
        Assert.True(details.IsActive);
    }

    [Fact]
    public async Task RenameDevice_ForeignTenantDevice_IsRejected()
    {
        var foreignTenantId = SeedTenant("foreign", "foreign.wasla.local");
        var foreignDeviceId = await SeedDeviceAsync("Foreign", foreignTenantId);

        var result = await _service.UpdateDeviceNameAsync(
            _tenantId,
            foreignDeviceId,
            "Hacked",
            CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("PrintBridge.DeviceNotFound", result.ErrorKey);
        var foreignDevice = await LoadDeviceAsync(foreignDeviceId);
        Assert.Equal("Foreign", foreignDevice.Name);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task RenameDevice_BlankName_IsRejected(string name)
    {
        var deviceId = await SeedDeviceAsync("Ana Mutfak");

        var result = await _service.UpdateDeviceNameAsync(_tenantId, deviceId, name, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("PrintBridge.RenameNameRequired", result.ErrorKey);
        var device = await LoadDeviceAsync(deviceId);
        Assert.Equal("Ana Mutfak", device.Name);
    }

    [Fact]
    public async Task RenameDevice_OversizedName_IsRejected()
    {
        var deviceId = await SeedDeviceAsync("Ana Mutfak");
        var oversized = new string('x', PrintBridgeDeviceNameRules.MaxWebDisplayNameLength + 1);

        var result = await _service.UpdateDeviceNameAsync(_tenantId, deviceId, oversized, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("PrintBridge.RenameNameTooLong", result.ErrorKey);
        var device = await LoadDeviceAsync(deviceId);
        Assert.Equal("Ana Mutfak", device.Name);
    }

    [Fact]
    public async Task RenameDevice_SameName_IsSafe()
    {
        var deviceId = await SeedDeviceAsync("Ana Mutfak");

        var result = await _service.UpdateDeviceNameAsync(_tenantId, deviceId, "Ana Mutfak", CancellationToken.None);

        Assert.True(result.Success);
        var device = await LoadDeviceAsync(deviceId);
        Assert.Equal("Ana Mutfak", device.Name);
    }

    [Fact]
    public async Task RemoveDevice_TenantDevice_RetiresDeviceAndRevokesToken()
    {
        var deviceId = await SeedDeviceAsync("Ana Mutfak");
        var before = await LoadDeviceAsync(deviceId);
        var tokenHashBefore = before.TokenHash;

        var result = await _service.RemoveDeviceAsync(_tenantId, deviceId, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(RemovePrintBridgeDeviceOutcome.Removed, result.Outcome);
        var after = await LoadDeviceAsync(deviceId);
        Assert.NotNull(after.RemovedAtUtc);
        Assert.False(after.IsActive);
        Assert.NotEqual(tokenHashBefore, after.TokenHash);
        Assert.NotEmpty(after.TokenHash);
    }

    [Fact]
    public async Task RemoveDevice_ForeignTenantDevice_IsRejected()
    {
        var foreignTenantId = SeedTenant("foreign", "foreign.wasla.local");
        var foreignDeviceId = await SeedDeviceAsync("Foreign", foreignTenantId);

        var result = await _service.RemoveDeviceAsync(_tenantId, foreignDeviceId, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(RemovePrintBridgeDeviceOutcome.NotFound, result.Outcome);
        var foreignDevice = await LoadDeviceAsync(foreignDeviceId);
        Assert.Null(foreignDevice.RemovedAtUtc);
        Assert.True(foreignDevice.IsActive);
    }

    [Fact]
    public async Task RemoveDevice_RepeatedRemoval_IsIdempotent()
    {
        var deviceId = await SeedDeviceAsync("Ana Mutfak");
        var first = await _service.RemoveDeviceAsync(_tenantId, deviceId, CancellationToken.None);
        var afterFirst = await LoadDeviceAsync(deviceId);
        var removedAt = afterFirst.RemovedAtUtc;
        var tokenHash = afterFirst.TokenHash;

        var second = await _service.RemoveDeviceAsync(_tenantId, deviceId, CancellationToken.None);

        Assert.True(first.Success);
        Assert.True(second.Success);
        Assert.Equal(RemovePrintBridgeDeviceOutcome.AlreadyRemoved, second.Outcome);
        var afterSecond = await LoadDeviceAsync(deviceId);
        Assert.Equal(removedAt, afterSecond.RemovedAtUtc);
        Assert.Equal(tokenHash, afterSecond.TokenHash);
        Assert.False(afterSecond.IsActive);
    }

    [Fact]
    public async Task RemovedDevice_IsExcludedFromNormalQueries()
    {
        var removedId = await SeedDeviceAsync("Removed");
        var activeId = await SeedDeviceAsync("Active");
        await _service.RemoveDeviceAsync(_tenantId, removedId, CancellationToken.None);

        var list = await _service.ListDevicesAsync(_tenantId, CancellationToken.None);
        var removedDetails = await _service.GetDeviceDetailsAsync(_tenantId, removedId, CancellationToken.None);

        Assert.DoesNotContain(list, d => d.Id == removedId);
        Assert.Contains(list, d => d.Id == activeId);
        Assert.Equal(1, list.Count(d => d.IsActive));
        Assert.Null(removedDetails);
    }

    [Fact]
    public async Task RemovedDevice_CannotBeManagedAgain()
    {
        var deviceId = await SeedDeviceAsync("Removed");
        await _service.RemoveDeviceAsync(_tenantId, deviceId, CancellationToken.None);

        var rename = await _service.UpdateDeviceNameAsync(_tenantId, deviceId, "New", CancellationToken.None);
        var setActive = await _service.SetDeviceActiveAsync(_tenantId, deviceId, true, CancellationToken.None);

        Assert.False(rename.Success);
        Assert.Equal("PrintBridge.DeviceNotFound", rename.ErrorKey);
        Assert.False(setActive);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.RegenerateTokenAsync(_tenantId, deviceId, CancellationToken.None));
    }

    [Fact]
    public async Task RemoveDevice_BlockedByLegacySameNamePrintingJob_AndDoesNotModifyJob()
    {
        var deviceId = await SeedDeviceAsync("Ana Mutfak");
        _activePrintJobChecker.SetActivePrintingJob(_tenantId, status: PrintJobStatus.Printing, lockedBy: "Ana Mutfak");

        var result = await _service.RemoveDeviceAsync(_tenantId, deviceId, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(RemovePrintBridgeDeviceOutcome.ActivePrintJobInProgress, result.Outcome);
        var device = await LoadDeviceAsync(deviceId);
        Assert.Null(device.RemovedAtUtc);
        Assert.True(device.IsActive);

        var job = _activePrintJobChecker.GetJob(_tenantId);
        Assert.Equal(PrintJobStatus.Printing, job.Status);
        Assert.Equal("Ana Mutfak", job.LockedBy);
    }

    [Fact]
    public async Task RemoveDevice_AllowedWhenDifferentDeviceHasPrintingJob()
    {
        var deviceId = await SeedDeviceAsync("Ana Mutfak", installationId: Guid.NewGuid());
        _activePrintJobChecker.SetActivePrintingJob(
            _tenantId,
            status: PrintJobStatus.Printing,
            lockedBy: "Different mutable name",
            installationId: Guid.NewGuid());

        var result = await _service.RemoveDeviceAsync(_tenantId, deviceId, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(RemovePrintBridgeDeviceOutcome.Removed, result.Outcome);
    }

    [Fact]
    public async Task RemoveDevice_AllowedWhenNoPrintingJob()
    {
        var deviceId = await SeedDeviceAsync("Ana Mutfak");
        _activePrintJobChecker.SetActivePrintingJob(_tenantId, status: PrintJobStatus.Pending, lockedBy: "Ana Mutfak");

        var result = await _service.RemoveDeviceAsync(_tenantId, deviceId, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(RemovePrintBridgeDeviceOutcome.Removed, result.Outcome);
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    private async Task<Guid> SeedDeviceAsync(string name, Guid? tenantId = null, Guid? installationId = null)
    {
        var result = await _service.CreateDeviceAsync(tenantId ?? _tenantId, name, Guid.NewGuid(), CancellationToken.None);
        var device = await LoadDeviceAsync(result.DeviceId);
        device.InstallationId = installationId;
        device.MachineName = "DESKTOP-CTFGHRE";
        device.PrinterName = "POS-58";
        device.AppVersion = "1.0.0";
        device.LastSeenAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return result.DeviceId;
    }

    private async Task<PrintBridgeDevice> LoadDeviceAsync(Guid deviceId) =>
        await _db.PrintBridgeDevices
            .SingleAsync(d => d.Id == deviceId, TestContext.Current.CancellationToken);

    private Guid SeedTenant(string slug, string primaryDomain)
    {
        var now = DateTime.UtcNow;
        var tenant = new Tenant
        {
            Id = Guid.NewGuid(),
            Name = slug,
            Slug = slug,
            PrimaryDomain = primaryDomain,
            DatabaseName = $"Wasla_Tenant_{slug}",
            EncryptedConnectionString = "encrypted",
            EncryptionKeyVersion = 1,
            SchemaVersion = "1.0",
            IsActive = true,
            CreatedAt = now,
            UpdatedAt = now
        };

        _db.Tenants.Add(tenant);
        _db.SaveChanges();
        return tenant.Id;
    }

    private sealed class TestActivePrintJobChecker : IPrintBridgeActivePrintJobChecker
    {
        private readonly Dictionary<Guid, TestPrintJob> _jobsByTenant = new();

        public Task<bool> HasActivePrintingJobAsync(
            Guid tenantId,
            Guid? installationId,
            string? legacyLockedBy,
            CancellationToken ct)
        {
            return Task.FromResult(
                _jobsByTenant.TryGetValue(tenantId, out var job)
                && job.Status == PrintJobStatus.Printing
                && ((installationId.HasValue && job.InstallationId == installationId)
                    || (job.InstallationId is null
                        && !string.IsNullOrWhiteSpace(legacyLockedBy)
                        && job.LockedBy == legacyLockedBy)));
        }

        public void SetActivePrintingJob(
            Guid tenantId,
            PrintJobStatus status,
            string? lockedBy,
            Guid? installationId = null)
        {
            _jobsByTenant[tenantId] = new TestPrintJob(status, lockedBy, installationId);
        }

        public TestPrintJob GetJob(Guid tenantId)
        {
            return _jobsByTenant[tenantId];
        }
    }

    private sealed record TestPrintJob(PrintJobStatus Status, string? LockedBy, Guid? InstallationId);
}
