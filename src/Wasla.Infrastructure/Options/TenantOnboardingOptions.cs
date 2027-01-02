using Microsoft.Extensions.Options;
using Wasla.Application.Onboarding;
using Wasla.Application.OwnChannel;

namespace Wasla.Infrastructure.Options;

public sealed class TenantOnboardingOptions
{
    public const string SectionName = "Wasla:TenantOnboarding";

    /// <summary>
    /// The public marketing site's domain (<c>wasla.tr</c>; Development <c>wasla.local</c>). It and <c>www.</c> in front
    /// of it serve the marketing pages, signup and checkout. The default is the Development domain; outside Development
    /// Wasla.Web and Wasla.Api refuse to start unless it is set to a public host name
    /// (<see cref="DependencyInjection.HostDomainRegistration"/>).
    /// </summary>
    public string MarketingBaseDomain { get; set; } = "wasla.local";

    /// <summary>
    /// The central application domain (<c>app.wasla.tr</c>; Development <c>app.wasla.local</c>, WAS-66). The domain
    /// itself is the application entry; tenant addresses are exactly <c>{slug}.{ApplicationBaseDomain}</c>. Same
    /// startup policy as <see cref="MarketingBaseDomain"/>.
    /// </summary>
    public string ApplicationBaseDomain { get; set; } = "app.wasla.local";

    /// <summary>
    /// The domain restaurants' order pages are under (<c>wasla.tr</c>; Development <c>wasla.local</c>, WAS-429): a page is at
    /// <c>{slug}.{OrderPageBaseDomain}</c>. Empty (the default) leaves every page on its panel's address, <c>/order</c>. Set
    /// it only once DNS, the certificate and the proxy answer for those names, and do not take it back once restaurants
    /// have printed such an address.
    /// </summary>
    public string? OrderPageBaseDomain { get; set; }

    /// <summary>trusted or sql:username:password</summary>
    public string SqlAuth { get; set; } = "trusted";

    public int TrialDays { get; set; } = 14;

    /// <summary>How long a pending registration remains valid before expiry.</summary>
    public int PendingRegistrationExpiryDays { get; set; } = 7;

    /// <summary>
    /// How many active registrations (Draft, AwaitingPayment or PaymentSucceeded, not expired) one owner email may have.
    /// A further signup with that email is refused until one is completed, cancelled or expires. Values below 1 count as 1.
    /// </summary>
    public int MaxActivePendingRegistrationsPerOwnerEmail { get; set; } = 3;

    /// <summary>
    /// Whether the marketing host offers public signup (WAS-76). When false, <c>/signup</c> says that online registration
    /// is not open yet and creates no registration, while existing registrations keep their status and checkout pages.
    /// Deployments set it to false until a payment provider can complete a signup.
    /// </summary>
    public bool PublicSignupEnabled { get; set; } = true;

    /// <summary>The role of a request's host in Wasla.Web, which serves every role, the order pages included.</summary>
    /// <param name="allowLocalHosts">True only in Development (<see cref="WaslaHostClassifier"/>).</param>
    public WaslaHost ClassifyHost(string? host, bool allowLocalHosts) =>
        WaslaHostClassifier.Classify(host, MarketingBaseDomain, ApplicationBaseDomain, allowLocalHosts, OrderPageBaseDomain);

    /// <summary>Where the order page of the restaurant with this panel address is.</summary>
    public OwnChannelOrderPage OrderPageOf(string primaryDomain) =>
        OwnChannelOrderPage.Of(primaryDomain, MarketingBaseDomain, ApplicationBaseDomain, OrderPageBaseDomain);
}

/// <summary>
/// Refuses to start with host domains that would make the marketing, application and tenant hosts overlap (WAS-66).
/// </summary>
public sealed class TenantOnboardingOptionsValidator : IValidateOptions<TenantOnboardingOptions>
{
    public ValidateOptionsResult Validate(string? name, TenantOnboardingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var failures = new List<string>();
        var marketing = ValidateDomain(nameof(TenantOnboardingOptions.MarketingBaseDomain), options.MarketingBaseDomain, failures);
        var application = ValidateDomain(nameof(TenantOnboardingOptions.ApplicationBaseDomain), options.ApplicationBaseDomain, failures);

        if (marketing is not null && application is not null)
        {
            if (application == marketing || application == "www." + marketing)
                failures.Add($"{TenantOnboardingOptions.SectionName}:ApplicationBaseDomain must differ from the marketing host and its www. host.");
            if (marketing.EndsWith("." + application, StringComparison.Ordinal))
                failures.Add($"{TenantOnboardingOptions.SectionName}:MarketingBaseDomain must not be a host under ApplicationBaseDomain.");
        }

        if (!string.IsNullOrWhiteSpace(options.OrderPageBaseDomain))
        {
            var orderPages = ValidateDomain(nameof(TenantOnboardingOptions.OrderPageBaseDomain), options.OrderPageBaseDomain, failures);
            if (orderPages is not null && orderPages == application)
                failures.Add($"{TenantOnboardingOptions.SectionName}:OrderPageBaseDomain must differ from ApplicationBaseDomain, which the panels are under.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    /// <summary>The normalized domain, or null after adding a failure: a DNS name with at least two labels, no scheme, port or path.</summary>
    private static string? ValidateDomain(string key, string? value, List<string> failures)
    {
        var domain = WaslaHostClassifier.NormalizeDomain(value);
        if (domain.Length == 0
            || !domain.Contains('.')
            || Uri.CheckHostName(domain) != UriHostNameType.Dns
            || domain.Contains(".."))
        {
            failures.Add($"{TenantOnboardingOptions.SectionName}:{key} must be a host name such as example.com, without a scheme, port or path.");
            return null;
        }

        return domain;
    }
}
