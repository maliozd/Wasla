using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.Couriers;
using Wasla.Application.Abstractions.Deliveries;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Couriers;
using Wasla.UnitTests.Admin;
using Wasla.UnitTests.Deliveries;
using Wasla.UnitTests.Setup;

namespace Wasla.UnitTests.Couriers;

/// <summary>
/// WAS-381: the courier package, adding, connecting and removing couriers, on SQLite with the production models. The races
/// run on SQL Server in <see cref="CourierConcurrencySqlServerTests"/>.
/// </summary>
public sealed class CourierServiceTests : IAsyncLifetime
{
    /// <summary>The number of a second package level that no longer exists.</summary>
    private const CourierPackage RetiredLevel = (CourierPackage)2;

    private readonly OperationalModeTestDatabases _databases = new();
    private readonly CentralTestDatabase _central = new();
    private readonly DeliveryTestKit _restaurant;
    private readonly CourierTestKit _kit;

    public CourierServiceTests()
    {
        _restaurant = new DeliveryTestKit(_databases);
        _kit = new CourierTestKit(_restaurant, _ => _central.CreateContext());
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _kit.OpenPackageAsync();

    public ValueTask DisposeAsync()
    {
        _databases.Dispose();
        _central.Dispose();
        return ValueTask.CompletedTask;
    }

    // ---- Adding ----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task AnAddedCourier_IsListed_AndWaitsForAPhone()
    {
        await _kit.AddAsync("  Okan Örnek ", "0532 123 45 67");
        await _kit.AddAsync("Emre Örnek");

        var list = await _kit.Couriers().ListAsync(_kit.TenantId, Ct);

        Assert.Equal([("Emre Örnek", null, false), ("Okan Örnek", "5321234567", false)], list!.Select(c => (c.Name, c.PhoneNumber, c.Connected)));
    }

    [Theory]
    [InlineData(null, null, CourierOutcome.NameRequired)]
    [InlineData("   ", null, CourierOutcome.NameRequired)]
    [InlineData("Okan", "12", CourierOutcome.PhoneNumberInvalid)]
    [InlineData("Okan", "okan@example.test", CourierOutcome.PhoneNumberInvalid)]
    public async Task AnIncompleteCourier_IsNotAdded(string? name, string? phone, CourierOutcome expected)
    {
        Assert.Equal(new CourierCodeResult(expected), await _kit.Couriers().AddAsync(_kit.TenantId, name, phone, Ct));
        Assert.Empty((await _kit.Couriers().ListAsync(_kit.TenantId, Ct))!);
    }

    [Fact]
    public async Task ANameLongerThanTheColumn_IsRefused()
    {
        Assert.Equal(CourierOutcome.NameTooLong, (await _kit.Couriers().AddAsync(_kit.TenantId, new string('a', CourierLimits.NameLength + 1), null, Ct)).Outcome);
        Assert.Equal(CourierOutcome.Done, (await _kit.Couriers().AddAsync(_kit.TenantId, new string('a', CourierLimits.NameLength), null, Ct)).Outcome);
    }

    // ---- The one-time code -------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACode_ConnectsOnePhone_Once(bool scanned)
    {
        var code = await _kit.AddAsync();
        var text = scanned ? code.QrText : $" {code.Digits[..3]} {code.Digits[3..]} ";
        Assert.Equal(CourierCodeState.Waiting, await StateAsync(code));

        var connection = await _kit.ConnectAsync(text);

        Assert.Equal(CourierConnectOutcome.Connected, connection.Outcome);
        var courier = new ConnectedCourier(_kit.TenantId, code.CourierId, "Okan Örnek");
        Assert.Equal(courier, connection.Courier);
        Assert.Equal(courier, await _kit.Phones().FindCourierAsync(connection.Token, Ct));
        Assert.Equal(CourierCodeState.Used, await StateAsync(code));
        Assert.True(Assert.Single((await _kit.Couriers().ListAsync(_kit.TenantId, Ct))!).Connected);

        // Neither form of a used code works again, and the first phone keeps its access.
        Assert.Equal(CourierConnectOutcome.InvalidCode, (await _kit.ConnectAsync(code.QrText)).Outcome);
        Assert.Equal(CourierConnectOutcome.InvalidCode, (await _kit.ConnectAsync(code.Digits)).Outcome);
        Assert.True(await _kit.WorksAsync(connection.Token!));
    }

    /// <summary>
    /// The courier sees whose the code is before they connect. Looking, also on two phones, uses nothing up: the phone that
    /// was connected goes on until one of them connects, and then the code is used for both.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LookingAtACode_ShowsTheTwoNames_AndChangesNothing(bool scanned)
    {
        var (courier, oldToken) = await _kit.AddConnectedAsync();
        var code = (await _kit.Couriers().CreateCodeAsync(_kit.TenantId, courier, Ct)).Code!;
        var text = scanned ? code.QrText : code.Digits;
        var before = await _kit.ReadPhoneAsync(courier);

        foreach (var phone in new[] { "phone", "another phone", "phone" })
            Assert.Equal(new CourierCodeLook(CourierConnectOutcome.Connected, "Okan Örnek", "Kurgu Ocakbaşı"), await _kit.LookAsync(text, instance: phone));

        Assert.Equivalent(before, await _kit.ReadPhoneAsync(courier), strict: true);
        Assert.Equal(CourierCodeState.Waiting, await StateAsync(code));
        Assert.True(await _kit.WorksAsync(oldToken));

        var connection = await _kit.ConnectAsync(text, instance: "another phone");
        Assert.Equal(CourierConnectOutcome.Connected, connection.Outcome);
        Assert.Equal((false, true), (await _kit.WorksAsync(oldToken), await _kit.WorksAsync(connection.Token!)));
        Assert.Equal(new CourierCodeLook(CourierConnectOutcome.InvalidCode), await _kit.LookAsync(text));
        Assert.Equal(CourierConnectOutcome.InvalidCode, (await _kit.ConnectAsync(text)).Outcome);
        Assert.True(await _kit.WorksAsync(connection.Token!));
    }

    /// <summary>A code that would not connect shows nothing, and the answer does not say why.</summary>
    [Theory]
    [InlineData("wrong")]
    [InlineData("used")]
    [InlineData("replaced")]
    [InlineData("expired")]
    [InlineData("courier removed")]
    [InlineData("package closed")]
    public async Task ACodeThatDoesNotWork_ShowsNothing(string why)
    {
        var code = await _kit.AddAsync();
        switch (why)
        {
            case "wrong":
                code = code with { QrText = code.QrText + "x", Digits = CourierTestKit.WrongDigits(code) };
                break;
            case "used":
                await _kit.ConnectAsync(code.QrText);
                break;
            case "replaced":
                await _kit.Couriers().CreateCodeAsync(_kit.TenantId, code.CourierId, Ct);
                break;
            case "expired":
                _restaurant.Clock.Now += CourierLimits.CodeLifetime;
                break;
            case "courier removed":
                await using (var db = await _restaurant.OpenAsync())
                    await db.Couriers.ExecuteUpdateAsync(s => s.SetProperty(c => c.RemovedAt, DateTime.UtcNow), Ct);
                break;
            default:
                await _kit.ChangeTenantAsync(t => t.CourierPackage = CourierPackage.Closed);
                break;
        }

        foreach (var text in new[] { code.QrText, code.Digits })
            Assert.Equal(new CourierCodeLook(CourierConnectOutcome.InvalidCode), await _kit.LookAsync(text));
    }

    [Fact]
    public async Task ACode_WorksForThirtyMinutes()
    {
        var early = await _kit.AddAsync("Emre Örnek");
        var late = await _kit.AddAsync();

        _restaurant.Clock.Now += CourierLimits.CodeLifetime - TimeSpan.FromSeconds(1);
        Assert.Equal(CourierConnectOutcome.Connected, (await _kit.ConnectAsync(early.Digits)).Outcome);

        _restaurant.Clock.Now += TimeSpan.FromSeconds(1);
        Assert.Equal(CourierConnectOutcome.InvalidCode, (await _kit.ConnectAsync(late.Digits)).Outcome);
        Assert.Equal(CourierConnectOutcome.InvalidCode, (await _kit.ConnectAsync(late.QrText)).Outcome);
        Assert.Equal(CourierCodeState.Ended, await StateAsync(late));
    }

    [Fact]
    public async Task ANewCode_EndsTheOldOne()
    {
        var old = await _kit.AddAsync();
        var renewed = (await _kit.Couriers().CreateCodeAsync(_kit.TenantId, old.CourierId, Ct)).Code!;

        Assert.Equal(CourierConnectOutcome.InvalidCode, (await _kit.ConnectAsync(old.QrText)).Outcome);
        Assert.Equal(CourierConnectOutcome.InvalidCode, (await _kit.ConnectAsync(old.Digits)).Outcome);
        Assert.Equal((CourierCodeState.Ended, CourierCodeState.Waiting), (await StateAsync(old), await StateAsync(renewed)));
        Assert.Equal(CourierConnectOutcome.Connected, (await _kit.ConnectAsync(renewed.Digits)).Outcome);
    }

    /// <summary>A courier has one phone. The old one works until the new one connects, so nobody is cut off by looking at a code.</summary>
    [Fact]
    public async Task ANewPhone_TakesOverFromTheOldOne()
    {
        var (courier, first) = await _kit.AddConnectedAsync();
        var code = (await _kit.Couriers().CreateCodeAsync(_kit.TenantId, courier, Ct)).Code!;
        Assert.Equal(CourierCodeState.Waiting, await StateAsync(code));
        Assert.True(await _kit.WorksAsync(first));

        var second = (await _kit.ConnectAsync(code.QrText)).Token!;

        Assert.False(await _kit.WorksAsync(first));
        Assert.True(await _kit.WorksAsync(second));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("12345")]
    [InlineData("1234567")]
    [InlineData("WASLA-KURYE:")]
    [InlineData("https://example.test/menu")]
    [InlineData("١٢٣٤٥٦")]
    public async Task ATextThatIsNoCode_ConnectsNobody_AndIsNotCounted(string? text)
    {
        Assert.Equal(CourierConnectOutcome.InvalidCode, (await _kit.Phones().ConnectAsync(text, CourierTestKit.Network, Ct)).Outcome);
        await using var db = _kit.OpenCentral();
        Assert.False(await db.CourierCodeTries.AnyAsync(Ct));
    }

    /// <summary>What is stored and logged gives nobody a way in, and neither does printing a result.</summary>
    [Fact]
    public async Task CodesAndTokens_AreStoredOnlyAsHashes_AndNeverLogged()
    {
        var code = await _kit.AddAsync();
        var secret = code.QrText[CourierLimits.QrPrefix.Length..];
        var waiting = (await _kit.ReadPhoneAsync(code.CourierId))!;
        Assert.NotEqual(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(code.Digits)), waiting.DigitsHash);
        Assert.DoesNotContain(secret, waiting.QrSecretHash, StringComparison.Ordinal);

        await _kit.ConnectAsync(CourierTestKit.WrongDigits(code));
        var connection = await _kit.ConnectAsync(code.Digits);
        var connected = (await _kit.ReadPhoneAsync(code.CourierId))!;
        Assert.Equal((null, null), (connected.QrSecretHash, connected.DigitsHash));
        Assert.NotEqual(connection.Token, connected.TokenHash);

        var written = string.Join('\n', _kit.Logs.Entries) + code + connection;
        Assert.Contains("Courier phone connected", written, StringComparison.Ordinal);
        foreach (var value in new[] { code.Digits, secret, connection.Token!, "Okan" })
            Assert.DoesNotContain(value, written, StringComparison.Ordinal);
    }

    // ---- Wrong tries --------------------------------------------------------------------------------------------------

    /// <summary>Looking and connecting are one count: nobody finds a right code with more tries because they only look.</summary>
    [Fact]
    public async Task ANetworkWithTooManyWrongCodes_CanOnlyScan_UntilTheWindowEnds()
    {
        var code = await _kit.AddAsync();
        for (var i = 0; i < CourierLimits.TriesPerNetwork; i++)
        {
            var wrong = CourierTestKit.WrongDigits(code, i);
            Assert.Equal(CourierConnectOutcome.InvalidCode, i % 2 == 0 ? (await _kit.LookAsync(wrong)).Outcome : (await _kit.ConnectAsync(wrong)).Outcome);
        }

        var look = await _kit.LookAsync(code.Digits);
        Assert.Equal((CourierConnectOutcome.TooManyTries, null, null), (look.Outcome, look.CourierName, look.RestaurantName));
        Assert.InRange(look.RetryAfter!.Value, TimeSpan.FromMinutes(29), CourierLimits.TriesWindow);
        Assert.Equal(CourierConnectOutcome.Connected, (await _kit.LookAsync(code.QrText)).Outcome);

        var refused = await _kit.ConnectAsync(code.Digits);
        Assert.Equal(CourierConnectOutcome.TooManyTries, refused.Outcome);
        Assert.InRange(refused.RetryAfter!.Value, TimeSpan.FromMinutes(29), CourierLimits.TriesWindow);
        Assert.Equal(CourierCodeState.Waiting, await StateAsync(code));

        // The QR code cannot be guessed, so it still works there; so does a typed code from another network.
        Assert.Equal(CourierConnectOutcome.Connected, (await _kit.ConnectAsync(code.QrText)).Outcome);
        var second = await _kit.AddAsync("Emre Örnek");
        Assert.Equal(CourierConnectOutcome.Connected, (await _kit.ConnectAsync(second.Digits, "203.0.113.6")).Outcome);

        _restaurant.Clock.Now += CourierLimits.TriesWindow;
        var third = await _kit.AddAsync("Merve Örnek");
        Assert.Equal(CourierConnectOutcome.Connected, (await _kit.ConnectAsync(third.Digits)).Outcome);
    }

    [Fact]
    public async Task RightCodes_DoNotUseUpTheTries()
    {
        for (var i = 0; i < CourierLimits.TriesPerNetwork * 2; i++)
        {
            var code = await _kit.AddAsync($"Kurye {i}");
            Assert.Equal(CourierConnectOutcome.Connected, (await _kit.LookAsync(code.Digits)).Outcome);
            Assert.Equal(CourierConnectOutcome.Connected, (await _kit.ConnectAsync(code.Digits)).Outcome);
        }
    }

    /// <summary>Guessing from many networks ends at the common limit; a network refused by its own limit does not use it up.</summary>
    [Fact]
    public async Task AllNetworksTogether_HaveALimitToo()
    {
        var code = await _kit.AddAsync();
        for (var i = 0; i < CourierLimits.TriesPerNetwork + 20; i++)
            await _kit.ConnectAsync(CourierTestKit.WrongDigits(code, i), "198.51.100.1");
        for (var i = 0; i < CourierLimits.TriesOfAllNetworks - CourierLimits.TriesPerNetwork; i++)
            Assert.Equal(CourierConnectOutcome.InvalidCode, (await _kit.LookAsync(CourierTestKit.WrongDigits(code, i), $"198.51.101.{i}")).Outcome);

        Assert.Equal(CourierConnectOutcome.TooManyTries, (await _kit.ConnectAsync(code.Digits, "198.51.102.1")).Outcome);
        Assert.Equal(CourierConnectOutcome.Connected, (await _kit.ConnectAsync(code.QrText, "198.51.102.1")).Outcome);
    }

    // ---- The package and other tenants ----------------------------------------------------------------------------------

    public static TheoryData<string> ClosingChanges => ["closed", "inactive", "moved to POS"];

    /// <summary>
    /// The next operation after the change is refused, in the panel, on the phone and for deliveries. Nothing is deleted:
    /// when the module opens again, the same phone works.
    /// </summary>
    [Theory]
    [MemberData(nameof(ClosingChanges))]
    public async Task ABusinessWithoutTheModule_GetsNothing_AndGetsEverythingBack(string change)
    {
        var (courier, token) = await _kit.AddConnectedAsync();
        var code = (await _kit.Couriers().CreateCodeAsync(_kit.TenantId, courier, Ct)).Code!;
        var orderId = await _restaurant.OrderAsync();
        // Services made before the change, as those of a request that is running.
        var panel = _kit.Couriers();
        var phones = _kit.Phones();
        _restaurant.Module = new CourierModuleGate(_kit.OpenCentral());
        var deliveries = _restaurant.Deliveries();
        Assert.NotNull(await panel.ListAsync(_kit.TenantId, Ct));
        Assert.NotNull(await phones.FindCourierAsync(token, Ct));

        await _kit.ChangeTenantAsync(t =>
        {
            if (change == "closed") t.CourierPackage = CourierPackage.Closed;
            else if (change == "inactive") t.IsActive = false;
            else t.Product = TenantProduct.MovingToPos;
        });

        Assert.Null(await panel.ListAsync(_kit.TenantId, Ct));
        Assert.Equal(CourierOutcome.ModuleClosed, (await panel.AddAsync(_kit.TenantId, "Emre Örnek", null, Ct)).Outcome);
        Assert.Equal(CourierOutcome.ModuleClosed, (await panel.CreateCodeAsync(_kit.TenantId, courier, Ct)).Outcome);
        Assert.Equal(CourierCodeState.Ended, await panel.GetCodeStateAsync(_kit.TenantId, courier, code.CodeId, Ct));
        Assert.Equal(CourierOutcome.ModuleClosed, await panel.DisconnectPhoneAsync(_kit.TenantId, courier, Ct));
        Assert.Equal(CourierOutcome.ModuleClosed, (await panel.RemoveAsync(_kit.TenantId, courier, _restaurant.UserId, Ct)).Outcome);
        Assert.Null(await phones.FindCourierAsync(token, Ct));
        Assert.Equal(CourierConnectOutcome.InvalidCode, (await phones.ConnectAsync(code.QrText, CourierTestKit.Network, Ct)).Outcome);
        Assert.Equal(CourierConnectOutcome.InvalidCode, (await phones.ConnectAsync(code.Digits, CourierTestKit.Network, Ct)).Outcome);
        Assert.Equal(DeliveryOutcome.ModuleClosed, Assert.Single(await deliveries.AssignAsync(_kit.TenantId, courier, [orderId], _restaurant.UserId, Ct)).Outcome);

        await _kit.ChangeTenantAsync(t => (t.CourierPackage, t.IsActive, t.Product) = (CourierPackage.Open, true, TenantProduct.Orders));

        Assert.NotNull(await phones.FindCourierAsync(token, Ct));
        Assert.Equal(courier, Assert.Single((await panel.ListAsync(_kit.TenantId, Ct))!).Id);
        Assert.Equal(DeliveryOutcome.Done, Assert.Single(await deliveries.AssignAsync(_kit.TenantId, courier, [orderId], _restaurant.UserId, Ct)).Outcome);
    }

    [Fact]
    public async Task ANewBusiness_IsClosed()
    {
        var id = _central.AddTenant("yeni").Id;
        await using var db = _kit.OpenCentral();
        Assert.Equal(CourierPackage.Closed, (await db.Tenants.SingleAsync(t => t.Id == id, Ct)).CourierPackage);
        Assert.False(await new CourierModuleGate(db).IsOpenAsync(id, Ct));
        Assert.False(await new CourierModuleGate(db).IsOpenAsync(Guid.NewGuid(), Ct));
    }

    /// <summary>Another business with the module open cannot reach the courier, although it knows the ids.</summary>
    [Fact]
    public async Task AnotherBusiness_CannotTouchTheCourier()
    {
        var (courier, token) = await _kit.AddConnectedAsync();
        var code = (await _kit.Couriers().CreateCodeAsync(_kit.TenantId, courier, Ct)).Code!;
        using var otherDatabases = new OperationalModeTestDatabases();
        var other = new CourierTestKit(new DeliveryTestKit(otherDatabases), _ => _central.CreateContext());
        await other.OpenPackageAsync();

        var panel = other.Couriers();
        Assert.Empty((await panel.ListAsync(other.TenantId, Ct))!);
        Assert.Equal(CourierOutcome.NotFound, (await panel.CreateCodeAsync(other.TenantId, courier, Ct)).Outcome);
        Assert.Equal(CourierCodeState.Ended, await panel.GetCodeStateAsync(other.TenantId, courier, code.CodeId, Ct));
        Assert.Equal(CourierOutcome.NotFound, await panel.DisconnectPhoneAsync(other.TenantId, courier, Ct));
        Assert.Equal(CourierOutcome.NotFound, (await panel.RemoveAsync(other.TenantId, courier, _restaurant.UserId, Ct)).Outcome);

        Assert.True(await _kit.WorksAsync(token));
        Assert.Equal(CourierCodeState.Waiting, await StateAsync(code));
    }

    /// <summary>
    /// The one operation closes and opens the package and keeps who did it and when. What changes nothing leaves no record.
    /// </summary>
    [Fact]
    public async Task ThePackage_ClosesAndOpens_AndEveryChangeIsRecorded()
    {
        await using var db = _kit.OpenCentral();
        var service = new CourierPackageService(db, _restaurant.Clock, NullLogger<CourierPackageService>.Instance);
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());
        Task<CourierPackageResult> SetAsync(CourierPackage package, Guid admin, Guid? tenantId = null) =>
            service.SetAsync(tenantId ?? _kit.TenantId, package, CourierPackageActor.CentralAdmin(admin), Ct);

        Assert.Equal(new CourierPackageResult(CourierPackageOutcome.Changed, "Kurgu Ocakbaşı"), await SetAsync(CourierPackage.Closed, first));
        Assert.Equal(CourierPackageOutcome.Unchanged, (await SetAsync(CourierPackage.Closed, second)).Outcome);
        Assert.Equal(CourierPackageOutcome.InvalidPackage, (await SetAsync(RetiredLevel, first)).Outcome);
        Assert.Equal(CourierPackageOutcome.InvalidPackage, (await SetAsync((CourierPackage)9, first)).Outcome);
        Assert.Equal(CourierPackageOutcome.TenantNotFound, (await SetAsync(CourierPackage.Open, first, Guid.NewGuid())).Outcome);
        _restaurant.Clock.Now += TimeSpan.FromHours(1);
        Assert.Equal(CourierPackageOutcome.Changed, (await SetAsync(CourierPackage.Open, second)).Outcome);
        Assert.Equal(CourierPackageOutcome.Changed, (await SetAsync(CourierPackage.Closed, second)).Outcome);

        Assert.False(await new CourierModuleGate(db).IsOpenAsync(_kit.TenantId, Ct));
        var now = _restaurant.Clock.UtcNow;
        var changes = await db.CourierPackageChanges.AsNoTracking().OrderBy(c => c.Id).ToListAsync(Ct);
        Assert.Equal(
            [
                (_kit.TenantId, CourierPackage.Open, CourierPackage.Closed, CourierPackageActorKind.CentralAdmin, first, now.AddHours(-1)),
                (_kit.TenantId, CourierPackage.Closed, CourierPackage.Open, CourierPackageActorKind.CentralAdmin, second, now),
                (_kit.TenantId, CourierPackage.Open, CourierPackage.Closed, CourierPackageActorKind.CentralAdmin, second, now)
            ],
            changes.Select(c => (c.TenantId, c.Before, c.After, c.ActorKind, c.ActorId, c.ChangedAtUtc)));
    }

    /// <summary>
    /// 2 was a second level of the package. A business whose row still holds it is open: the module works, opening it again
    /// changes nothing, and it can be closed.
    /// </summary>
    [Fact]
    public async Task ARowWithTheRetiredLevel_IsAnOpenPackage()
    {
        await _kit.ChangeTenantAsync(t => t.CourierPackage = RetiredLevel);
        await using var db = _kit.OpenCentral();
        var service = new CourierPackageService(db, _restaurant.Clock, NullLogger<CourierPackageService>.Instance);
        var admin = CourierPackageActor.CentralAdmin(Guid.NewGuid());

        Assert.True(await new CourierModuleGate(db).IsOpenAsync(_kit.TenantId, Ct));
        Assert.Equal(CourierPackageOutcome.Unchanged, (await service.SetAsync(_kit.TenantId, CourierPackage.Open, admin, Ct)).Outcome);
        Assert.False(await db.CourierPackageChanges.AnyAsync(Ct));

        Assert.Equal(CourierPackageOutcome.Changed, (await service.SetAsync(_kit.TenantId, CourierPackage.Closed, admin, Ct)).Outcome);

        Assert.False(await new CourierModuleGate(db).IsOpenAsync(_kit.TenantId, Ct));
        var change = await db.CourierPackageChanges.AsNoTracking().SingleAsync(Ct);
        Assert.Equal((RetiredLevel, CourierPackage.Closed), (change.Before, change.After));
    }

    /// <summary>Only a business on Wasla Orders gets a package. One that left with a package can still be closed.</summary>
    [Theory]
    [InlineData(TenantProduct.Pos)]
    [InlineData(TenantProduct.MovingToPos)]
    [InlineData(TenantProduct.MovingToOrders)]
    public async Task ABusinessThatIsNotOnOrders_CannotBeOpened_OnlyClosed(TenantProduct product)
    {
        await _kit.ChangeTenantAsync(t => t.Product = product);
        await using var db = _kit.OpenCentral();
        var service = new CourierPackageService(db, _restaurant.Clock, NullLogger<CourierPackageService>.Instance);
        var admin = CourierPackageActor.CentralAdmin(Guid.NewGuid());

        Assert.Equal(CourierPackageOutcome.Changed, (await service.SetAsync(_kit.TenantId, CourierPackage.Closed, admin, Ct)).Outcome);
        Assert.Equal(CourierPackageOutcome.NotOrdersTenant, (await service.SetAsync(_kit.TenantId, CourierPackage.Open, admin, Ct)).Outcome);
        Assert.Equal(CourierPackage.Closed, await db.Tenants.Where(t => t.Id == _kit.TenantId).Select(t => t.CourierPackage).SingleAsync(Ct));
    }

    // ---- Cutting the phone and removing the courier -------------------------------------------------------------------------

    [Fact]
    public async Task ADisconnectedPhone_StopsAtOnce_AndTheCourierStays()
    {
        var (courier, token) = await _kit.AddConnectedAsync();
        var code = (await _kit.Couriers().CreateCodeAsync(_kit.TenantId, courier, Ct)).Code!;

        Assert.Equal(CourierOutcome.Done, await _kit.Couriers().DisconnectPhoneAsync(_kit.TenantId, courier, Ct));

        Assert.False(await _kit.WorksAsync(token));
        Assert.Equal(CourierConnectOutcome.InvalidCode, (await _kit.ConnectAsync(code.QrText)).Outcome);
        Assert.False(Assert.Single((await _kit.Couriers().ListAsync(_kit.TenantId, Ct))!).Connected);
        var again = (await _kit.Couriers().CreateCodeAsync(_kit.TenantId, courier, Ct)).Code!;
        Assert.Equal(CourierConnectOutcome.Connected, (await _kit.ConnectAsync(again.Digits)).Outcome);
    }

    [Fact]
    public async Task ARemovedCourier_LosesTheirPhone_AndKeepsOnlyTheirName()
    {
        var (courier, token) = await _kit.AddConnectedAsync(phoneNumber: "05321234567");
        var code = (await _kit.Couriers().CreateCodeAsync(_kit.TenantId, courier, Ct)).Code!;

        Assert.Equal(new CourierRemoval(CourierOutcome.Done), await RemoveAsync(courier));

        Assert.False(await _kit.WorksAsync(token));
        Assert.Null(await _kit.ReadPhoneAsync(courier));
        Assert.Equal(CourierConnectOutcome.InvalidCode, (await _kit.ConnectAsync(code.QrText)).Outcome);
        Assert.Empty((await _kit.Couriers().ListAsync(_kit.TenantId, Ct))!);
        var row = await _kit.ReadCourierAsync(courier);
        Assert.Equal(("Okan Örnek", null), (row.Name, row.PhoneNumber));
        Assert.NotNull(row.RemovedAt);

        Assert.Equal(CourierOutcome.NotFound, (await RemoveAsync(courier)).Outcome);
        Assert.Equal(CourierOutcome.NotFound, (await _kit.Couriers().CreateCodeAsync(_kit.TenantId, courier, Ct)).Outcome);
        var orderId = await _restaurant.OrderAsync();
        Assert.Equal(DeliveryOutcome.CourierNotFound,
            Assert.Single(await _restaurant.Deliveries().AssignAsync(_kit.TenantId, courier, [orderId], _restaurant.UserId, Ct)).Outcome);
    }

    /// <summary>The tenant's database has the last word: whatever CentralDb still holds, a removed courier's phone is nobody's.</summary>
    [Fact]
    public async Task AnAccessThatOutlivesTheRemoval_BelongsToNobody()
    {
        var (courier, token) = await _kit.AddConnectedAsync();
        var code = (await _kit.Couriers().CreateCodeAsync(_kit.TenantId, courier, Ct)).Code!;
        await using (var db = await _restaurant.OpenAsync())
            await db.Couriers.ExecuteUpdateAsync(s => s.SetProperty(c => c.RemovedAt, (DateTime?)DateTime.UtcNow), Ct);

        Assert.False(await _kit.WorksAsync(token));
        Assert.Equal(CourierConnectOutcome.InvalidCode, (await _kit.ConnectAsync(code.QrText)).Outcome);
    }

    /// <summary>
    /// The courier is out with two packages and has a third at the restaurant. All three can be given to somebody else: the
    /// one at the restaurant as before; the ones on the road without telling the platform a second time that they left.
    /// </summary>
    [Fact]
    public async Task PackagesOfARemovedCourier_GoBackToTheRestaurant()
    {
        var (courier, _) = await _kit.AddConnectedAsync();
        var trendyol = await _restaurant.OrderAsync();
        var yemeksepeti = await _restaurant.OrderAsync(FoodPlatform.Yemeksepeti);
        var waiting = await _restaurant.OrderAsync();
        var onTheWay = new[] { await _restaurant.AssignAsync(courier, trendyol), await _restaurant.AssignAsync(courier, yemeksepeti) };
        var assigned = await _restaurant.AssignAsync(courier, waiting);
        foreach (var delivery in onTheWay)
            Assert.Equal(DeliveryOutcome.Done, await _restaurant.LeaveAsync(courier, delivery));
        var before = await _restaurant.ReadOrderAsync(trendyol);
        Assert.Equal((1, 2), Held(Assert.Single((await _kit.Couriers().ListAsync(_kit.TenantId, Ct))!)));

        Assert.Equal(new CourierRemoval(CourierOutcome.Done, ReturnedPackages: 1, PackagesOnTheWay: 2), await RemoveAsync(courier));

        Assert.Equal(DeliveryStatus.Withdrawn, (await _restaurant.ReadDeliveryAsync(assigned)).Status);
        Assert.Equal(OrderStatus.ReadyForPickup, (await _restaurant.ReadOrderAsync(waiting)).InternalStatus);
        foreach (var delivery in onTheWay)
        {
            var row = await _restaurant.ReadDeliveryAsync(delivery);
            Assert.Equal((DeliveryStatus.Undelivered, UndeliveredReason.CourierRemoved), (row.Status, row.UndeliveredReason));
            Assert.Equal(["Assigned by Restaurant user", "Departed by Courier courier", "Undelivered by Restaurant user"], await _restaurant.HistoryAsync(delivery));
        }

        // The order stays on the way, does not close on its own, and every open screen hears about the change.
        var after = await _restaurant.ReadOrderAsync(trendyol);
        Assert.Equal((OrderStatus.OnTheWay, before.OnTheWayAt, before.ChangeVersion + 1), (after.InternalStatus, after.OnTheWayAt, after.ChangeVersion));
        Assert.Contains(after.ChangeVersion, _restaurant.Notifier.VersionsFor(trendyol));
        Assert.NotNull(Assert.Single(await _restaurant.TripsAsync(courier)).EndedAt);
        _restaurant.Clock.Now += TimeSpan.FromHours(3);
        Assert.Equal(0, await _restaurant.CloseDueAsync());

        var (next, _) = await _kit.AddConnectedAsync("Emre Örnek");
        foreach (var orderId in new[] { trendyol, yemeksepeti, waiting })
            Assert.Equal(DeliveryOutcome.Done, await _restaurant.LeaveAsync(next, await _restaurant.AssignAsync(next, orderId)));
        Assert.Equal(["left"], _restaurant.TrendyolGo.CallsFor(trendyol));
        Assert.Equal(["left"], _restaurant.Yemeksepeti.CallsFor(yemeksepeti));
        Assert.Equal(["left"], _restaurant.TrendyolGo.CallsFor(waiting));
    }

    /// <summary>The courier may have handed the package over before the removal: the restaurant ends the order with its own button.</summary>
    [Fact]
    public async Task APackageOnTheRoad_CanStillBeMarkedDeliveredByTheRestaurant()
    {
        var (courier, _) = await _kit.AddConnectedAsync();
        var orderId = await _restaurant.OrderAsync();
        await _restaurant.LeaveAsync(courier, await _restaurant.AssignAsync(courier, orderId));
        await RemoveAsync(courier);

        await _restaurant.Orders().MarkDeliveredAsync(_kit.TenantId, orderId, Ct);

        Assert.Equal(OrderStatus.Delivered, (await _restaurant.ReadOrderAsync(orderId)).InternalStatus);
        Assert.Equal(["left", "delivered"], _restaurant.TrendyolGo.CallsFor(orderId));
    }

    /// <summary>
    /// The departure went to the platform, no answer came, and the process stopped before the delivery was moved. The
    /// platform may have the departure, so the package counts as gone and is not reported again.
    /// </summary>
    [Fact]
    public async Task APackageWhoseDepartureWasNeverRecorded_CountsAsGone()
    {
        var (courier, _) = await _kit.AddConnectedAsync();
        var orderId = await _restaurant.OrderAsync();
        var deliveryId = await _restaurant.AssignAsync(courier, orderId);
        await using (var db = await _restaurant.OpenAsync())
        {
            await db.Orders.Where(o => o.Id == orderId).ExecuteUpdateAsync(s => s
                .SetProperty(o => o.ProviderCallTarget, (OrderStatus?)OrderStatus.OnTheWay)
                .SetProperty(o => o.ProviderCallStartedAt, (DateTime?)DateTime.UtcNow), Ct);
        }

        Assert.Equal(new CourierRemoval(CourierOutcome.Done, PackagesOnTheWay: 1), await RemoveAsync(courier));

        var delivery = await _restaurant.ReadDeliveryAsync(deliveryId);
        Assert.Equal((DeliveryStatus.Undelivered, null), (delivery.Status, delivery.DepartedAt));
        var next = await _restaurant.CourierAsync();
        Assert.Equal(DeliveryOutcome.DoneWithoutPlatformAnswer, await _restaurant.LeaveAsync(next, await _restaurant.AssignAsync(next, orderId)));
        Assert.Empty(_restaurant.TrendyolGo.CallsFor(orderId));
    }

    /// <summary>"The courier was removed" is written by the removal alone.</summary>
    [Fact]
    public async Task NobodyReports_CourierRemoved_AsAReason()
    {
        var courier = await _restaurant.CourierAsync();
        var deliveryId = await _restaurant.AssignAsync(courier, await _restaurant.OrderAsync());
        await _restaurant.LeaveAsync(courier, deliveryId);

        Assert.Equal(DeliveryOutcome.InvalidReason, await _restaurant.Deliveries().ReportUndeliveredAsync(
            _kit.TenantId, deliveryId, UndeliveredReason.CourierRemoved, DeliveryActor.Courier(courier), Ct));
    }

    // ---- Closing the package while couriers are out ----------------------------------------------------------------------------

    /// <summary>The order's own buttons do not ask the module, so a package on the road is finished without it, and its delivery follows.</summary>
    [Fact]
    public async Task WhenThePackageCloses_TheRestaurantFinishesOpenOrdersWithTheirOwnButtons()
    {
        var (courier, _) = await _kit.AddConnectedAsync();
        _restaurant.Module = new CourierModuleGate(_kit.OpenCentral());
        var (onTheRoad, waiting) = (await _restaurant.OrderAsync(), await _restaurant.OrderAsync());
        var (first, second) = (await _restaurant.AssignAsync(courier, onTheRoad), await _restaurant.AssignAsync(courier, waiting));
        await _restaurant.LeaveAsync(courier, first);

        await _kit.ChangeTenantAsync(t => t.CourierPackage = CourierPackage.Closed);

        Assert.Equal(DeliveryOutcome.ModuleClosed, await _restaurant.LeaveAsync(courier, second));
        await _restaurant.Orders().MarkDeliveredAsync(_kit.TenantId, onTheRoad, Ct);
        await _restaurant.Orders().MarkOnTheWayAsync(_kit.TenantId, waiting, Ct);
        await _restaurant.Orders().MarkDeliveredAsync(_kit.TenantId, waiting, Ct);

        Assert.All([first, second], id => Assert.Equal(DeliveryStatus.Delivered, _restaurant.ReadDeliveryAsync(id).GetAwaiter().GetResult().Status));
        Assert.Equal(["left", "delivered"], _restaurant.TrendyolGo.CallsFor(onTheRoad));
        Assert.Equal(["left", "delivered"], _restaurant.TrendyolGo.CallsFor(waiting));
    }

    // ---- The week --------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task TheList_CountsDeliveriesSinceMonday()
    {
        // Wednesday 30 December 2026, 10:00 in Türkiye; the week began on Sunday 21:00 UTC.
        _restaurant.Clock.Now = new DateTimeOffset(2026, 12, 30, 7, 0, 0, TimeSpan.Zero);
        var monday = new DateTime(2026, 12, 27, 21, 0, 0, DateTimeKind.Utc);
        Assert.Equal(monday, CourierManagementService.WeekStartUtc(_restaurant.Clock.UtcNow));
        Assert.Equal(monday, CourierManagementService.WeekStartUtc(monday));
        Assert.Equal(monday.AddDays(-7), CourierManagementService.WeekStartUtc(monday.AddTicks(-1)));

        var courier = await _restaurant.CourierAsync();
        await using (var db = await _restaurant.OpenAsync())
        {
            foreach (var (status, at) in new[] { (DeliveryStatus.Delivered, monday), (DeliveryStatus.Delivered, monday.AddMinutes(-1)), (DeliveryStatus.Cancelled, monday.AddHours(1)) })
            {
                db.Deliveries.Add(new Delivery
                {
                    OrderId = await _restaurant.OrderAsync(), CourierId = courier, Attempt = 1, Status = status, AssignedAt = at, DeliveredAt = at, UpdatedAt = at
                });
            }

            await db.SaveChangesAsync(Ct);
        }

        Assert.Equal(1, Assert.Single((await _kit.Couriers().ListAsync(_kit.TenantId, Ct))!).DeliveredThisWeek);
    }

    private static (int, int) Held(CourierSummary courier) => (courier.PackagesAtRestaurant, courier.PackagesOnTheWay);

    private Task<CourierRemoval> RemoveAsync(Guid courier) => _kit.Couriers().RemoveAsync(_kit.TenantId, courier, _restaurant.UserId, Ct);

    private Task<CourierCodeState> StateAsync(CourierConnectionCode code) => _kit.Couriers().GetCodeStateAsync(_kit.TenantId, code.CourierId, code.CodeId, Ct);
}
