using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.OwnChannel;
using Wasla.Infrastructure.OwnChannel;

namespace Wasla.UnitTests.OwnChannel;

/// <summary>
/// WAS-424: how the registries are asked, with the app's own HTTP client up to the network, which is a fake. What the real
/// registries answer is not checked here.
/// </summary>
public sealed class DomainNameLookupTests : IDisposable
{
    private readonly FakeNetwork _network = new();
    private readonly FakeWhois _whois = new();
    private readonly List<ServiceProvider> _services = [];
    private readonly Guid _restaurant = Guid.NewGuid();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _services.ForEach(s => s.Dispose());

    [Theory]
    [InlineData("kurguocakbasi.com", "https://rdap.verisign.com/com/v1/domain/kurguocakbasi.com")]
    [InlineData("kurguocakbasi.net", "https://rdap.verisign.com/net/v1/domain/kurguocakbasi.net")]
    [InlineData("kurguocakbasi.org", "https://rdap.publicinterestregistry.org/rdap/domain/kurguocakbasi.org")]
    public async Task OnlyTheName_GoesToTheRegistryOfItsEnding(string name, string address)
    {
        _network.Answer = Rdap(HttpStatusCode.NotFound);
        Assert.Equal(DomainNameAvailability.LooksFree, await AskAsync(Lookup(), name));
        var request = Assert.Single(_network.Requests);
        Assert.Equal((HttpMethod.Get, address), (request.Method, request.RequestUri!.AbsoluteUri));
        // What goes along says nothing about the restaurant or about Wasla.
        Assert.Equal(["Accept", "User-Agent"], request.Headers.Select(h => h.Key).Order());
        Assert.DoesNotContain("wasla", request.Headers.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OnlyAnAnswerInTheRegistrysOwnFormat_Counts()
    {
        var lookup = Lookup();
        _network.Answer = Rdap(HttpStatusCode.OK);
        Assert.Equal(DomainNameAvailability.Taken, await AskAsync(lookup, "alinmis.com"));
        // A service that moved answers 404 for everything, which must not make every name look free.
        _network.Answer = () => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("gone") };
        Assert.Equal(DomainNameAvailability.Unknown, await AskAsync(lookup, "kurgu-1.com"));
        _network.Answer = Rdap(HttpStatusCode.TooManyRequests);
        Assert.Equal(DomainNameAvailability.Unknown, await AskAsync(lookup, "kurgu-2.com"));
        _network.Answer = Rdap(HttpStatusCode.Redirect);
        Assert.Equal(DomainNameAvailability.Unknown, await AskAsync(lookup, "kurgu-3.com"));
        _network.Answer = () => throw new HttpRequestException("no network");
        Assert.Equal(DomainNameAvailability.Unknown, await AskAsync(lookup, "kurgu-4.com"));
        _network.Answer = () => throw new TaskCanceledException("too slow");
        Assert.Equal(DomainNameAvailability.Unknown, await AskAsync(lookup, "kurgu-5.com"));
    }

    /// <summary>A name below somebody's domain would look free in the registry, and an ending that is not on the list has no address to ask.</summary>
    [Theory]
    [InlineData("siparis.kurguocakbasi.com")]
    [InlineData("kurguocakbasi.istanbul")]
    [InlineData("kurguocakbasi.com.tr")]
    public async Task WhatCannotBeAsked_IsUnknown_WithoutAQuestion(string name)
    {
        Assert.Equal(DomainNameAvailability.Unknown, await AskAsync(Lookup(), name));
        Assert.Empty(_network.Requests);
        Assert.Empty(_whois.Questions);
    }

    [Fact]
    public async Task TheTrRegistry_IsAskedOnlyWithItsSwitch()
    {
        var lookup = Lookup(tr: true);
        _whois.Answer = name => $"** Domain Name: {name}\r\nDomain Status: Active";
        Assert.Equal(DomainNameAvailability.Taken, await AskAsync(lookup, "alinmis.com.tr"));
        _whois.Answer = name => $"No match found for {name}";
        Assert.Equal(DomainNameAvailability.LooksFree, await AskAsync(lookup, "kurguocakbasi.com.tr"));
        Assert.Equal(DomainNameAvailability.LooksFree, await AskAsync(lookup, "kurguocakbasi.tr"));
        // An answer about something else, and no answer.
        _whois.Answer = _ => "Too many requests";
        Assert.Equal(DomainNameAvailability.Unknown, await AskAsync(lookup, "kurgu-1.com.tr"));
        _whois.Answer = _ => throw new SocketException();
        Assert.Equal(DomainNameAvailability.Unknown, await AskAsync(lookup, "kurgu-2.com.tr"));
        Assert.All(_whois.Questions, q => Assert.Equal("whois.trabis.gov.tr", q.Host));

        // Second levels are nobody's to choose, and the closed ones are not asked for.
        var before = _whois.Questions.Count;
        Assert.Equal(DomainNameAvailability.Unknown, await AskAsync(lookup, "com.tr"));
        Assert.Equal(DomainNameAvailability.Unknown, await AskAsync(lookup, "kurgu.gov.tr"));
        Assert.Equal(DomainNameAvailability.Unknown, await AskAsync(lookup, "siparis.kurgu.com.tr"));
        Assert.Equal(before, _whois.Questions.Count);
    }

    [Fact]
    public async Task AnAnswerIsKept_AndOneWithoutIsNot()
    {
        var lookup = Lookup();
        _network.Answer = Rdap(HttpStatusCode.ServiceUnavailable);
        await AskAsync(lookup, "kurguocakbasi.com");
        _network.Answer = Rdap(HttpStatusCode.NotFound);
        Assert.Equal(DomainNameAvailability.LooksFree, await AskAsync(lookup, "kurguocakbasi.com"));
        Assert.Equal(DomainNameAvailability.LooksFree, await AskAsync(lookup, "www.Kurguocakbasi.com", Guid.NewGuid()));
        Assert.Equal(2, _network.Requests.Count);
    }

    [Fact]
    public async Task EveryRestaurantHasALimitOfItsOwn()
    {
        var lookup = Lookup();
        _network.Answer = Rdap(HttpStatusCode.NotFound);
        for (var i = 0; i < DomainNameLookup.PerRestaurant; i++)
            Assert.Equal(DomainNameAvailability.LooksFree, await AskAsync(lookup, $"kurgu-{i}.com"));
        Assert.Equal(DomainNameAvailability.Unknown, await AskAsync(lookup, "kurgu-son.com"));
        Assert.Equal(DomainNameAvailability.LooksFree, await AskAsync(lookup, "kurgu-0.com"));
        Assert.Equal(DomainNameLookup.PerRestaurant, _network.Requests.Count);
        Assert.Equal(DomainNameAvailability.LooksFree, await AskAsync(lookup, "kurgu-son.com", Guid.NewGuid()));
    }

    [Fact]
    public async Task ALeftPage_EndsTheQuestion()
    {
        using var left = new CancellationTokenSource();
        await left.CancelAsync();
        _network.Answer = Rdap(HttpStatusCode.NotFound);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Lookup().LookUpAsync(_restaurant, OwnDomainName.Read("kurguocakbasi.com")!, left.Token));
    }

    private Task<DomainNameAvailability> AskAsync(IDomainNameLookup lookup, string name, Guid? restaurant = null) =>
        lookup.LookUpAsync(restaurant ?? _restaurant, OwnDomainName.Read(name)!, Ct);

    private IDomainNameLookup Lookup(bool tr = false)
    {
        var services = new ServiceCollection().AddLogging();
        services.AddOwnChannelDomains(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Wasla:OwnChannel:DomainLookup:TrEnabled"] = tr.ToString() }).Build());
        services.AddHttpClient(DomainNameLookup.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => _network);
        services.AddSingleton<IWhoisClient>(_whois);
        _services.Add(services.BuildServiceProvider());
        return _services[^1].GetRequiredService<IDomainNameLookup>();
    }

    private static Func<HttpResponseMessage> Rdap(HttpStatusCode status) => () => new HttpResponseMessage(status)
    {
        Content = new StringContent("{}", new MediaTypeHeaderValue("application/rdap+json"))
    };

    private sealed class FakeNetwork : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];
        public Func<HttpResponseMessage> Answer { get; set; } = () => throw new InvalidOperationException("Nothing was to be asked.");

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request);
            return Task.FromResult(Answer());
        }
    }

    private sealed class FakeWhois : IWhoisClient
    {
        public List<(string Host, string Question)> Questions { get; } = [];
        public Func<string, string> Answer { get; set; } = _ => throw new InvalidOperationException("Nothing was to be asked.");

        public Task<string> AskAsync(string host, string question, CancellationToken ct)
        {
            Questions.Add((host, question));
            return Task.FromResult(Answer(question));
        }
    }
}
