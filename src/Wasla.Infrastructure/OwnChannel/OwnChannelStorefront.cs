using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.Abstractions.Realtime;
using Wasla.Application.Onboarding;
using Wasla.Application.Orders;
using Wasla.Application.OwnChannel;
using Wasla.Application.Time;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Options;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Realtime;
using Wasla.Infrastructure.Sync;

namespace Wasla.Infrastructure.OwnChannel;

/// <summary><see cref="IOwnChannelStorefront"/> (WAS-413, WAS-418, WAS-419).</summary>
internal sealed class OwnChannelStorefront(
    ITenantDbContextFactory tenants,
    IOwnChannelGate gate,
    IOptionsMonitor<OwnChannelOptions> options,
    OwnChannelOrderKeys keys,
    ITenantChangeNotifier notifier,
    TimeProvider time,
    ILogger<OwnChannelStorefront> logger) : IOwnChannelStorefront
{
    /// <summary>No 0/O, 1/I or similar: the customer reads the code out at the counter.</summary>
    private const string CodeAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    private const int CodeLength = 5;
    private const string PlacedStatus = "Placed";

    public async Task<bool> TakesOrdersAsync(Guid tenantId, CancellationToken ct)
    {
        await using var db = await tenants.CreateAsync(tenantId, ct).ConfigureAwait(false);
        return await PublishedSettingsAsync(tenantId, db, ct).ConfigureAwait(false) is not null;
    }

    public async Task<StorefrontView?> ReadAsync(Guid tenantId, CancellationToken ct)
    {
        await using var db = await tenants.CreateAsync(tenantId, ct).ConfigureAwait(false);
        return await PublishedSettingsAsync(tenantId, db, ct).ConfigureAwait(false) is { } settings
            ? await ViewAsync(db, settings, settings.OpeningHours.IsOpenAt(LocalNow()), ct).ConfigureAwait(false)
            : null;
    }

    public async Task<StorefrontView> PreviewAsync(Guid tenantId, CancellationToken ct)
    {
        await using var db = await tenants.CreateAsync(tenantId, ct).ConfigureAwait(false);
        var settings = await OwnChannelSettingsService.ReadAsync(db, ct).ConfigureAwait(false) ?? new OwnChannelSettings();
        return await ViewAsync(db, OwnChannelSettingsService.ToInput(settings), isOpen: true, ct).ConfigureAwait(false);
    }

    private async Task<StorefrontView> ViewAsync(TenantDbContext db, OwnChannelSettingsInput settings, bool isOpen, CancellationToken ct)
    {
        var menu = (await CatalogService.ReadMenuAsync(db, ct).ConfigureAwait(false))
            .Select(c => c with { Products = c.Products.Where(p => !p.IsHidden).ToList() })
            .Where(c => c.Products.Count > 0)
            .ToList();
        var photos = await ShownPhotos(db).Select(p => new StorefrontPhoto(p.Id, p.Version)).ToListAsync(ct).ConfigureAwait(false);
        return new StorefrontView(
            isOpen, settings.OpeningHours.On(LocalNow().DayOfWeek), settings, menu, options.CurrentValue.CustomerPrivacyNoticeUrl, photos);
    }

    public async Task<StorefrontOrderResult> PlaceOrderAsync(Guid tenantId, StorefrontOrderRequest request, CancellationToken ct)
    {
        if (!Guid.TryParse(request.SubmissionKey, out var submission) || submission == Guid.Empty)
            return new StorefrontOrderResult(StorefrontOrderOutcome.Invalid, InvalidFields: []);

        await using var db = await tenants.CreateAsync(tenantId, ct).ConfigureAwait(false);
        var externalId = submission.ToString("N");
        var key = OrderIngestion.IdempotencyKey(FoodPlatform.OwnChannel, externalId);

        // First of all: an order that is stored stays the answer, whatever changed since.
        if (await StoredAsync(tenantId, db, key, ct).ConfigureAwait(false) is { } stored)
            return stored;

        if (await PublishedSettingsAsync(tenantId, db, ct).ConfigureAwait(false) is not { } settings)
            return new StorefrontOrderResult(StorefrontOrderOutcome.Closed);
        if (!settings.OpeningHours.IsOpenAt(LocalNow()))
            return new StorefrontOrderResult(StorefrontOrderOutcome.OutsideHours);

        var customer = Customer.Read(request, settings, out var invalid);
        if (customer is null)
            return new StorefrontOrderResult(StorefrontOrderOutcome.Invalid, InvalidFields: invalid);

        var productIds = (request.Lines ?? []).Where(l => l is not null).Select(l => l.ProductId).Distinct().Take(OwnChannelLimits.OrderLines).ToList();
        var products = await CatalogService.WithOptions(db.CatalogProducts.AsNoTracking())
            .Where(p => productIds.Contains(p.Id))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (OwnChannelCart.Price(products, request.Lines) is not { } lines)
            return new StorefrontOrderResult(StorefrontOrderOutcome.MenuChanged);

        var goods = lines.Sum(l => l.Total);
        var fee = customer.Mode == OrderFulfillmentMode.RestaurantCourier ? settings.DeliveryFee : 0m;
        if (request.ShownTotal != goods + fee)
            return new StorefrontOrderResult(StorefrontOrderOutcome.MenuChanged);
        if (customer.Mode == OrderFulfillmentMode.RestaurantCourier && goods < settings.MinimumDeliveryAmount)
            return new StorefrontOrderResult(StorefrontOrderOutcome.BelowMinimum);
        if (customer.CashGiven < goods + fee || customer.CashGiven > OwnChannelLimits.CashGiven)
            return new StorefrontOrderResult(StorefrontOrderOutcome.Invalid, InvalidFields: [StorefrontField.CashGiven]);

        var waiting = db.Orders.Where(o => o.Platform == FoodPlatform.OwnChannel && o.InternalStatus == OrderStatus.New);
        if (await waiting.CountAsync(o => o.CustomerPhone == customer.Phone, ct).ConfigureAwait(false) >= OwnChannelLimits.WaitingOrdersPerPhone
            || await waiting.CountAsync(ct).ConfigureAwait(false) >= OwnChannelLimits.WaitingOrders)
        {
            logger.LogWarning("Own-channel order refused: too many orders wait for an answer. TenantId={TenantId}", tenantId);
            return new StorefrontOrderResult(StorefrontOrderOutcome.TooManyWaiting);
        }

        var order = ToOrder(externalId, key, customer, lines, fee, goods + fee);
        if (!await OrderIngestion.TryInsertNewOrderAsync(db, order, time, ct).ConfigureAwait(false))
        {
            // The same submission was stored by a request that ran beside this one.
            return await StoredAsync(tenantId, db, key, ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The order's identity was taken by a concurrent insert, but the order cannot be read.");
        }

        await TenantChangePublisher.PublishAsync(notifier, tenantId, new OrderChanged(order.Id, order.ChangeVersion), logger).ConfigureAwait(false);
        logger.LogInformation("Own-channel order stored. TenantId={TenantId}, OrderId={OrderId}", tenantId, order.Id);
        return new StorefrontOrderResult(StorefrontOrderOutcome.Placed, keys.Create(tenantId, order.Id));
    }

    public async Task<StorefrontOrderStatus?> ReadOrderAsync(Guid tenantId, string? statusKey, CancellationToken ct)
    {
        if (keys.Read(tenantId, statusKey) is not { } orderId)
            return null;

        await using var db = await tenants.CreateAsync(tenantId, ct).ConfigureAwait(false);
        var oldest = time.GetUtcNow().UtcDateTime - OwnChannelLimits.StatusPageLifetime;
        var order = await db.Orders.AsNoTracking()
            .Include(o => o.Items).ThenInclude(i => i.Options)
            .AsSplitQuery()
            .FirstOrDefaultAsync(o => o.Id == orderId && o.Platform == FoodPlatform.OwnChannel && o.ReceivedAt >= oldest, ct)
            .ConfigureAwait(false);
        if (order is null)
            return null;

        var settings = await OwnChannelSettingsService.ReadAsync(db, ct).ConfigureAwait(false);
        var lines = order.Items.OrderBy(i => i.Sequence).ToList();
        return new StorefrontOrderStatus(
            order.WaslaOrderNumber,
            DateTime.SpecifyKind(order.ReceivedAt, DateTimeKind.Utc),
            order.InternalStatus,
            order.FulfillmentMode,
            order.PaymentMethod,
            order.MealCardBrand,
            CashHandover.For(order.PaymentMethod, order.PaymentStatus, order.CashGiven, order.TotalAmount),
            OrderAcceptDeadline.For(order.Platform, order.InternalStatus, autoApproveUnconfirmed: false, isPreOrder: false, order.CreatedAtPlatform, order.ReceivedAt)?.DueAtUtc,
            order.CancellationOrigin,
            order.CancellationReasonPlatform == FoodPlatform.OwnChannel ? order.CancellationReasonCode : null,
            order.DeliveryFee,
            order.TotalAmount,
            settings?.ContactPhone,
            order.FulfillmentMode == OrderFulfillmentMode.CustomerPickup ? settings?.PickupAddress : null,
            lines
                .Select(i => new StorefrontOrderStatusLine(i.ProductName, i.Quantity, i.TotalPrice, i.Options.OrderBy(o => o.Sequence).Select(o => o.Name).ToList()))
                .ToList(),
            await OrderedPhotosAsync(tenantId, db, lines, ct).ConfigureAwait(false));
    }

    public async Task<ProductPhotoContent?> ReadPhotoAsync(Guid tenantId, Guid productId, bool large, CancellationToken ct)
    {
        await using var db = await tenants.CreateAsync(tenantId, ct).ConfigureAwait(false);
        return await PublishedSettingsAsync(tenantId, db, ct).ConfigureAwait(false) is null
            ? null
            : await ProductPhotoService.ReadAsync(
                ShownPhotos(db).Where(p => p.Id == productId), large ? ProductPhotoPicture.Large : ProductPhotoPicture.Small, ct).ConfigureAwait(false);
    }

    /// <summary>A photo is shown where its product is: not for one the restaurant hides.</summary>
    private static IQueryable<CatalogProductPhoto> ShownPhotos(TenantDbContext db) =>
        db.CatalogProductPhotos.AsNoTracking().Where(photo => db.CatalogProducts.Any(p => p.Id == photo.Id && !p.IsHidden));

    private async Task<IReadOnlyList<StorefrontPhoto>> OrderedPhotosAsync(Guid tenantId, TenantDbContext db, List<OrderItem> lines, CancellationToken ct)
    {
        var ordered = lines.Select(i => i.CatalogProductId).OfType<Guid>().Distinct().ToList();
        if (ordered.Count == 0 || await PublishedSettingsAsync(tenantId, db, ct).ConfigureAwait(false) is null)
            return [];

        var photos = await ShownPhotos(db).Where(p => ordered.Contains(p.Id))
            .Select(p => new StorefrontPhoto(p.Id, p.Version))
            .ToListAsync(ct).ConfigureAwait(false);
        return photos.OrderBy(p => ordered.IndexOf(p.ProductId)).ToList();
    }

    /// <summary>The settings while the page takes part at all: released, with the right, and published.</summary>
    private async Task<OwnChannelSettingsInput?> PublishedSettingsAsync(Guid tenantId, TenantDbContext db, CancellationToken ct)
    {
        if (!options.CurrentValue.IsReleased || !await gate.IsOpenAsync(tenantId, ct).ConfigureAwait(false))
            return null;

        return await OwnChannelSettingsService.ReadAsync(db, ct).ConfigureAwait(false) is { IsPublished: true } settings
            ? OwnChannelSettingsService.ToInput(settings)
            : null;
    }

    private async Task<StorefrontOrderResult?> StoredAsync(Guid tenantId, TenantDbContext db, string key, CancellationToken ct) =>
        await db.Orders.Where(o => o.IdempotencyKey == key).Select(o => (Guid?)o.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false) is { } orderId
            ? new StorefrontOrderResult(StorefrontOrderOutcome.Placed, keys.Create(tenantId, orderId))
            : null;

    private DateTime LocalNow() => TimeZoneInfo.ConvertTimeFromUtc(time.GetUtcNow().UtcDateTime, TimeZoneHelper.ResolveTurkeyTimeZone());

    private Order ToOrder(string externalId, string key, Customer customer, IReadOnlyList<OwnChannelPricedLine> lines, decimal fee, decimal total)
    {
        var nowUtc = time.GetUtcNow().UtcDateTime;
        return new Order
        {
            Platform = FoodPlatform.OwnChannel,
            ExternalOrderId = externalId,
            ExternalOrderCode = RandomNumberGenerator.GetString(CodeAlphabet, CodeLength),
            IdempotencyKey = key,
            // It waits for the restaurant: automatic approval does not apply to this channel, and a stored order owes none.
            InternalStatus = OrderStatus.New,
            PlatformStatus = PlacedStatus,
            FulfillmentMode = customer.Mode,
            CustomerName = customer.Name,
            CustomerPhone = customer.Phone,
            CustomerAddress = customer.Address is null ? string.Empty : $"{customer.Address}, {customer.Area}",
            CustomerAddressArea = customer.Area,
            CustomerAddressDirections = customer.Directions,
            CustomerNote = customer.Note,
            TotalAmount = total,
            DeliveryFee = fee,
            PaymentMethod = customer.Payment,
            MealCardBrand = customer.MealCard,
            CashGiven = customer.CashGiven,
            PaymentStatus = PaymentStatus.Pending,
            CreatedAtPlatform = nowUtc,
            ReceivedAt = nowUtc,
            CreatedAt = nowUtc,
            UpdatedAt = nowUtc,
            RawPayloadJson = "{}",
            ChangeVersion = OrderChangeVersions.Initial,
            Items = lines.Select((line, place) => new OrderItem
            {
                ProductName = line.Product.Name,
                Quantity = line.Quantity,
                UnitPrice = line.UnitPrice,
                // The options' prices are in the line, as on a Trendyol GO order (OrderTotalRows).
                TotalPrice = line.Total,
                Notes = line.Note,
                Sequence = place,
                CatalogProductId = line.Product.Id,
                Options = line.Options.Select((option, i) => new OrderItemOption { Name = option.Name, Price = option.ExtraPrice, Sequence = i }).ToList()
            }).ToList()
        };
    }

    /// <summary>What the customer typed, checked and as it is stored.</summary>
    private sealed record Customer(
        OrderFulfillmentMode Mode, PaymentMethod Payment, MealCardBrand? MealCard, decimal? CashGiven,
        string Name, string Phone, string? Area, string? Address, string? Directions, string? Note)
    {
        public static Customer? Read(StorefrontOrderRequest request, OwnChannelSettingsInput settings, out List<StorefrontField> invalid)
        {
            invalid = [];
            var delivery = request.Mode == OrderFulfillmentMode.RestaurantCourier;
            if (!(delivery && settings.OffersDelivery) && !(request.Mode == OrderFulfillmentMode.CustomerPickup && settings.OffersPickup))
                invalid.Add(StorefrontField.Mode);
            MealCardBrand? mealCard = null;
            if (request.Payment == PaymentMethod.MealCard && settings.MealCards.Count > 0)
            {
                mealCard = request.MealCard;
                if (mealCard is not { } brand || !settings.MealCards.Contains(brand))
                    invalid.Add(StorefrontField.MealCard);
            }
            else if (!(request.Payment == PaymentMethod.Cash && settings.AcceptsCash) && !(request.Payment == PaymentMethod.CreditCard && settings.AcceptsCard))
                invalid.Add(StorefrontField.Payment);

            var name = Text(request.CustomerName);
            if (name is null || name.Length > OwnChannelLimits.CustomerName)
                invalid.Add(StorefrontField.CustomerName);
            if (!TurkishMobilePhone.TryNormalize(request.CustomerPhone, out var phone))
                invalid.Add(StorefrontField.CustomerPhone);

            string? area = null, address = null, directions = null;
            if (delivery)
            {
                var wanted = Text(request.Area);
                area = settings.DeliveryAreas.FirstOrDefault(a => string.Equals(a, wanted, StringComparison.Ordinal));
                if (area is null)
                    invalid.Add(StorefrontField.Area);
                address = Text(request.Address);
                if (address is null || address.Length > OwnChannelLimits.Address)
                    invalid.Add(StorefrontField.Address);
                directions = Text(request.Directions);
                if (directions?.Length > OwnChannelLimits.AddressDirections)
                    invalid.Add(StorefrontField.Directions);
            }

            var note = Text(request.Note);
            if (note?.Length > OwnChannelLimits.OrderNote)
                invalid.Add(StorefrontField.Note);

            return invalid.Count > 0
                ? null
                : new Customer(
                    request.Mode!.Value, request.Payment!.Value, mealCard, request.Payment == PaymentMethod.Cash ? request.CashGiven : null,
                    name!, phone, area, address, directions, note);
        }

        private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}
