using Wasla.Api;
using Wasla.Api.Security;
using Wasla.Api.Tenant;
using Wasla.Application.Abstractions.Orders.Services;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Infrastructure.DependencyInjection;
using Wasla.Infrastructure.Diagnostics;
using Wasla.Infrastructure.Platform.TrendyolGo.Webhooks;
using Wasla.Infrastructure.Platform.Yemeksepeti.Direct;
using Wasla.Infrastructure.Realtime;
using Wasla.Infrastructure.Security;
using Wasla.Infrastructure.Sync;
using Serilog;
using Serilog.Events;

AesSecretManager.ValidateMasterKeyOrThrow();

var builder = WebApplication.CreateBuilder(args);

Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .Enrich.FromLogContext()
    .WriteTo.Console(outputTemplate: WaslaLogOutput.Template)
    .WriteTo.File("logs/wasla-api-.log", rollingInterval: RollingInterval.Day, outputTemplate: WaslaLogOutput.Template)
    .CreateBootstrapLogger();

builder.Host.UseSerilog((ctx, services, cfg) =>
{
    cfg.ReadFrom.Services(services)
        .ReadFrom.Configuration(ctx.Configuration)
        .Enrich.FromLogContext()
        .WriteTo.Console(outputTemplate: WaslaLogOutput.Template)
        .WriteTo.File("logs/wasla-api-.log", rollingInterval: RollingInterval.Day, outputTemplate: WaslaLogOutput.Template);
});

builder.Services.AddHttpContextAccessor();
builder.Services.AddMemoryCache();

builder.Services.AddWaslaApiDataProtection(builder.Configuration, OperatingSystem.IsWindows());

builder.Services.AddScoped<ICurrentTenantService, CurrentTenantService>();

builder.Services.AddScoped<IOrderSyncService, OrderSyncService>();

builder.Services.AddWaslaInfrastructure(builder.Configuration);

// Trendyol GO Meal webhook stage pilot: off unless configured; refuses to start half-configured or off the stage API.
builder.Services.AddTrendyolGoMealWebhookPilot(builder.Configuration);
// Trendyol GO Meal webhook of every restaurant (WAS-175): off unless TrendyolGoMealWebhook:Enabled is true, and never
// together with the pilot.
builder.Services.AddTrendyolGoMealWebhook(builder.Configuration);
builder.Services.AddYemeksepetiDirect(builder.Configuration);
// Same host-domain startup policy as Wasla.Web (WAS-66).
builder.Services.AddWaslaHostDomains(builder.Configuration, builder.Environment);

// Print Bridge job reports this process records are announced to Wasla.Web's open screens (Realtime:Internal). Same
// startup policy as Wasla.Worker: outside Development it must be configured or explicitly disabled (WAS-103).
builder.Services.AddWaslaWebTenantChangeNotifier(builder.Configuration, builder.Environment);
builder.Services.AddWaslaHealthChecks();
builder.Services.Configure<RequestDiagnosticsOptions>(options =>
{
    options.LogRequestCompletion = false;
});

builder.Services.AddWaslaApiTenantAuthentication(CookieSecurePolicy.Always);

// POST /api/auth/validate attempts and failures per tenant and client network (AuthenticationRateLimiting section) and
// the account cooldown (AuthenticationBackoff section).
builder.Services.AddWaslaApiAuthenticationRateLimiting(builder.Configuration);

// X-Forwarded-For / X-Forwarded-Proto only from the proxies listed under TrustedProxies.
builder.Services.AddWaslaTrustedProxies(builder.Configuration);

// Unknown tenant hosts: one CentralDb lookup per host per short TTL, bounded in size (TenantResolution:MissCache).
builder.Services.AddWaslaTenantHostMissCache(builder.Configuration);

builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

var app = builder.Build();
app.Services.LogWebTenantChangeChannel(builder.Configuration, "Wasla.Api");

// First, so that request logging and rate-limit partitions see the forwarded client.
app.UseWaslaTrustedProxies();

app.UseSerilogRequestLogging(options =>
{
    options.IncludeQueryInRequestPath = false;
    options.MessageTemplate = "HTTP {RequestMethod} {RequestPath} responded {StatusCode} in {Elapsed:0.0000} ms TraceId={TraceId} TenantId={TenantId}";
    options.GetLevel = (httpContext, _, exception) =>
    {
        if (exception is not null || httpContext.Response.StatusCode >= 500)
            return LogEventLevel.Error;
        if (RequestDiagnosticPaths.LogCompletionAtDebug(httpContext.Request.Path, httpContext.Response.StatusCode))
            return LogEventLevel.Debug;
        return LogEventLevel.Information;
    };
    options.EnrichDiagnosticContext = (diagnosticContext, httpContext) =>
    {
        if (httpContext.Items.TryGetValue(RequestLogState.ItemKey, out var value) && value is RequestLogState state)
        {
            diagnosticContext.Set("TraceId", state.TraceId);
            if (state.TenantId is not null)
                diagnosticContext.Set("TenantId", state.TenantId);
        }
    };
});
app.UseMiddleware<RequestDiagnosticsMiddleware>();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

// Tenant resolution → Print Bridge device auth → tenant cookie (revalidated per request) → role policies.
app.UseWaslaApiRequestPipeline();
app.MapWaslaApiEndpoints();

app.Run();

