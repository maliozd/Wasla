using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Email;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.OwnChannel;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Email;
using Wasla.Infrastructure.Options;
using Wasla.Infrastructure.OwnChannel;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.UnitTests.Auth;

namespace Wasla.UnitTests.OwnChannel;

/// <summary>A published own channel (WAS-410) with a small fictitious menu, for <see cref="TenantSessionWebHost"/> and SQL Server tests.</summary>
internal static class OwnChannelTestKit
{
    public static readonly Guid Pizza = Guid.Parse("10000000-0000-0000-0000-000000000001");
    public static readonly Guid Ayran = Guid.Parse("10000000-0000-0000-0000-000000000002");
    public static readonly Guid Small = Guid.Parse("20000000-0000-0000-0000-000000000001");
    public static readonly Guid Large = Guid.Parse("20000000-0000-0000-0000-000000000002");
    public static readonly Guid Cheese = Guid.Parse("20000000-0000-0000-0000-000000000003");

    /// <summary>Open all day, every day.</summary>
    public const string Always = "0=00:00-00:00;1=00:00-00:00;2=00:00-00:00;3=00:00-00:00;4=00:00-00:00;5=00:00-00:00;6=00:00-00:00";
    public const string Area = "Kurgu Mahallesi";
    public const string NoticeUrl = "https://notice.wasla.test/customers";

    /// <summary>The monthly price as the English and Turkish pages write it.</summary>
    public static readonly string Price = $"{OwnChannelPrice.Monthly.Amount:0} TL";

    internal static OwnChannelOrderKeys Keys { get; } = new("own-channel-test-key-0123456789ab"u8.ToArray());

    /// <summary>The key that Web derives from ENCRYPTION_MASTER_KEY, which CI does not have.</summary>
    public static void UseTestKey(IServiceCollection services) => services.Replace(ServiceDescriptor.Singleton(Keys));

    /// <summary>The release settings of the channel, for a host's configuration.</summary>
    public static Dictionary<string, string?> Released => new()
    {
        ["Wasla:OwnChannel:Enabled"] = "true",
        ["Wasla:OwnChannel:CustomerPrivacyNoticeUrl"] = NoticeUrl
    };

    public static OwnChannelSettings Settings(bool published = true) => new()
    {
        Id = OwnChannelSettings.SingletonId,
        IsPublished = published,
        OffersPickup = true,
        OffersDelivery = true,
        AcceptsCash = true,
        AcceptsCard = true,
        ContactPhone = "0212 000 00 00",
        PickupAddress = "Kurgu Caddesi 1",
        DeliveryFee = 25m,
        MinimumDeliveryAmount = 150m,
        DeliveryAreas = Area + "\nDeneme Mahallesi",
        OpeningHours = Always
    };

    /// <summary>Pizza 200.00 (size: exactly one of Small 0 / Large +50; extras: up to one, Cheese +30) and Ayran 40.00.</summary>
    public static CatalogCategory Menu() => new()
    {
        Name = "Menü",
        Products =
        [
            new CatalogProduct
            {
                Id = Pizza, Name = "Karışık Pizza", Price = 200m, Sequence = 0,
                OptionGroups =
                [
                    new CatalogOptionGroup
                    {
                        Name = "Boy", MinChoices = 1, MaxChoices = 1, Sequence = 0,
                        Options = [new CatalogOption { Id = Small, Name = "Küçük", Sequence = 0 }, new CatalogOption { Id = Large, Name = "Büyük", ExtraPrice = 50m, Sequence = 1 }]
                    },
                    new CatalogOptionGroup
                    {
                        Name = "Ek", MinChoices = 0, MaxChoices = 1, Sequence = 1,
                        Options = [new CatalogOption { Id = Cheese, Name = "Ek peynir", ExtraPrice = 30m, Sequence = 0 }]
                    }
                ]
            },
            new CatalogProduct { Id = Ayran, Name = "Ayran", Price = 40m, Sequence = 1 }
        ]
    };

    /// <summary>Gives the restaurant the right and publishes its page, which the Wasla team approved.</summary>
    public static async Task OpenAsync(TenantSessionWebHost host, Guid tenantId, bool published = true)
    {
        await SetRightAsync(host, tenantId, true);
        if (published)
        {
            await using var central = host.Central.CreateContext();
            central.OwnChannelRequests.Add(Request(tenantId, OwnChannelRequestStatus.Approved));
            await central.SaveChangesAsync();
        }

        host.Tenants.Seed(tenantId, db =>
        {
            db.OwnChannelSettings.Add(Settings(published));
            db.CatalogCategories.Add(Menu());
        });
    }

    /// <summary>A stored request to publish, as <see cref="IOwnChannelPublishingService.RequestAsync"/> and the team's answer leave it.</summary>
    public static OwnChannelRequest Request(Guid tenantId, OwnChannelRequestStatus status = OwnChannelRequestStatus.Open, DateTime? atUtc = null, Guid? userId = null)
    {
        var at = atUtc ?? DateTime.UtcNow.AddHours(-1);
        return new OwnChannelRequest
        {
            Id = Guid.NewGuid(), TenantId = tenantId, Kind = OwnChannelRequestKind.Publish, Status = status, Payment = OwnChannelPaymentState.NotCollected,
            RequestedByUserId = userId ?? Guid.NewGuid(), RequestedAtUtc = at, DecidedAtUtc = status == OwnChannelRequestStatus.Open ? null : at
        };
    }

    public static OwnChannelRequest DomainRequest(Guid tenantId, string name, bool owns = false)
    {
        var request = Request(tenantId);
        (request.Kind, request.DomainName, request.OwnsDomain) = (OwnChannelRequestKind.Domain, name, owns);
        return request;
    }

    public static async Task PayYearlyAsync(TenantSessionWebHost host, Guid tenantId)
    {
        await using var central = host.Central.CreateContext();
        if (await central.TenantMemberships.FirstOrDefaultAsync(m => m.TenantId == tenantId) is { } membership)
            membership.BillingPeriod = BillingSubscription.YearlyPeriod;
        else
            central.TenantMemberships.Add(new TenantMembership { TenantId = tenantId, BillingPeriod = BillingSubscription.YearlyPeriod });
        await central.SaveChangesAsync();
    }

    public static async Task SetRightAsync(TenantSessionWebHost host, Guid tenantId, bool granted)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<IOwnChannelRightService>().SetAsync(tenantId, granted, Guid.NewGuid(), CancellationToken.None);
        Assert.Equal(OwnChannelRightOutcome.Changed, result.Outcome);
    }

    /// <summary>A large pizza with cheese and two ayrans, collected at the restaurant: 280 + 80 = 360.</summary>
    public static StorefrontOrderRequest Pickup(string? key = null) => new(
        key ?? Guid.NewGuid().ToString("N"),
        OrderFulfillmentMode.CustomerPickup,
        PaymentMethod.Cash,
        MealCard: null,
        CashGiven: null,
        "Deneme Müşteri",
        "0532 000 00 01",
        Area: null,
        Address: null,
        Directions: null,
        Note: "Peçete lütfen",
        ShownTotal: 360m,
        [new OwnChannelCartLine(Pizza, 1, [Large, Cheese], "Az pişmiş"), new OwnChannelCartLine(Ayran, 2, null, null)]);
}

/// <summary>The channel's emails as they would be sent: kept here, or refused while <see cref="Fail"/> is set.</summary>
internal sealed class RecordedMail : IEmailSender
{
    private readonly System.Collections.Concurrent.ConcurrentQueue<EmailMessage> _sent = new();

    public IReadOnlyList<EmailMessage> Sent => _sent.ToList();
    public bool Fail { get; set; }

    public Task SendAsync(EmailMessage message, CancellationToken ct)
    {
        if (Fail)
            throw new InvalidOperationException("Synthetic SMTP failure.");
        _sent.Enqueue(message);
        return Task.CompletedTask;
    }

    public OwnChannelMail Channel()
    {
        var onboarding = Options.Create(new TenantOnboardingOptions { ApplicationBaseDomain = "app.wasla.test" });
        var renderer = new EmailTemplateRenderer(onboarding);
        var options = Options.Create(new EmailOptions
        {
            Senders = new EmailSendersOptions
            {
                Support = new EmailSenderOptions { FromEmail = "destek@wasla.test", FromName = "Wasla Destek" },
                Info = new EmailSenderOptions { FromEmail = "info@wasla.test", FromName = "Wasla" }
            }
        });
        return new OwnChannelMail(
            new OwnChannelEmailFactory(renderer, new StoreChangeRequestEmailFactory(renderer, options), options, onboarding), this, NullLogger<OwnChannelMail>.Instance);
    }
}

/// <summary>The registries of domain names, without a network (WAS-424). A name without an answer could not be looked up.</summary>
internal sealed class FakeDomainNameLookup : IDomainNameLookup
{
    public Dictionary<string, DomainNameAvailability> Answers { get; } = [];
    public System.Collections.Concurrent.ConcurrentQueue<(Guid TenantId, string Name)> Asked { get; } = new();

    public Task<DomainNameAvailability> LookUpAsync(Guid tenantId, OwnDomainName name, CancellationToken ct)
    {
        Asked.Enqueue((tenantId, name.Ascii));
        return Task.FromResult(Answers.GetValueOrDefault(name.Ascii));
    }
}

/// <summary>The channel's release settings as the running app has them.</summary>
internal sealed class OwnChannelRelease(bool released = true) : IOptionsMonitor<OwnChannelOptions>
{
    public OwnChannelOptions CurrentValue { get; } = new() { Enabled = released, CustomerPrivacyNoticeUrl = OwnChannelTestKit.NoticeUrl };
    public OwnChannelOptions Get(string? name) => CurrentValue;
    public IDisposable? OnChange(Action<OwnChannelOptions, string?> listener) => null;
}

/// <summary>A restaurant that never published a page of its own, for tests that call a screen's action directly.</summary>
internal sealed class NoOwnChannelPublishing : IOwnChannelPublishingService
{
    public Task<OwnChannelStoppedPage?> GetStoppedAsync(Guid tenantId, CancellationToken ct) => Task.FromResult<OwnChannelStoppedPage?>(null);
    public Task<OwnChannelPublishing> GetAsync(Guid tenantId, CancellationToken ct) => throw new NotSupportedException();
    public Task<OwnChannelPublishResult> RequestAsync(Guid tenantId, Guid userId, CancellationToken ct) => throw new NotSupportedException();
    public Task<OwnChannelPublishResult> PublishAsync(Guid tenantId, CancellationToken ct) => throw new NotSupportedException();
    public Task StopAsync(Guid tenantId, CancellationToken ct) => throw new NotSupportedException();
}

/// <summary>A restaurant without the own channel, for tests that call a screen's action directly.</summary>
internal sealed class NoOwnChannel : IOwnChannelStorefront
{
    public Task<bool> TakesOrdersAsync(Guid tenantId, CancellationToken ct) => Task.FromResult(false);
    public Task<StorefrontView?> ReadAsync(Guid tenantId, CancellationToken ct) => Task.FromResult<StorefrontView?>(null);
    public Task<StorefrontView> PreviewAsync(Guid tenantId, CancellationToken ct) => throw new NotSupportedException();
    public Task<StorefrontOrderResult> PlaceOrderAsync(Guid tenantId, StorefrontOrderRequest request, CancellationToken ct) =>
        Task.FromResult(new StorefrontOrderResult(StorefrontOrderOutcome.Closed));
    public Task<StorefrontOrderStatus?> ReadOrderAsync(Guid tenantId, string? statusKey, CancellationToken ct) => Task.FromResult<StorefrontOrderStatus?>(null);
    public Task<ProductPhotoContent?> ReadPhotoAsync(Guid tenantId, Guid productId, bool large, CancellationToken ct) => Task.FromResult<ProductPhotoContent?>(null);
}
