using System.Data.Common;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Wasla.Application.Abstractions.Reports;
using Wasla.Application.Reports;
using Wasla.Application.Time;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Services;
using Wasla.UnitTests.Orders;

namespace Wasla.UnitTests.Reports;

/// <summary>
/// WAS-202: which intervals count, and their median and 90th percentile, on a real SQL Server. The expected percentiles
/// are the server's own PERCENTILE_CONT over the same rows. Every test starts from an empty Orders table.
/// </summary>
public sealed class OrderDurationReportSqlServerTests(SqlServerTenantDatabase database) : IClassFixture<SqlServerTenantDatabase>
{
    private const OrderMilestoneSource Operator = OrderMilestoneSource.OperatorAction;
    private const OrderMilestoneSource Sync = OrderMilestoneSource.ObservedBySync;
    private const OrderMilestoneSource Automatic = OrderMilestoneSource.AutomaticApproval;

    private static readonly DateTime Placed = new(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);
    private readonly Guid _tenantId = Guid.NewGuid();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static OrderReportFilter Filter(string day = "2026-12-20", string? platform = null) =>
        OrderReportFilters.Resolve("custom", day, day, platform, new DateTime(2026, 12, 27, 10, 0, 0, DateTimeKind.Utc), TimeZoneHelper.ResolveTurkeyTimeZone()).Filter!;

    [Fact]
    public async Task EachStage_MeasuresOnlyTheSourcesItMayUse_AndSaysHowManyItLeftOut()
    {
        await SeedAsync(
            // Measured in every stage; its courier was the platform's, so the departure is one Wasla saw.
            O(accepted: (60, Operator), ready: (660, Operator), left: (900, Sync)),
            // Approved automatically: apart from the approval stage, but it starts the preparation. The restaurant's own courier.
            O(accepted: (5, Automatic), ready: (605, Operator), left: (700, Operator)),
            // Accepted and ready on the platform's panel: seen, not exact.
            O(accepted: (60, Sync), ready: (660, Sync), left: (900, Sync)),
            // Stored before sources existed.
            O(accepted: (60, null), ready: null, left: null),
            // Negative, and longer than four hours; four hours exactly still counts.
            O(accepted: (60, Operator), ready: (30, Operator), left: (900, Sync)),
            O(accepted: (60, Operator), ready: (60 + 14401, Operator), left: (60 + 14401 + 14400, Sync)),
            // Not an order of these stages: a pre-order, a new order, a rejected one, and a day outside the filter.
            O(accepted: (60, Operator), ready: (660, Operator), left: (900, Sync), edit: o => o.IsPreOrder = true),
            O(accepted: null, ready: null, left: null, OrderStatus.New),
            O(accepted: null, ready: null, left: null, OrderStatus.Cancelled),
            O(accepted: (60, Operator), ready: (660, Operator), left: (900, Sync), edit: o => o.CreatedAtPlatform = Placed.AddDays(1)),
            // Accepted, then cancelled: it did wait for its approval.
            O(accepted: (120, Operator), ready: null, left: null, OrderStatus.Cancelled),
            // No order time from the platform: when it was placed is not known.
            O(accepted: (60, Operator), ready: null, left: null, OrderStatus.Preparing, o => o.CreatedAtPlatform = null),
            // Collected by the customer: no courier to wait for.
            O(accepted: (60, Operator), ready: (660, Operator), left: null, edit: o => o.FulfillmentMode = OrderFulfillmentMode.CustomerPickup));

        var stages = await Service().GetDurationsAsync(_tenantId, Filter(), Ct);

        Assert.Equal(
            [
                new OrderStageDuration(OrderDurationStage.Acceptance, 8, 5, 0, 1, null, null),
                new OrderStageDuration(OrderDurationStage.Preparation, 7, 3, 2, 0, null, null),
                new OrderStageDuration(OrderDurationStage.CourierWait, 6, 4, 0, 3, null, null)
            ],
            stages);
    }

    [Theory]
    [InlineData(20)]
    [InlineData(21)]
    [InlineData(57)]
    public async Task Percentiles_AreTheServersOwn_FromTheMinimumSampleOn(int orders)
    {
        var random = new Random(orders);
        await SeedAsync(Enumerable.Range(0, orders).Select(_ => O(accepted: (0, Operator), ready: (random.Next(1, 40) * 30 + random.Next(2), Operator), left: null, OrderStatus.ReadyForPickup)).ToArray());

        var stage = (await Service().GetDurationsAsync(_tenantId, Filter(), Ct)).Single(s => s.Stage == OrderDurationStage.Preparation);

        await using var db = database.Open();
        var expected = (await db.Database.SqlQueryRaw<string>("""
            SELECT DISTINCT CONVERT(varchar(40), PERCENTILE_CONT(0.5) WITHIN GROUP (ORDER BY DATEDIFF(second, AcceptedAt, ReadyAt)) OVER ()) + ' '
                          + CONVERT(varchar(40), PERCENTILE_CONT(0.9) WITHIN GROUP (ORDER BY DATEDIFF(second, AcceptedAt, ReadyAt)) OVER ()) AS [Value]
            FROM Orders
            """).ToListAsync(Ct)).Single().Split(' ').Select(v => decimal.Parse(v, CultureInfo.InvariantCulture)).ToList();
        Assert.Equal(orders, stage.MeasuredCount);
        Assert.Equal(Math.Round(expected[0], MidpointRounding.AwayFromZero), (decimal)stage.Median!.Value.TotalSeconds);
        Assert.Equal(Math.Round(expected[1], MidpointRounding.AwayFromZero), (decimal)stage.Percentile90!.Value.TotalSeconds);
    }

    [Fact]
    public async Task OneOrderFewerThanTheMinimum_HasCountsButNoTimes()
    {
        await SeedAsync(Enumerable.Range(0, OrderDurations.MinimumSample - 1).Select(_ => O(accepted: (30, Operator), ready: null, left: null, OrderStatus.Preparing)).ToArray());

        var stage = (await Service().GetDurationsAsync(_tenantId, Filter(), Ct))[0];

        Assert.Equal((19, 19), (stage.EligibleCount, stage.MeasuredCount));
        Assert.Equal((null, null), (stage.Median, stage.Percentile90));
    }

    /// <summary>A restaurant with automatic approval on: its own approval time and coverage come only from what a person approved.</summary>
    [Fact]
    public async Task AutomaticApprovals_NeverChangeTheApprovalTime()
    {
        await SeedAsync(Enumerable.Range(0, 20).Select(_ => O(accepted: (120, Operator), ready: null, left: null, OrderStatus.Preparing))
            .Concat(Enumerable.Range(0, 200).Select(_ => O(accepted: (3, Automatic), ready: null, left: null, OrderStatus.Preparing))).ToArray());
        var twoMinutes = TimeSpan.FromMinutes(2);
        Assert.Equal(new OrderStageDuration(OrderDurationStage.Acceptance, 20, 20, 0, 200, twoMinutes, twoMinutes), (await Service().GetDurationsAsync(_tenantId, Filter(), Ct))[0]);

        await SeedAsync(Enumerable.Range(0, 30).Select(_ => O(accepted: (3, Automatic), ready: null, left: null, OrderStatus.Preparing)).ToArray());
        Assert.Equal(new OrderStageDuration(OrderDurationStage.Acceptance, 0, 0, 0, 30, null, null), (await Service().GetDurationsAsync(_tenantId, Filter(), Ct))[0]);
    }

    /// <summary>A stage across a local midnight belongs to the day the order was placed; the other tenant sees its own orders.</summary>
    [Fact]
    public async Task TheOrdersDayDecides_AndEachStageIsOneGroupedStatement_OfTheTenantsOwnDatabase()
    {
        var late = new DateTime(2026, 12, 20, 20, 59, 0, DateTimeKind.Utc); // 23:59 in Türkiye
        await SeedAsync(O(accepted: null, ready: null, left: null, OrderStatus.ReadyForPickup, o =>
        {
            o.CreatedAtPlatform = late;
            (o.AcceptedAt, o.AcceptedAtSource) = (late.AddMinutes(2), Operator);
            (o.ReadyAt, o.ReadyAtSource) = (late.AddMinutes(20), Operator);
        }));
        await using var other = new SqlServerTenantDatabase();
        await other.InitializeAsync();
        var otherTenant = Guid.NewGuid();
        var statements = new List<string>();
        var service = new OrderDurationReportService(new Factory(
            new Dictionary<Guid, string> { [_tenantId] = database.ConnectionString("durations"), [otherTenant] = other.ConnectionString("durations-b") },
            new Recorder(statements)));

        Assert.Equal([1, 1, 0], (await service.GetDurationsAsync(_tenantId, Filter(), Ct)).Select(s => s.MeasuredCount));
        Assert.Equal(3, statements.Count);
        Assert.All(statements, sql => Assert.Contains("GROUP BY", sql, StringComparison.OrdinalIgnoreCase));
        foreach (var column in new[] { "CustomerName", "CustomerPhone", "CustomerAddress", "CustomerNote", "RawPayloadJson" })
            Assert.All(statements, sql => Assert.DoesNotContain(column, sql, StringComparison.Ordinal));
        Assert.All(await service.GetDurationsAsync(_tenantId, Filter("2026-12-21"), Ct), s => Assert.Equal(0, s.EligibleCount));
        Assert.All(await service.GetDurationsAsync(_tenantId, Filter(platform: "Yemeksepeti"), Ct), s => Assert.Equal(0, s.EligibleCount));
        Assert.All(await service.GetDurationsAsync(otherTenant, Filter(), Ct), s => Assert.Equal(0, s.EligibleCount));
    }

    private OrderDurationReportService Service() => new(database.Instance("durations"));

    private async Task SeedAsync(params Order[] orders)
    {
        await using var db = database.Open();
        await db.Orders.ExecuteDeleteAsync(Ct);
        db.Orders.AddRange(orders);
        await db.SaveChangesAsync(Ct);
    }

    /// <summary>An order placed at <see cref="Placed"/>, with its milestones in seconds after that.</summary>
    private static Order O(
        (int At, OrderMilestoneSource? Source)? accepted,
        (int At, OrderMilestoneSource? Source)? ready,
        (int At, OrderMilestoneSource? Source)? left,
        OrderStatus status = OrderStatus.Delivered,
        Action<Order>? edit = null)
    {
        var id = Guid.NewGuid();
        var order = new Order
        {
            Id = id,
            Platform = FoodPlatform.TrendyolYemek,
            ExternalOrderId = id.ToString("N"),
            ExternalOrderCode = id.ToString("N"),
            IdempotencyKey = id.ToString("N"),
            InternalStatus = status,
            PlatformStatus = "synthetic",
            CustomerName = "Süre Raporu",
            CustomerPhone = "",
            CustomerAddress = "",
            CreatedAtPlatform = Placed,
            ReceivedAt = Placed,
            RawPayloadJson = "{}",
            AcceptedAt = accepted is { } a ? Placed.AddSeconds(a.At) : null,
            AcceptedAtSource = accepted?.Source,
            ReadyAt = ready is { } r ? Placed.AddSeconds(r.At) : null,
            ReadyAtSource = ready?.Source,
            OnTheWayAt = left is { } l ? Placed.AddSeconds(l.At) : null,
            OnTheWayAtSource = left?.Source
        };
        edit?.Invoke(order);
        return order;
    }

    private sealed class Factory(IReadOnlyDictionary<Guid, string> connections, IInterceptor interceptor) : ITenantDbContextFactory
    {
        public Task<TenantDbContext> CreateAsync(Guid tenantId, CancellationToken ct) => Task.FromResult(new TenantDbContext(
            new DbContextOptionsBuilder<TenantDbContext>().UseSqlServer(connections[tenantId]).AddInterceptors(interceptor).Options));
    }

    private sealed class Recorder(List<string> statements) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            statements.Add(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
