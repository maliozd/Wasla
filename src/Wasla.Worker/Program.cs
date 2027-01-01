using Microsoft.Extensions.Hosting;
using Wasla.Infrastructure.Security;
using Wasla.Application.Abstractions.Orders.Services;
using Wasla.Infrastructure.Deliveries;
using Wasla.Infrastructure.DependencyInjection;
using Wasla.Infrastructure.Diagnostics;
using Wasla.Infrastructure.Platform.TrendyolGo.Webhooks;
using Wasla.Infrastructure.Realtime;
using Wasla.Infrastructure.Services;
using Wasla.Infrastructure.Sync;
using Wasla.Worker.Jobs;
using Serilog;

System.Console.OutputEncoding = System.Text.Encoding.UTF8;

AesSecretManager.ValidateMasterKeyOrThrow();

var builder = Host.CreateApplicationBuilder(args);

Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .Enrich.FromLogContext()
    .WriteTo.Console(outputTemplate: WaslaLogOutput.Template)
    .WriteTo.File("logs/wasla-worker-.log", rollingInterval: RollingInterval.Day, outputTemplate: WaslaLogOutput.Template)
    .CreateBootstrapLogger();

builder.Services.AddSerilog((services, cfg) =>
{
    cfg.ReadFrom.Services(services)
        .ReadFrom.Configuration(builder.Configuration)
        .Enrich.FromLogContext()
        .WriteTo.Console(outputTemplate: WaslaLogOutput.Template)
        .WriteTo.File("logs/wasla-worker-.log", rollingInterval: RollingInterval.Day, outputTemplate: WaslaLogOutput.Template);
});

builder.Services.AddMemoryCache();

builder.Services.AddWaslaInfrastructure(builder.Configuration);

// Orders, automatic approvals and receipt jobs this process stores are announced to Wasla.Web's open screens
// (Realtime:Internal). Outside Development it must be configured or explicitly disabled, or startup stops (WAS-103).
builder.Services.AddWaslaWebTenantChangeNotifier(builder.Configuration, builder.Environment);

builder.Services.AddScoped<OrderSyncService>();
builder.Services.AddScoped<IOrderSyncService>(sp => sp.GetRequiredService<OrderSyncService>());

// Trendyol GO Meal webhook of every restaurant (WAS-175): processes the events Wasla.Api stored, keeps the seller and store
// of each connection in CentralDb, where Wasla.Api looks an event's restaurant up, and deletes old events. Off unless
// TrendyolGoMealWebhook:Enabled is true.
builder.Services.AddTrendyolGoMealWebhookWorker(builder.Configuration);

builder.Services.AddHostedService<OrderSyncWorker>();

// Platform branch and menu commands (WAS-272): a hosted service of its own, apart from the order sync cycle. It only
// reads: Unknown commands within their verification window, commands of stopped requests, and branch observation.
// Exits at once while no tenant is inside the Wasla:PlatformManagement gate.
builder.Services.AddPlatformCommandWorker();

// Removes the personal data of the people who ordered 30 days after their order ended (WAS-369), every night in a hosted
// service of its own. Off unless OrderCustomerDataRemoval:Enabled is true.
builder.Services.AddOrderCustomerDataWorker(builder.Configuration);

// Reads the platforms' refund requests every few minutes (WAS-379) in a hosted service of its own, apart from the order
// sync cycle. Off unless OrderRefunds:Enabled is true.
builder.Services.AddOrderRefundWorker(builder.Configuration);

// Writes down what couriers reported at the door, and tells the platform, once it can no longer be undone (WAS-428).
// Opens no tenant's database while every courier package is closed.
builder.Services.AddHostedService<CourierReportWorker>();

// Guided order training only: moves a practice order when its stage is due, between order-sync cycles.
builder.Services.AddSingleton<GuidedDemoSchedule>();
builder.Services.AddHostedService<GuidedDemoScheduler>();

var host = builder.Build();
host.Services.LogWebTenantChangeChannel(builder.Configuration, "Wasla.Worker");

await host.RunAsync();

