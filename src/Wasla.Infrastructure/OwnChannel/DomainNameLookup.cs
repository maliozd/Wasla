using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Threading.RateLimiting;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.OwnChannel;
using Wasla.Infrastructure.Options;

namespace Wasla.Infrastructure.OwnChannel;

/// <summary>
/// <see cref="IDomainNameLookup"/> (WAS-424). .com, .net and .org are asked through their registries' RDAP services, at the
/// addresses of IANA's list (data.iana.org/rdap/dns.json); .tr is not in it and has only a WHOIS service, behind its own switch
/// (<see cref="OwnChannelDomainLookupOptions.TrEnabled"/>). The limit is kept in memory, so it counts per process.
/// </summary>
internal sealed class DomainNameLookup(
    IHttpClientFactory clients,
    IWhoisClient whois,
    IMemoryCache cache,
    IOptionsMonitor<OwnChannelDomainLookupOptions> options,
    ILogger<DomainNameLookup> logger) : IDomainNameLookup, IDisposable
{
    public const string HttpClientName = "DomainNameLookup";
    public const string TrWhoisHost = "whois.trabis.gov.tr";

    /// <summary>Somebody waits for the answer.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(4);

    public static readonly TimeSpan KeptFor = TimeSpan.FromMinutes(10);

    /// <summary>Questions per restaurant in ten minutes. A name that was just asked for does not count again.</summary>
    public const int PerRestaurant = 20;

    private static readonly Dictionary<string, Uri> Rdap = new(StringComparer.Ordinal)
    {
        ["com"] = new("https://rdap.verisign.com/com/v1/domain/"),
        ["net"] = new("https://rdap.verisign.com/net/v1/domain/"),
        ["org"] = new("https://rdap.publicinterestregistry.org/rdap/domain/")
    };

    /// <summary>The second levels under .tr a restaurant can choose from. Under every other one, and for these alone, nothing is asked.</summary>
    private static readonly HashSet<string> TrSecondLevels = new(StringComparer.Ordinal) { "com", "net", "org", "web", "gen", "biz", "info" };

    private readonly PartitionedRateLimiter<Guid> _limit = PartitionedRateLimiter.Create<Guid, Guid>(tenantId =>
        RateLimitPartition.GetSlidingWindowLimiter(tenantId, _ => new SlidingWindowRateLimiterOptions
        {
            PermitLimit = PerRestaurant, Window = TimeSpan.FromMinutes(10), SegmentsPerWindow = 10, QueueLimit = 0
        }));

    public async Task<DomainNameAvailability> LookUpAsync(Guid tenantId, OwnDomainName name, CancellationToken ct)
    {
        if (Question(name) is not { } ask)
            return DomainNameAvailability.Unknown;

        // Who has a name is public and the same for every restaurant, so one answer serves all of them.
        var key = $"own-domain:{name.Ascii}";
        if (cache.TryGetValue(key, out DomainNameAvailability known))
            return known;

        using var permit = _limit.AttemptAcquire(tenantId);
        if (!permit.IsAcquired)
            return DomainNameAvailability.Unknown;

        using var limited = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limited.CancelAfter(Timeout);
        try
        {
            var answer = await ask(limited.Token).ConfigureAwait(false);
            if (answer != DomainNameAvailability.Unknown)
                cache.Set(key, answer, KeptFor);
            else
                logger.LogWarning("A domain registry gave no usable answer. Ending={Ending}", name.Labels[^1]);
            return answer;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or SocketException or IOException or OperationCanceledException)
        {
            logger.LogWarning("A domain registry did not answer. Ending={Ending} ExceptionType={ExceptionType}", name.Labels[^1], ex.GetType().Name);
            return DomainNameAvailability.Unknown;
        }
    }

    public void Dispose() => _limit.Dispose();

    /// <summary>How the registry of this name is asked; null when it cannot be, for example for a name below somebody's domain.</summary>
    private Func<CancellationToken, Task<DomainNameAvailability>>? Question(OwnDomainName name) => name.Labels switch
    {
        [_, var ending] when Rdap.TryGetValue(ending, out var registry) => ct => AskRdapAsync(new Uri(registry, name.Ascii), ct),
        [var own, "tr"] when options.CurrentValue.TrEnabled && !TrSecondLevels.Contains(own) => ct => AskTrAsync(name, ct),
        [_, var second, "tr"] when options.CurrentValue.TrEnabled && TrSecondLevels.Contains(second) => ct => AskTrAsync(name, ct),
        _ => null
    };

    /// <summary>RFC 9082: 200 for a domain the registry knows, 404 in RDAP's own format for one it does not.</summary>
    private async Task<DomainNameAvailability> AskRdapAsync(Uri address, CancellationToken ct)
    {
        using var client = clients.CreateClient(HttpClientName);
        using var response = await client.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        // Any other 404 is a service that moved, which would make every name look free.
        var isRdap = response.Content.Headers.ContentType?.MediaType is "application/rdap+json";
        return (response.StatusCode, isRdap) switch
        {
            (HttpStatusCode.OK, true) => DomainNameAvailability.Taken,
            (HttpStatusCode.NotFound, true) => DomainNameAvailability.LooksFree,
            _ => DomainNameAvailability.Unknown
        };
    }

    private async Task<DomainNameAvailability> AskTrAsync(OwnDomainName name, CancellationToken ct)
    {
        var answer = await whois.AskAsync(TrWhoisHost, name.Ascii, ct).ConfigureAwait(false);
        if (answer.Contains("No match found", StringComparison.OrdinalIgnoreCase))
            return DomainNameAvailability.LooksFree;
        return answer.Contains($"Domain Name: {name.Ascii}", StringComparison.OrdinalIgnoreCase) ? DomainNameAvailability.Taken : DomainNameAvailability.Unknown;
    }
}

/// <summary>One question to a WHOIS service (RFC 3912).</summary>
internal interface IWhoisClient
{
    Task<string> AskAsync(string host, string question, CancellationToken ct);
}

internal sealed class WhoisClient : IWhoisClient
{
    private const int Port = 43;
    private const int MaxAnswer = 16 * 1024;

    public async Task<string> AskAsync(string host, string question, CancellationToken ct)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(host, Port, ct).ConfigureAwait(false);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(question + "\r\n"), ct).ConfigureAwait(false);

        var answer = new byte[MaxAnswer];
        var length = await stream.ReadAtLeastAsync(answer, MaxAnswer, throwOnEndOfStream: false, ct).ConfigureAwait(false);
        // Only plain English words of the answer are read.
        return Encoding.Latin1.GetString(answer, 0, length);
    }
}

internal static class DomainNameLookupRegistration
{
    /// <summary>The restaurant's own domain: asking for a name, and the request to the team.</summary>
    public static IServiceCollection AddOwnChannelDomains(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<OwnChannelDomainLookupOptions>().Bind(configuration.GetSection(OwnChannelDomainLookupOptions.SectionName));
        services.AddMemoryCache();
        services.AddHttpClient(DomainNameLookup.HttpClientName, client =>
            {
                // The lookup has its own time limit. The name says nothing about Wasla or the restaurant.
                client.Timeout = System.Threading.Timeout.InfiniteTimeSpan;
                client.DefaultRequestHeaders.UserAgent.ParseAdd("domain-lookup/1.0");
                client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/rdap+json"));
            })
            // A redirect would leave the fixed addresses.
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
            // One line per request would name the domain; the lookup logs what goes wrong.
            .RemoveAllLoggers();
        services.AddSingleton<IWhoisClient, WhoisClient>();
        services.AddSingleton<IDomainNameLookup, DomainNameLookup>();
        return services.AddScoped<IOwnChannelDomainService, OwnChannelDomainService>();
    }
}
