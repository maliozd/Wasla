using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Application.Abstractions.Security;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.DependencyInjection;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.PlatformManagement;
using Wasla.Integrations.Platform.StoreMenu;
using Wasla.UnitTests.Platform;

namespace Wasla.UnitTests.PlatformManagement;

/// <summary>
/// One simulated Wasla.Worker process for the platform command worker tests (WAS-272): its own service provider, built
/// with the Worker's own registration (<see cref="PlatformCommandWorkerServiceCollectionExtensions.AddPlatformCommandWorker"/>)
/// over the given tenant databases, tenant check, clock and scripted store and menu clients. No package client, sync
/// service or real provider is registered, so a Worker path that reached for one would fail.
/// </summary>
internal sealed class WorkerProcess : IAsyncDisposable
{
    private WorkerProcess(ServiceProvider services, CapturedLogs logs)
    {
        Services = services;
        Logs = logs;
        Worker = services.GetServices<IHostedService>().OfType<PlatformCommandWorker>().Single();
    }

    public ServiceProvider Services { get; }

    public CapturedLogs Logs { get; }

    public PlatformCommandWorker Worker { get; }

    public static WorkerProcess Create(
        ITenantDbContextFactory databases,
        IPlatformManagementGate gate,
        TimeProvider clock,
        IEnumerable<IPlatformStoreClient> stores,
        IEnumerable<IPlatformMenuClient> menus,
        IEnumerable<IPlatformProductPriceClient>? prices = null)
    {
        var logs = new CapturedLogs();
        var services = new ServiceCollection();
        services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Trace).AddProvider(logs));
        services.AddSingleton(databases);
        services.AddSingleton(gate);
        services.AddSingleton(clock);
        foreach (var store in stores)
            services.AddSingleton(store);
        foreach (var menu in menus)
            services.AddSingleton(menu);
        foreach (var price in prices ?? [])
            services.AddSingleton(price);
        services.AddSingleton<ISecretManager, PassthroughSecrets>();

        // What AddWaslaInfrastructure registers for the Worker to use, then the Worker's own registration.
        services.AddScoped<IPlatformCommandTakeover, PlatformCommandTakeover>();
        services.AddScoped<IPlatformTargetObservationRecorder, PlatformTargetObservationRecorder>();
        services.AddPlatformCommandWorker();

        return new WorkerProcess(services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }), logs);
    }

    /// <summary>One round over the gated tenants, as the hosted service runs it every few seconds.</summary>
    public Task RunRoundAsync(CancellationToken ct) => Worker.RunRoundAsync(ct);

    public ValueTask DisposeAsync() => Services.DisposeAsync();
}

/// <summary>Every log entry of one simulated process: level, category, rendered message, properties and exception.</summary>
internal sealed class CapturedLogs : ILoggerProvider
{
    private readonly ConcurrentQueue<LogEntry> _entries = new();

    public IReadOnlyList<LogEntry> Entries => [.. _entries];

    public IReadOnlyList<LogEntry> AtLeast(LogLevel level) => Entries.Where(e => e.Level >= level).ToList();

    public IReadOnlyList<LogEntry> Containing(string text) =>
        Entries.Where(e => e.Message.Contains(text, StringComparison.Ordinal)).ToList();

    public ILogger CreateLogger(string categoryName) => new Logger(categoryName, _entries);

    public void Dispose()
    {
    }

    private sealed class Logger(string category, ConcurrentQueue<LogEntry> entries) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var properties = state as IReadOnlyList<KeyValuePair<string, object?>> ?? [];
            var byName = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var property in properties)
                byName[property.Key] = property.Value;
            entries.Enqueue(new LogEntry(logLevel, category, formatter(state, exception), byName, exception));
        }
    }
}

internal sealed record LogEntry(
    LogLevel Level,
    string Category,
    string Message,
    IReadOnlyDictionary<string, object?> Properties,
    Exception? Exception);

/// <summary>Rows the Worker tests seed and read.</summary>
internal static class WorkerSeed
{
    public static readonly Guid User = Guid.Parse("c0ffee00-0000-4000-8000-000000000272");

    /// <summary>
    /// An <c>Unknown</c> command as the request (WAS-269) leaves it after <paramref name="attempts"/> reads, with its
    /// target row; its next read is due at <see cref="PlatformCommandWindow.NextReadAt"/>.
    /// </summary>
    public static PlatformCommand Unknown(
        TenantDbContext db,
        Guid connectionId,
        DateTime unknownAt,
        PlatformTargetKind kind = PlatformTargetKind.Product,
        string targetId = "P-1",
        PlatformTargetStatus target = PlatformTargetStatus.Passive,
        int attempts = 1,
        DateTime? lockedUntil = null,
        string storeId = "STORE-1",
        string? supplierId = "SUPPLIER-1")
    {
        var command = Command(connectionId, kind, targetId, target, PlatformCommandStatus.Unknown, unknownAt.AddSeconds(-20), storeId, supplierId);
        command.Outcome = PlatformCommandOutcomes.Unconfirmed;
        command.UnknownAt = unknownAt;
        command.VerificationAttempts = attempts;
        command.NextReadAt = PlatformCommandWindow.NextReadAt(unknownAt, attempts);
        command.LockedUntil = lockedUntil;
        db.PlatformCommands.Add(command);
        db.PlatformTargetStates.Add(State(connectionId, kind, targetId, target, PlatformTargetReconciliation.Unknown, command.CreatedAt, storeId));
        db.SaveChanges();
        return command;
    }

    public static PlatformCommand Command(
        Guid connectionId,
        PlatformTargetKind kind,
        string targetId,
        PlatformTargetStatus target,
        PlatformCommandStatus status,
        DateTime createdAt,
        string storeId = "STORE-1",
        string? supplierId = "SUPPLIER-1") => new()
    {
        ConnectionId = connectionId,
        TargetKind = kind,
        ProviderTargetId = targetId,
        TargetStatus = target,
        DesiredVersion = 1,
        IdempotencyKey = Guid.NewGuid().ToString("N"),
        StoreIdSnapshot = storeId,
        SupplierIdSnapshot = supplierId,
        Status = status,
        RequestedByUserId = User,
        CreatedAt = createdAt,
        UpdatedAt = createdAt
    };

    public static PlatformTargetState State(
        Guid connectionId,
        PlatformTargetKind kind,
        string targetId,
        PlatformTargetStatus? desired,
        PlatformTargetReconciliation reconciliation,
        DateTime at,
        string storeId = "STORE-1",
        PlatformTargetStatus? observed = null,
        DateTime? observedAt = null) => new()
    {
        ConnectionId = connectionId,
        TargetKind = kind,
        ProviderTargetId = targetId,
        StoreIdSnapshot = storeId,
        DesiredStatus = desired,
        DesiredVersion = desired is null ? 0 : 1,
        DesiredByUserId = desired is null ? null : User,
        DesiredAt = desired is null ? null : at,
        ObservedStatus = observed,
        ObservedAt = observed is null ? null : observedAt ?? at,
        Reconciliation = reconciliation,
        CreatedAt = at,
        UpdatedAt = at
    };

    /// <summary>A write from a Worker path fails the test loudly; the scripted clients still count it.</summary>
    public static void TrapWrites(ScriptedStoreClient store) =>
        store.OnWrite = (_, _) => throw new InvalidOperationException("A Worker path sent a branch write.");

    public static void TrapWrites(ScriptedMenuClient menu) =>
        menu.OnWrite = (_, _, _) => throw new InvalidOperationException("A Worker path sent a product write.");
}
