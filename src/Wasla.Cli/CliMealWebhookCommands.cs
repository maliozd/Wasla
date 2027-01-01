using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wasla.Application.Abstractions.Security;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Platform.TrendyolGo.Webhooks;
using Wasla.Infrastructure.Services;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.TrendyolGo;

namespace Wasla.Cli;

/// <summary>What <c>meal-webhook-registration</c> is asked to do. Without one of the actions it only reads and compares.</summary>
internal sealed record MealWebhookRegistrationRequest
{
    public string? Name { get; init; }
    public string? TokenFile { get; init; }

    /// <summary>The test shop's registration at the stage API instead of the live one.</summary>
    public bool Stage { get; init; }

    public bool Apply { get; init; }
    public bool Enable { get; init; }
    public bool Disable { get; init; }
    public bool RefreshToken { get; init; }
    public bool TestOrder { get; init; }

    /// <summary>The file a new header secret is written to.</summary>
    public string? NewSecretFile { get; init; }

    /// <summary>The file whose header secret is registered.</summary>
    public string? SendSecretFile { get; init; }

    /// <summary>The restaurant whose seller the text for Trendyol GO names.</summary>
    public string? PrintRequestForSlug { get; init; }

    public int Actions =>
        new[] { Apply, Enable, Disable, RefreshToken, TestOrder, NewSecretFile is not null, SendSecretFile is not null, PrintRequestForSlug is not null }.Count(chosen => chosen);
}

/// <summary>
/// Operator commands of the Trendyol GO Meal webhook (WAS-175). <see cref="InboxAsync"/> lists and replays the stored events of
/// every restaurant. <see cref="RegistrationAsync"/> compares the registration at Trendyol GO with what Wasla wants and, only
/// when told to, changes it. Secrets never reach the console: sellers' keys come from the encrypted platform connections, the
/// registration's token and a new header secret live in files only their owner can read, and only the secret's SHA-256 is
/// printed.
/// </summary>
internal static class CliMealWebhookCommands
{
    /// <summary>The registration is as wanted, or the asked change is made.</summary>
    internal const int AsWanted = 0;

    /// <summary>Nothing could be read or done: a setting, a file, a database, or Trendyol GO refused or did not answer.</summary>
    internal const int NotDone = 2;

    /// <summary>The registration was read and differs from what is wanted, or is switched off.</summary>
    internal const int Differs = 3;

    private static readonly Regex IntegratorName = new("^[A-Za-z0-9]{3,64}\\z", RegexOptions.CultureInvariant);
    private static readonly Regex HeaderSecret = new("^[A-Za-z0-9_-]{43}\\z", RegexOptions.CultureInvariant);
    private static readonly JsonSerializerOptions RequestJson = new(JsonSerializerDefaults.Web) { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <param name="provider">Stands in for Trendyol GO in tests.</param>
    public static async Task<int> RegistrationAsync(IHost host, MealWebhookRegistrationRequest request, CancellationToken ct, HttpMessageHandler? provider = null)
    {
        if (request.Actions > 1)
            return Fail("Choose at most one action.");

        try
        {
            if (request.NewSecretFile is not null)
                return await NewSecretAsync(request.NewSecretFile, ct).ConfigureAwait(false);

            if (request.Name is null || !IntegratorName.IsMatch(request.Name))
                return Fail("--name must be 3 to 64 letters or digits: Trendyol GO requires an alphanumeric, unique name.");
            if (request.TestOrder && !request.Stage)
                return Fail("--test-order is only for the test shop (--stage): a real restaurant would get the order.");

            var configuration = host.Services.GetRequiredService<IConfiguration>();
            if (ProviderModeResolver.Resolve(configuration).IsMock)
                return Fail("Platforms:ProviderMode is Mock: nothing is asked of Trendyol GO.");

            var testShop = configuration.GetSection(TrendyolGoMealWebhookPilotOptions.SectionName).Get<TrendyolGoMealWebhookPilotOptions>() ?? new();
            var trendyolGo = configuration.GetSection(TrendyolGoOptions.SectionName).Get<TrendyolGoOptions>() ?? new();
            if (request.Stage && !TrendyolGoMealIntegratorExpectation.IsStageApiBaseUrl(testShop.ProviderApiBaseUrl))
                return Fail($"--stage needs the test shop's connection on {TrendyolGoMealIntegratorExpectation.StageApiBaseUrl} ({TrendyolGoMealWebhookPilotOptions.SectionName}:ProviderApiBaseUrl).");
            if (!request.Stage && !TrendyolGoMealIntegratorExpectation.IsLiveApiBaseUrl(trendyolGo.BaseUrl))
                return Fail($"The live registration needs {TrendyolGoOptions.SectionName}:BaseUrl to be {TrendyolGoMealIntegratorExpectation.LiveApiBaseUrl}. The test shop's is reached with --stage.");

            var webhook = configuration.GetSection(TrendyolGoMealWebhookOptions.SectionName).Get<TrendyolGoMealWebhookOptions>() ?? new();
            // Switching off must work whatever else is configured.
            if (!request.Disable && !webhook.Enabled)
                return Fail($"{TrendyolGoMealWebhookOptions.SectionName}:Enabled is not true: Wasla receives no event and does not know which sellers it wants.");
            var receiver = TrendyolGoMealIntegratorExpectation.CanonicalReceiverBaseUrl(webhook.PublicBaseUrl);
            if (!request.Disable && receiver is null)
                return Fail($"{TrendyolGoMealWebhookOptions.SectionName}:PublicBaseUrl must be exactly https://<host>{TrendyolGoMealIntegratorExpectation.ReceiverPath}, shorter than 100 characters.");

            await using var scope = host.Services.CreateAsyncScope();
            var sellers = new TrendyolGoMealSellerRegistration(
                scope.ServiceProvider.GetRequiredService<CentralDbContext>(),
                scope.ServiceProvider.GetRequiredService<ITenantDbContextFactory>(),
                scope.ServiceProvider.GetRequiredService<ISecretManager>(),
                testShop);
            var wanted = await sellers.WantedAsync(request.Stage, ct).ConfigureAwait(false);
            if (request.PrintRequestForSlug is not null)
                return PrintRequest(request.Name, receiver!, wanted, request.PrintRequestForSlug.Trim());

            using var http = new HttpClient(provider ?? new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false })
            {
                BaseAddress = new Uri((request.Stage ? TrendyolGoMealIntegratorExpectation.StageApiBaseUrl : TrendyolGoMealIntegratorExpectation.LiveApiBaseUrl) + "/"),
                Timeout = TimeSpan.FromSeconds(30)
            };
            var client = new TrendyolGoMealIntegratorClient(
                http,
                trendyolGo.AgentName,
                PlatformConnectionService.TrendyolGoExecutorEmail,
                wanted.Sellers.Count == 0 ? null : wanted.Sellers[0].SellerId,
                request.Name,
                await ReadTokenAsync(request.TokenFile, ct).ConfigureAwait(false));

            if (request.Disable)
            {
                await client.DisableAsync(ct).ConfigureAwait(false);
                return Done("Switched off: Trendyol GO sends no event. Orders arrive by polling.");
            }

            if (request.RefreshToken)
                return await RefreshTokenAsync(client, request.TokenFile!, ct).ConfigureAwait(false);

            async Task<TrendyolGoMealRegistrationState> ReadAsync()
            {
                var view = await client.GetAsync(ct).ConfigureAwait(false);
                var state = new TrendyolGoMealRegistrationState(view, TrendyolGoMealIntegratorExpectation.Differences(view, receiver!), wanted);
                Print(request.Name, state);
                return state;
            }

            if (request.SendSecretFile is not null)
                return await SendSecretAsync(client, webhook, receiver!, request.SendSecretFile, ReadAsync, ct).ConfigureAwait(false);

            var state = await ReadAsync().ConfigureAwait(false);
            if (request.Enable)
                return await EnableAsync(client, state, ReadAsync, ct).ConfigureAwait(false);
            if (request.TestOrder)
                return await TestOrderAsync(client, sellers, state, testShop, ct).ConfigureAwait(false);
            if (!request.Apply)
                return state.AsWanted ? AsWanted : Differs;
            if (state.ToAdd.Count == 0 && state.ToRemove.Count == 0)
            {
                Console.WriteLine("No seller to add or remove.");
                return state.AsWanted ? AsWanted : Differs;
            }

            foreach (var change in await sellers.ApplyAsync(client, state, request.Stage, ct).ConfigureAwait(false))
                Print(change);
            return (await ReadAsync().ConfigureAwait(false)).AsWanted ? AsWanted : Differs;
        }
        catch (Exception ex) when (ex is TrendyolGoMealIntegratorException or TrendyolGoSellerCredentialsException or OperatorFileException or InvalidOperationException)
        {
            return Fail(ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Fail("A file could not be read or written: " + ex.Message);
        }
    }

    /// <summary>Prints the Create Integrator body for Trendyol GO, who makes the live registration. It holds nothing secret.</summary>
    private static int PrintRequest(string name, string receiver, TrendyolGoWantedSellers wanted, string slug)
    {
        var seller = wanted.Sellers.FirstOrDefault(s => s.Connections.Any(c => string.Equals(c.TenantSlug, slug, StringComparison.OrdinalIgnoreCase)));
        if (seller is null)
            return Fail($"{slug} has no active Trendyol GO connection here with a seller number. A new connection is known after a minute.");

        Console.WriteLine(JsonSerializer.Serialize(TrendyolGoMealIntegratorExpectation.CreateRequest(name, receiver, seller.SellerId), RequestJson));
        return AsWanted;
    }

    /// <summary>Switches the registration on, only when its address and events are as expected and it holds a restaurant's seller.</summary>
    private static async Task<int> EnableAsync(
        TrendyolGoMealIntegratorClient client, TrendyolGoMealRegistrationState state, Func<Task<TrendyolGoMealRegistrationState>> read, CancellationToken ct)
    {
        if (state.Differences.Count > 0)
            return Fail("Not switched on: its address, timeout, events or header secret are not the expected ones. --send-secret sets them.");
        if (!state.ServesARestaurant)
            return Fail("Not switched on: it holds no seller of a restaurant. --apply adds them.");
        if (state.View.Enabled)
            return Done("It was on already.");

        await client.EnableAsync(ct).ConfigureAwait(false);
        Console.WriteLine("Asked Trendyol GO to switch it on. It now reports:");
        return (await read().ConfigureAwait(false)).View.Enabled ? AsWanted : Differs;
    }

    /// <summary>
    /// Registers the address, the timeout, the events and the header secret of a file, whose SHA-256 must be configured first,
    /// so that no event is refused. The file goes once Trendyol GO reports the rest as expected; until then the same
    /// secret can be sent again.
    /// </summary>
    private static async Task<int> SendSecretAsync(
        TrendyolGoMealIntegratorClient client,
        TrendyolGoMealWebhookOptions webhook,
        string receiver,
        string file,
        Func<Task<TrendyolGoMealRegistrationState>> read,
        CancellationToken ct)
    {
        var secret = await ReadSecretFileAsync(file, "--send-secret", ct).ConfigureAwait(false);
        if (!HeaderSecret.IsMatch(secret))
            return Fail("--send-secret: the file does not hold a secret --new-secret wrote.");
        if (!webhook.SecretSha256.Contains(SecretSha256(secret), StringComparer.OrdinalIgnoreCase))
        {
            return Fail($"Nothing sent: {TrendyolGoMealWebhookOptions.SectionName}:SecretSha256 does not hold {SecretSha256(secret)}, so Wasla would refuse every event. " +
                        "Set it, restart Api and Worker, then run this again.");
        }

        await client.UpdateAsync(receiver, secret, ct).ConfigureAwait(false);
        Console.WriteLine("Address, timeout, events and header secret sent. Trendyol GO now reports:");
        if ((await read().ConfigureAwait(false)).Differences.Count > 0)
            return Differs;

        File.Delete(file);
        return Done($"{file} is deleted: only Trendyol GO holds the secret now. A hash of an earlier secret can leave SecretSha256.");
    }

    /// <summary>Asks for a webhook test order in the test shop, only while its registration is on and as expected.</summary>
    private static async Task<int> TestOrderAsync(
        TrendyolGoMealIntegratorClient client,
        TrendyolGoMealSellerRegistration sellers,
        TrendyolGoMealRegistrationState state,
        TrendyolGoMealWebhookPilotOptions testShop,
        CancellationToken ct)
    {
        if (!state.AsWanted || state.Wanted.Sellers.Count != 1 || !long.TryParse(testShop.StoreId, NumberStyles.None, CultureInfo.InvariantCulture, out var storeId))
            return Fail("No test order requested: the test shop's registration must be on, without a difference.");

        var seller = state.Wanted.Sellers[0];
        var credentials = await sellers.CredentialsAsync(seller.SellerId, seller.Connections[0], stage: true, ct).ConfigureAwait(false);
        var orderNumber = await client.CreateTestOrderAsync(credentials, storeId, ct).ConfigureAwait(false);
        return Done($"Webhook test order requested. OrderNumber={orderNumber ?? "-"}");
    }

    /// <summary>Replaces the token in its file. The new file is made before Trendyol GO is asked, so the answer has a place to go.</summary>
    private static async Task<int> RefreshTokenAsync(TrendyolGoMealIntegratorClient client, string tokenFile, CancellationToken ct)
    {
        var next = tokenFile + ".new";
        try
        {
            await using (var writer = CreateOwnerOnly(next))
                await writer.WriteAsync(await client.RefreshTokenAsync(ct).ConfigureAwait(false)).ConfigureAwait(false);
        }
        catch (TrendyolGoMealIntegratorException)
        {
            File.Delete(next);
            throw;
        }

        File.Move(next, tokenFile, overwrite: true);
        return Done($"{tokenFile} holds a new token. It is not shown here.");
    }

    /// <summary>Writes a new 256-bit header secret to a new file and prints the SHA-256 to configure.</summary>
    private static async Task<int> NewSecretAsync(string file, CancellationToken ct)
    {
        var secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        await using (var writer = CreateOwnerOnly(file))
            await writer.WriteAsync(secret.AsMemory(), ct).ConfigureAwait(false);

        Console.WriteLine($"A new header secret is in {file} (owner read/write only). It is not shown here.");
        Console.WriteLine("Set its SHA-256 and restart Api and Worker before --send-secret (__1 while another secret is in use):");
        Console.WriteLine($"  TrendyolGoMealWebhook__SecretSha256__0=\"{SecretSha256(secret)}\"");
        return AsWanted;
    }

    private static string SecretSha256(string secret) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret))).ToLowerInvariant();

    /// <summary>Prints the registration as Trendyol GO reports it and everything that is not as wanted.</summary>
    private static void Print(string name, TrendyolGoMealRegistrationState state)
    {
        var view = state.View;
        var changed = ProviderTime(view.LastModifiedDate);
        Console.WriteLine(view.Enabled
            ? $"{name}: on, last changed {changed}"
            : $"{name}: OFF, last changed {changed}. No event comes; orders arrive by polling every 30 seconds. --enable switches it on.");
        Console.WriteLine($"  Address: {view.BaseUrl ?? "-"}");
        Console.WriteLine($"  Sellers: {view.SellerIds.Count} registered, {state.Wanted.Sellers.Count} wanted");
        foreach (var difference in state.Differences)
            Console.WriteLine("  ! " + difference);
        foreach (var seller in state.ToAdd)
            Console.WriteLine($"  + Seller {seller.SellerId} ({seller.Restaurants}) is to be added.");
        foreach (var seller in state.ToRemove)
        {
            Console.WriteLine(seller == state.LastOne
                ? $"  ! Seller {seller} is used by no restaurant but stays: without a seller Trendyol GO switches the registration off. Use --disable."
                : $"  - Seller {seller} is used by no restaurant and is to be removed.");
        }

        foreach (var slug in state.Wanted.WithoutNumber)
            Console.WriteLine($"  ! The seller of {slug} is not a number and cannot be registered.");
        if (state.AsWanted)
            Console.WriteLine("  As wanted.");
    }

    private static void Print(TrendyolGoSellerChange change)
    {
        Console.WriteLine(change.Result switch
        {
            TrendyolGoSellerChangeResult.Added => $"Seller {change.SellerId} added.",
            TrendyolGoSellerChangeResult.NotAdded => $"Seller {change.SellerId} NOT added. {change.Reason}",
            TrendyolGoSellerChangeResult.Removed => $"Seller {change.SellerId} removed.",
            TrendyolGoSellerChangeResult.NotRemoved => $"Seller {change.SellerId} NOT removed. {change.Reason}",
            _ => $"Seller {change.SellerId} stays: it is the last one."
        });
    }

    /// <summary>A provider's Unix time in milliseconds for display; "-" when missing or outside what a date can hold.</summary>
    private static string ProviderTime(long? milliseconds) =>
        milliseconds is { } ms and >= 0 && ms <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()
            ? DateTimeOffset.FromUnixTimeMilliseconds(ms).ToString("u", CultureInfo.InvariantCulture)
            : "-";

    /// <summary>Lists the newest stored webhook events, of every restaurant or of one, or queues one of them again.</summary>
    public static async Task<int> InboxAsync(IHost host, int limit, string? slug, string? replay, CancellationToken ct)
    {
        Guid? tenantId = null;
        if (!string.IsNullOrWhiteSpace(slug))
        {
            var tenant = await CliCommands.ResolveTenantAsync(host, slug, null, ct).ConfigureAwait(false);
            if (tenant is null)
                return 2;
            tenantId = tenant.Id;
        }

        await using var scope = host.Services.CreateAsyncScope();
        var central = scope.ServiceProvider.GetRequiredService<CentralDbContext>();

        if (!string.IsNullOrWhiteSpace(replay))
        {
            if (!Guid.TryParse(replay, out var eventId))
                return Fail("--replay must be an event id (GUID).");
            var requeued = await TrendyolGoMealWebhookInspection.ReplayAsync(central, eventId, DateTime.UtcNow, ct).ConfigureAwait(false);
            Console.WriteLine(requeued
                ? $"Event {eventId} is queued again; the Worker processes it within seconds."
                : $"Event {eventId} was not replayed: only Failed or Processed events can be.");
            if (!requeued)
                return 2;
        }

        var events = await TrendyolGoMealWebhookInspection.ListAsync(central, limit, tenantId, ct).ConfigureAwait(false);
        if (events.Count == 0)
        {
            Console.WriteLine("No Trendyol GO Meal webhook events are stored.");
            return 0;
        }

        foreach (var e in events)
        {
            Console.WriteLine(
                $"{e.Id}  Tenant={e.TenantSlug ?? "-"}  Received={e.ReceivedAtUtc:u}  Event={e.EventType}  Package={e.ExternalOrderId}  " +
                $"Deliveries={e.DeliveryCount}  Status={e.Status}  Attempts={e.Attempts}  Outcome={e.Outcome ?? "-"}  Order={e.OrderId?.ToString() ?? "-"}  " +
                $"Processed={e.ProcessedAtUtc?.ToString("u") ?? "-"}  Next={(e.Status == ProviderWebhookEventStatus.Pending ? e.NextAttemptAtUtc.ToString("u") : "-")}  " +
                $"Error={e.LastError ?? "-"}");
        }

        return 0;
    }

    private static async Task<string> ReadTokenAsync(string? tokenFile, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(tokenFile))
            throw new OperatorFileException("--token-file is needed: the file that holds the registration's token.");
        return await ReadSecretFileAsync(tokenFile, "--token-file", ct).ConfigureAwait(false);
    }

    private static async Task<string> ReadSecretFileAsync(string file, string option, CancellationToken ct)
    {
        if (!File.Exists(file))
            throw new OperatorFileException($"{option}: {file} does not exist.");
        var text = (await File.ReadAllTextAsync(file, ct).ConfigureAwait(false)).Trim();
        return text.Length > 0 && !text.Any(char.IsWhiteSpace) ? text : throw new OperatorFileException($"{option}: {file} does not hold one value.");
    }

    /// <summary>A new file only its owner can read and write. An existing one is never overwritten.</summary>
    private static StreamWriter CreateOwnerOnly(string file)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new StreamWriter(new FileStream(file, options));
    }

    private static int Done(string message)
    {
        Console.WriteLine(message);
        return AsWanted;
    }

    private static int Fail(string message)
    {
        Console.Error.WriteLine(message);
        return NotDone;
    }

    private sealed class OperatorFileException(string message) : Exception(message);
}
