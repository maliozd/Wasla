using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Services;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// WAS-322: while the receipt template hides the customer's name, the Orders list's search matches the order code only,
/// so neither the hidden name nor the phone can be found by searching. Otherwise the search is unchanged (code, external
/// id, name, phone). Uses the real tenant model on SQLite.
/// </summary>
public sealed class OrderListCustomerSearchTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTime Placed = new(2026, 12, 20, 9, 0, 0, DateTimeKind.Utc);

    private readonly RecordingTenantDbFactory _db = new();
    private readonly Guid _tenantId = Guid.NewGuid();

    public OrderListCustomerSearchTests()
    {
        _db.CreateTenantDatabase(_tenantId);
        using var db = _db.CreateAsync(_tenantId, CancellationToken.None).GetAwaiter().GetResult();
        db.Orders.Add(Order("TY-48213907", "ext-1", "Zeynep Kaya", "5551110001"));
        db.Orders.Add(Order("YS-7Q4K-2291", "ext-2", "Mert Demir", "5551110002"));
        db.SaveChanges();
    }

    public void Dispose() => _db.Dispose();

    private OrderReadService Reader() => new(_db, TimeProvider.System, NullLogger<OrderReadService>.Instance);

    private async Task<IReadOnlyList<string>> SearchAsync(string term, bool searchCustomerFields) =>
        (await Reader().GetListAsync(_tenantId, null, null, null, null, null, null, 1, 25, term, Ct,
            searchCustomerFields: searchCustomerFields)).Items.Select(i => i.ExternalOrderCode).ToList();

    [Theory]
    [InlineData("Zeynep")]
    [InlineData("kaya")]
    [InlineData("5551110001")]
    [InlineData("1110002")]
    [InlineData("ext-1")]
    public async Task WithCustomerFieldsHidden_TheNamePhoneAndExternalIdFindNothing(string term)
    {
        Assert.Empty(await SearchAsync(term, searchCustomerFields: false));
    }

    [Fact]
    public async Task WithCustomerFieldsHidden_TheOrderCodeIsStillFound()
    {
        Assert.Equal(["TY-48213907"], await SearchAsync("48213907", searchCustomerFields: false));
        Assert.Equal(["YS-7Q4K-2291"], await SearchAsync("7Q4K", searchCustomerFields: false));
    }

    [Theory]
    [InlineData("Zeynep", "TY-48213907")]
    [InlineData("5551110002", "YS-7Q4K-2291")]
    [InlineData("ext-1", "TY-48213907")]
    [InlineData("48213907", "TY-48213907")]
    public async Task ByDefault_TheSearchIsUnchanged(string term, string expected)
    {
        Assert.Equal([expected], await SearchAsync(term, searchCustomerFields: true));

        var byDefault = await Reader().GetListAsync(_tenantId, null, null, null, null, null, null, 1, 25, term, Ct);
        Assert.Equal([expected], byDefault.Items.Select(i => i.ExternalOrderCode));
    }

    private static Order Order(string code, string externalId, string customer, string phone) => new()
    {
        Id = Guid.NewGuid(),
        Platform = FoodPlatform.TrendyolYemek,
        ExternalOrderId = externalId,
        ExternalOrderCode = code,
        IdempotencyKey = $"TrendyolYemek:{externalId}",
        InternalStatus = OrderStatus.New,
        PlatformStatus = "New",
        CustomerName = customer,
        CustomerPhone = phone,
        CustomerAddress = "Moda Cd. 12",
        TotalAmount = 100m,
        CreatedAtPlatform = Placed,
        ReceivedAt = Placed,
        RawPayloadJson = "{}",
        CreatedAt = Placed,
        UpdatedAt = Placed
    };
}
