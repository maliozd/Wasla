using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.Couriers;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Couriers;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.UnitTests.Auth;
using Wasla.UnitTests.Deliveries;

namespace Wasla.UnitTests.Couriers;

/// <summary>
/// The real courier services (WAS-381) over a CentralDb and the tenant of a <see cref="DeliveryTestKit"/>, with the real
/// package gate. Each distinct instance name has its own contexts, as separate processes would. Fictional data only.
/// </summary>
internal sealed class CourierTestKit(DeliveryTestKit restaurant, Func<string, CentralDbContext> openCentral)
{
    public const string Network = "203.0.113.5";

    private static readonly CourierCodes Codes = new(Enumerable.Range(101, 32).Select(i => (byte)i).ToArray());

    private readonly LoggerFactory _loggers = new();

    public DeliveryTestKit Restaurant { get; } = restaurant;
    public CapturingLoggerProvider Logs { get; } = new();
    public Guid TenantId => Restaurant.TenantId;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The key that Web derives from ENCRYPTION_MASTER_KEY, which CI does not have.</summary>
    public static void UseTestKey(IServiceCollection services) => services.Replace(ServiceDescriptor.Singleton(Codes));

    public CentralDbContext OpenCentral(string instance = "inspector") => openCentral(instance);

    public CourierManagementService Couriers(string instance = "panel") => Couriers(OpenCentral(instance), instance);

    private CourierManagementService Couriers(CentralDbContext central, string instance) =>
        new(central, new CourierModuleGate(central), Restaurant.Databases(instance), Codes, Restaurant.Notifier, Restaurant.Clock, Logger<CourierManagementService>());

    public CourierPhoneAccess Phones(string instance = "phone")
    {
        var central = OpenCentral(instance);
        return new(central, new CourierModuleGate(central), Restaurant.Databases(instance), Codes,
            new CourierCodeTryLimiter(central, Codes, Restaurant.Clock), Restaurant.Clock, Logger<CourierPhoneAccess>());
    }

    private Logger<T> Logger<T>()
    {
        _loggers.AddProvider(Logs);
        return new Logger<T>(_loggers);
    }

    /// <summary>Registers the restaurant in CentralDb, with a package.</summary>
    public async Task OpenPackageAsync(CourierPackage package = CourierPackage.Basic, Guid? tenantId = null)
    {
        await using var db = OpenCentral("setup");
        var id = tenantId ?? TenantId;
        db.Tenants.Add(new Tenant
        {
            Id = id,
            Name = "Kurgu Ocakbaşı",
            Slug = $"kurgu-{id:N}",
            PrimaryDomain = $"{id:N}.app.wasla.local",
            DatabaseName = $"Wasla_Tenant_{id:N}",
            EncryptedConnectionString = "fake",
            CourierPackage = package
        });
        await db.SaveChangesAsync(Ct);
    }

    public async Task ChangeTenantAsync(Action<Tenant> change)
    {
        await using var db = OpenCentral("admin");
        change(await db.Tenants.SingleAsync(t => t.Id == TenantId, Ct));
        await db.SaveChangesAsync(Ct);
    }

    public async Task<CourierConnectionCode> AddAsync(string name = "Okan Örnek", string? phoneNumber = null)
    {
        var result = await Couriers().AddAsync(TenantId, name, phoneNumber, Ct);
        Assert.Equal(CourierOutcome.Done, result.Outcome);
        return result.Code!;
    }

    public Task<CourierPhoneConnection> ConnectAsync(string code, string network = Network, string instance = "phone") =>
        Phones(instance).ConnectAsync(code, network, Ct);

    public Task<CourierCodeLook> LookAsync(string code, string network = Network, string instance = "phone") =>
        Phones(instance).LookAsync(code, network, Ct);

    /// <summary>Adds a courier and connects a phone. Returns the courier and the phone's token.</summary>
    public async Task<(Guid CourierId, string Token)> AddConnectedAsync(string name = "Okan Örnek", string? phoneNumber = null)
    {
        var code = await AddAsync(name, phoneNumber);
        var connection = await ConnectAsync(code.QrText);
        Assert.Equal(CourierConnectOutcome.Connected, connection.Outcome);
        return (code.CourierId, connection.Token!);
    }

    public async Task<bool> WorksAsync(string token) => await Phones().FindCourierAsync(token, Ct) is not null;

    public async Task<Courier> ReadCourierAsync(Guid courierId)
    {
        await using var db = await Restaurant.OpenAsync();
        return await db.Couriers.AsNoTracking().SingleAsync(c => c.Id == courierId, Ct);
    }

    public async Task<CourierPhone?> ReadPhoneAsync(Guid courierId)
    {
        await using var db = OpenCentral();
        return await db.CourierPhones.AsNoTracking().SingleOrDefaultAsync(p => p.CourierId == courierId, Ct);
    }

    /// <summary>Six digits that are not the given code.</summary>
    public static string WrongDigits(CourierConnectionCode code, int index = 0) =>
        ((int.Parse(code.Digits, System.Globalization.CultureInfo.InvariantCulture) + 1 + index) % 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
}
