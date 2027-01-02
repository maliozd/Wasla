using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.OwnChannel;
using Wasla.UnitTests.Admin;
using Wasla.UnitTests.PlatformManagement;
using Source = Wasla.Application.Abstractions.OwnChannel.OwnChannelPreviewSource;

namespace Wasla.UnitTests.OwnChannel;

/// <summary>Which products the preview of the order page shows (WAS-410), over a SQLite tenant and a scripted menu read.</summary>
public sealed class OwnChannelPreviewReaderTests : IDisposable
{
    private readonly RecordingTenantDbFactory _tenants = new();
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly Menu _menu = new();
    private readonly PlatformConnection _connection = PlatformCommandTestKit.Connection();

    public OwnChannelPreviewReaderTests() => _tenants.CreateTenantDatabase(_tenant);

    public void Dispose() => _tenants.Dispose();

    [Fact]
    public async Task TheMenu_GivesWhatIsOnSale_InItsOrder_AndNoMoreThanIsShown()
    {
        Seed(db => db.PlatformConnections.Add(_connection));
        _menu.Answer = new PlatformMenuOverview(DateTime.UtcNow, false,
        [
            new("s0", "Kapalı bölüm", [Product("Gizli", 10m)]) { IsOffSale = true },
            new("s1", " Dürümler ",
            [
                Product(" Adana Dürüm ", 290m, " Zırh kıyması "), Product("Satışta değil", 1m, status: PlatformTargetStatus.Passive),
                Product("Fiyatsız", null), Product("Sıfır", 0m), Product(" ", 5m), .. Enumerable.Range(1, 9).Select(i => Product($"Dürüm {i}", i))
            ]),
            new("s2", "Boş", []),
            .. Enumerable.Range(3, 6).Select(i => new PlatformMenuSectionOverview($"s{i}", $"Bölüm {i}", [Product("Ürün", 5m)]))
        ], []);

        var preview = await ReadAsync();

        Assert.Equal(Source.Menu, preview.Source);
        Assert.Equal(["Dürümler", "Bölüm 3", "Bölüm 4", "Bölüm 5"], preview.Sections.Select(s => s.Name));
        Assert.Equal(new OwnChannelPreviewProduct("Adana Dürüm", "Zırh kıyması", 290m), preview.Sections[0].Products[0]);
        Assert.Equal(["Adana Dürüm", "Dürüm 1", "Dürüm 2", "Dürüm 3", "Dürüm 4", "Dürüm 5"], preview.Sections[0].Products.Select(p => p.Name));
        // The stored read is used when there is one; the preview never asks the platform to read again.
        Assert.Equal(new PlatformMenuReadRequest(_tenant, _connection.Id), _menu.Asked);
    }

    [Fact]
    public async Task WithoutAMenu_ThePastOrders_GiveTheBestSellers_WithTheLastPrice()
    {
        Seed(db => db.Orders.AddRange(
            Order(daysAgo: 20, OrderStatus.Delivered, ("Lahmacun", 5, 100m), ("Ayran", 1, 40m)),
            Order(daysAgo: 1, OrderStatus.New, ("Lahmacun", 1, 110m), ("Hediye", 9, 0m)),
            Order(daysAgo: 2, OrderStatus.Cancelled, ("İptal", 50, 10m)),
            Order(daysAgo: 200, OrderStatus.Delivered, ("Eski", 50, 10m))));

        var preview = await ReadAsync();

        Assert.Equal(Source.Orders, preview.Source);
        var section = Assert.Single(preview.Sections);
        Assert.Null(section.Name);
        Assert.Equal([new("Lahmacun", null, 110m), new("Ayran", null, 40m)], section.Products);
        // No Trendyol Go connection: the platform is not asked.
        Assert.Null(_menu.Asked);
    }

    /// <summary>A platform that fails, answers nothing or is slow changes the source and throws nothing.</summary>
    [Theory]
    [InlineData("fails")]
    [InlineData("empty")]
    [InlineData("slow")]
    public async Task AMenuThatCannotBeRead_IsPassedOver(string how)
    {
        Seed(db => db.PlatformConnections.Add(_connection));
        _menu.Read = how switch
        {
            "fails" => _ => throw new HttpRequestException("The platform does not answer."),
            "slow" => async ct => { await Task.Delay(Timeout.Infinite, ct); return null; },
            _ => _ => Task.FromResult<PlatformMenuOverview?>(null)
        };
        Assert.Equal((Source.Example, 0), Result(await ReadAsync()));

        Seed(db => db.Orders.Add(Order(1, OrderStatus.Delivered, ("Lahmacun", 1, 110m))));
        Assert.Equal((Source.Orders, 1), Result(await ReadAsync()));
    }

    /// <summary>An inactive connection is not read, and a tenant database that does not open still gives the example.</summary>
    [Fact]
    public async Task WithoutAnActiveConnection_OrWithoutADatabase_TheExampleIsShown()
    {
        _connection.IsActive = false;
        Seed(db => db.PlatformConnections.Add(_connection));
        Assert.Equal((Source.Example, 0), Result(await ReadAsync()));
        Assert.Null(_menu.Asked);

        _tenants.Override(_tenant, _ => throw new TimeoutException("The database does not answer."));
        Assert.Equal((Source.Example, 0), Result(await ReadAsync()));
    }

    /// <summary>A visitor who leaves ends the read; that is no reason to read the next source.</summary>
    [Fact]
    public async Task WhenThePageIsLeft_TheReadEnds()
    {
        Seed(db => db.PlatformConnections.Add(_connection));
        using var left = new CancellationTokenSource();
        _menu.Read = async ct => { await left.CancelAsync(); ct.ThrowIfCancellationRequested(); return null; };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Reader(TimeProvider.System).ReadAsync(_tenant, left.Token));
    }

    private Task<OwnChannelPreview> ReadAsync() => Reader(new ImpatientTime()).ReadAsync(_tenant, TestContext.Current.CancellationToken);

    private OwnChannelPreviewReader Reader(TimeProvider time) => new(_tenants, _menu, time, NullLogger<OwnChannelPreviewReader>.Instance);

    private void Seed(Action<Wasla.Infrastructure.Persistence.Tenant.TenantDbContext> seed) => _tenants.Seed(_tenant, seed);

    private static (Source, int) Result(OwnChannelPreview preview) => (preview.Source, preview.Sections.Sum(s => s.Products.Count));

    private static PlatformMenuProductOverview Product(string name, decimal? price, string? description = null, PlatformTargetStatus status = PlatformTargetStatus.Active) =>
        new(Guid.NewGuid().ToString("N"), name, description, price, status, [], null);

    private static Order Order(int daysAgo, OrderStatus status, params (string Name, int Quantity, decimal Price)[] items)
    {
        var order = Wasla.UnitTests.Realtime.PrintServices.Order(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid().ToString("N"));
        order.ReceivedAt = DateTime.UtcNow.AddDays(-daysAgo);
        order.InternalStatus = status;
        order.Items = items.Select(i => new OrderItem { ProductName = i.Name, Quantity = i.Quantity, UnitPrice = i.Price, TotalPrice = i.Quantity * i.Price }).ToList();
        return order;
    }

    private sealed class Menu : IPlatformMenuQuery
    {
        public PlatformMenuOverview? Answer { get; set; }
        public Func<CancellationToken, Task<PlatformMenuOverview?>>? Read { get; set; }
        public PlatformMenuReadRequest? Asked { get; private set; }

        public async Task<PlatformMenuReadResult> ReadMenuAsync(PlatformMenuReadRequest request, CancellationToken ct)
        {
            Asked = request;
            var menu = Read is null ? Answer : await Read(ct);
            return new PlatformMenuReadResult(menu is null ? PlatformMenuReadAnswer.ReadFailed : PlatformMenuReadAnswer.Read, FoodPlatform.TrendyolYemek, menu);
        }

        public Task<PlatformStoredProductResult> ReadStoredProductAsync(PlatformStoredProductRequest request, CancellationToken ct) => throw new NotSupportedException();
        public Task<PlatformStoredPriceResult> ReadStoredPriceAsync(PlatformStoredProductRequest request, CancellationToken ct) => throw new NotSupportedException();
    }

    /// <summary>The system's clock, whose timers run out after a moment.</summary>
    private sealed class ImpatientTime : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            base.CreateTimer(callback, state, TimeSpan.FromMilliseconds(200), period);
    }
}
