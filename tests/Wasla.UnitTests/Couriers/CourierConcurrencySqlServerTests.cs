using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.Couriers;
using Wasla.Application.Abstractions.Deliveries;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Couriers;
using Wasla.UnitTests.Billing;
using Wasla.UnitTests.Deliveries;
using Wasla.UnitTests.Orders;

namespace Wasla.UnitTests.Couriers;

/// <summary>
/// WAS-381 under real simultaneous calls on SQL Server: a throwaway CentralDb and tenant database, with own services,
/// contexts and connection pools per caller, as separate processes would have. Callers are released together at one
/// barrier; the running step of an order is held open at the platform, never by a fixed time. They run in both read modes
/// a database can have: readers that wait for writers, and row versioning (<c>READ_COMMITTED_SNAPSHOT</c>), which EF Core
/// turns on in every database it creates itself.
/// </summary>
public sealed class CourierConcurrencySqlServerTests(SqlServerCentralDatabase central, SqlServerTenantDatabase tenant)
    : CourierConcurrencyTests(central, tenant, rowVersioning: false);

/// <inheritdoc cref="CourierConcurrencySqlServerTests"/>
public sealed class CourierConcurrencyRowVersioningSqlServerTests(SqlServerCentralDatabase central, SqlServerTenantDatabase tenant)
    : CourierConcurrencyTests(central, tenant, rowVersioning: true);

/// <inheritdoc cref="CourierConcurrencySqlServerTests"/>
public abstract class CourierConcurrencyTests(SqlServerCentralDatabase central, SqlServerTenantDatabase tenant, bool rowVersioning)
    : IClassFixture<SqlServerCentralDatabase>, IClassFixture<SqlServerTenantDatabase>, IAsyncLifetime
{
    private const int Callers = 8;
    private const int Rounds = 5;

    private readonly DeliveryTestKit _restaurant = new(tenant.Instance("inspector"), tenant.Instance);
    private CourierTestKit _kit = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await using (var setup = central.Open("Setup"))
            await SetReadModeAsync(setup);
        await using (var setup = tenant.Open("Setup"))
            await SetReadModeAsync(setup);
        _kit = new CourierTestKit(_restaurant, central.Open);
        await _kit.OpenPackageAsync();
        await using var db = _kit.OpenCentral();
        await db.CourierCodeTries.ExecuteDeleteAsync(Ct);
    }

    private async Task SetReadModeAsync(DbContext db)
    {
        var on = rowVersioning ? "ON" : "OFF";
        await db.Database.ExecuteSqlRawAsync(
            $"IF (SELECT is_read_committed_snapshot_on FROM sys.databases WHERE database_id = DB_ID()) <> {(rowVersioning ? 1 : 0)} " +
            $"ALTER DATABASE CURRENT SET READ_COMMITTED_SNAPSHOT {on} WITH ROLLBACK IMMEDIATE;", Ct);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>
    /// Eight phones look at one code and then connect with it, half scanning and half typing: one connects, and only its
    /// token works. A look sees the two names, or a code that is used.
    /// </summary>
    [Fact]
    public async Task OneCodeUsedByEightPhonesAtOnce_ConnectsOne()
    {
        for (var round = 0; round < Rounds; round++)
        {
            var code = await _kit.AddAsync($"Kurye {round}");
            // The phones that come too late use up the tries all networks share; every round has its own.
            await using (var db = _kit.OpenCentral())
                await db.CourierCodeTries.ExecuteDeleteAsync(Ct);

            var results = await RaceAsync(Callers, async i =>
            {
                var (text, network, phone) = (i % 2 == 0 ? code.QrText : code.Digits, $"203.0.113.{(round * Callers) + i}", $"phone-{i}");
                var look = await _kit.LookAsync(text, network, phone);
                Assert.True(
                    look == new CourierCodeLook(CourierConnectOutcome.Connected, $"Kurye {round}", "Kurgu Ocakbaşı") || look == new CourierCodeLook(CourierConnectOutcome.InvalidCode),
                    look.ToString());
                return await _kit.ConnectAsync(text, network, phone);
            });

            var winner = Assert.Single(results, r => r.Outcome == CourierConnectOutcome.Connected);
            Assert.All(results.Where(r => r != winner), r => Assert.Equal((CourierConnectOutcome.InvalidCode, null), (r.Outcome, r.Token)));
            Assert.True(await _kit.WorksAsync(winner.Token!));
        }
    }

    /// <summary>Two people press "new code" together, also for a courier without a row yet: one code is left, and it works.</summary>
    [Fact]
    public async Task NewCodesMadeAtOnce_LeaveOneThatWorks()
    {
        for (var round = 0; round < Rounds; round++)
        {
            var courier = await _restaurant.CourierAsync($"Kurye {round}");

            var codes = await RaceAsync(Callers, i => _kit.Couriers($"panel-{i}").CreateCodeAsync(_kit.TenantId, courier, Ct));

            Assert.All(codes, c => Assert.Equal(CourierOutcome.Done, c.Outcome));
            var left = (await _kit.ReadPhoneAsync(courier))!;
            foreach (var code in codes.Select(c => c.Code!).OrderBy(c => c.CodeId == left.CodeId))
            {
                Assert.Equal(
                    code.CodeId == left.CodeId ? CourierConnectOutcome.Connected : CourierConnectOutcome.InvalidCode,
                    (await _kit.ConnectAsync(code.QrText)).Outcome);
            }
        }
    }

    /// <summary>Wrong codes sent together, to look and to connect, cannot pass the network's limit together, also when the counter does not exist yet.</summary>
    [Fact]
    public async Task WrongCodesSentAtOnce_StayWithinTheLimit()
    {
        var code = await _kit.AddAsync();

        var results = await RaceAsync(Callers * 2, async i => i % 2 == 0
            ? (await _kit.ConnectAsync(CourierTestKit.WrongDigits(code, i), "198.51.100.7", $"phone-{i}")).Outcome
            : (await _kit.LookAsync(CourierTestKit.WrongDigits(code, i), "198.51.100.7", $"phone-{i}")).Outcome);

        Assert.Equal(CourierLimits.TriesPerNetwork, results.Count(r => r == CourierConnectOutcome.InvalidCode));
        Assert.Equal((Callers * 2) - CourierLimits.TriesPerNetwork, results.Count(r => r == CourierConnectOutcome.TooManyTries));
    }

    /// <summary>
    /// Typed codes sent together while no counter exists yet: every one of them is within its limits, so none is refused,
    /// although the tries make the common counter at the same moment.
    /// </summary>
    [Fact]
    public async Task FirstTriesSentAtOnce_AreAllChecked()
    {
        var code = await _kit.AddAsync();
        for (var round = 0; round < Rounds * 4; round++)
        {
            await using (var db = _kit.OpenCentral())
                await db.CourierCodeTries.ExecuteDeleteAsync(Ct);

            var results = await RaceAsync(Callers, i => _kit.ConnectAsync(CourierTestKit.WrongDigits(code, i), $"198.51.100.{i}", $"phone-{i}"));

            Assert.All(results, r => Assert.Equal(CourierConnectOutcome.InvalidCode, r.Outcome));
            await using var after = _kit.OpenCentral();
            Assert.Equal([1, 1, 1, 1, 1, 1, 1, 1, Callers], await after.CourierCodeTries.Select(t => t.Count).OrderBy(c => c).ToListAsync(Ct));
        }
    }

    /// <summary>Several changes of one package at once: the records form one chain that ends at the stored package.</summary>
    [Fact]
    public async Task PackageChangesMadeAtOnce_LeaveAnUnbrokenHistory()
    {
        var packages = Enum.GetValues<CourierPackage>();
        await RaceAsync(Callers, async i =>
        {
            await using var db = _kit.OpenCentral($"admin-{i}");
            var service = new CourierPackageService(db, TimeProvider.System, NullLogger<CourierPackageService>.Instance);
            for (var n = 0; n < Rounds; n++)
                await service.SetAsync(_kit.TenantId, packages[(i + n) % packages.Length], CourierPackageActor.CentralAdmin(Guid.NewGuid()), Ct);
            return i;
        });

        await using var after = _kit.OpenCentral();
        var changes = await after.CourierPackageChanges.Where(c => c.TenantId == _kit.TenantId).OrderBy(c => c.Id).ToListAsync(Ct);
        Assert.NotEmpty(changes);
        Assert.Equal(changes.Select(c => c.Before), changes.Select(c => c.After).Prepend(CourierPackage.Basic).SkipLast(1));
        Assert.Equal(changes[^1].After, await after.Tenants.Where(t => t.Id == _kit.TenantId).Select(t => t.CourierPackage).SingleAsync(Ct));
    }

    /// <summary>A phone that connects while the courier is being removed never keeps an access.</summary>
    [Fact]
    public async Task AConnectionRacingTheRemoval_NeverKeepsAccess()
    {
        for (var round = 0; round < Rounds * 2; round++)
        {
            var code = await _kit.AddAsync($"Kurye {round}");
            CourierPhoneConnection? connection = null;

            await RaceAsync(2, async i =>
            {
                if (i == 0)
                    connection = await _kit.ConnectAsync(code.QrText);
                else
                    Assert.Equal(CourierOutcome.Done, (await RemoveAsync(code.CourierId)).Outcome);
                return i;
            });

            Assert.False(await _kit.WorksAsync(connection!.Token ?? "none"));
            Assert.Null(await _kit.ReadPhoneAsync(code.CourierId));
        }
    }

    /// <summary>
    /// Orders are given to the courier, leave and are delivered while two people remove the courier. Afterwards no package
    /// is left with them, and every order that was not delivered can be given to somebody else.
    /// </summary>
    [Fact]
    public async Task RemovingACourierWhoIsWorking_LeavesNoPackageWithThem()
    {
        for (var round = 0; round < Rounds; round++)
        {
            var (courier, _) = await _kit.AddConnectedAsync($"Kurye {round}");
            var orders = new[] { await _restaurant.OrderAsync(), await _restaurant.OrderAsync(), await _restaurant.OrderAsync(FoodPlatform.Yemeksepeti), await _restaurant.OrderAsync() };
            var leaving = await _restaurant.AssignAsync(courier, orders[0]);
            var onTheRoad = await _restaurant.AssignAsync(courier, orders[1]);
            Assert.Equal(DeliveryOutcome.Done, await _restaurant.LeaveAsync(courier, onTheRoad));

            var removals = new CourierOutcome[2];
            await RaceAsync(5, async i =>
            {
                switch (i)
                {
                    case 0: await _restaurant.LeaveAsync(courier, leaving, "phone"); break;
                    case 1: await _restaurant.Deliveries("phone").CompleteAsync(_kit.TenantId, onTheRoad, null, DeliveryActor.Courier(courier), Ct); break;
                    case 2: await _restaurant.Deliveries("person").AssignAsync(_kit.TenantId, courier, orders[2..], _restaurant.UserId, Ct); break;
                    default: removals[i - 3] = (await RemoveAsync(courier, $"panel-{i}")).Outcome; break;
                }

                return i;
            });

            Assert.Equal([CourierOutcome.Done, CourierOutcome.NotFound], removals.Order());
            await using var db = await _restaurant.OpenAsync();
            Assert.False(await db.Deliveries.AnyAsync(d => d.CourierId == courier && (d.Status == DeliveryStatus.Assigned || d.Status == DeliveryStatus.OnTheWay), Ct));
            Assert.False(await db.DeliveryTrips.AnyAsync(t => t.CourierId == courier && t.EndedAt == null, Ct));

            var next = await _restaurant.CourierAsync();
            foreach (var orderId in orders)
            {
                if ((await _restaurant.ReadOrderAsync(orderId)).InternalStatus != OrderStatus.Delivered)
                    await _restaurant.AssignAsync(next, orderId);
            }
        }
    }

    /// <summary>
    /// The platform has not answered the departure yet. The phone's access ends at once, but the courier is not removed
    /// over a running step: the caller is told, and the repeated removal finds the package on the road.
    /// </summary>
    [Fact]
    public async Task ARunningDeparture_KeepsTheCourier_ButNotTheirPhone()
    {
        var (courier, token) = await _kit.AddConnectedAsync();
        var orderId = await _restaurant.OrderAsync();
        var deliveryId = await _restaurant.AssignAsync(courier, orderId);
        var entered = _restaurant.TrendyolGo.Hold();
        var leaving = _restaurant.LeaveAsync(courier, deliveryId, "phone");
        await entered.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        // The kit's clock stands still for reads, but its timers run, so this waits for the real retries.
        Assert.Equal(new CourierRemoval(CourierOutcome.Busy), await RemoveAsync(courier));
        Assert.False(await _kit.WorksAsync(token));
        Assert.Null((await _kit.ReadCourierAsync(courier)).RemovedAt);

        _restaurant.TrendyolGo.Release();
        await leaving;
        Assert.Equal(new CourierRemoval(CourierOutcome.Done, PackagesOnTheWay: 1), await RemoveAsync(courier));
        Assert.Equal(["left"], _restaurant.TrendyolGo.CallsFor(orderId));
    }

    private Task<CourierRemoval> RemoveAsync(Guid courier, string instance = "panel") =>
        _kit.Couriers(instance).RemoveAsync(_kit.TenantId, courier, _restaurant.UserId, Ct);

    /// <summary>Starts every caller at the same moment from its own thread and waits for all of them.</summary>
    private static async Task<T[]> RaceAsync<T>(int callers, Func<int, Task<T>> call)
    {
        using var start = new Barrier(callers);
        return await Task.WhenAll(Enumerable.Range(0, callers).Select(i => Task.Factory.StartNew(
            async () =>
            {
                start.SignalAndWait(Ct);
                return await call(i);
            }, Ct, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap())).WaitAsync(TimeSpan.FromMinutes(1), Ct);
    }
}
