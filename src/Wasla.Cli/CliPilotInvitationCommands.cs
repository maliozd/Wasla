using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Onboarding.PilotInvitations;
using Wasla.Infrastructure.DependencyInjection;
using Wasla.Infrastructure.Options;

namespace Wasla.Cli;

/// <summary>
/// <c>create-pilot-invitation</c> and <c>renew-pilot-invitation</c>: a single-use, time-limited invitation for one free
/// pilot restaurant. Creating it records the restaurant's fixed panel address and prefilled details as a pilot
/// registration (no tenant, no database yet) and prints the link once; <c>provision-signup-request</c> then prepares
/// the tenant without an owner account. The invited owner completes the signup form, which activates the owner account
/// and signs in. Exit code 0 done, 2 refused (nothing written), 1 any other failure.
/// </summary>
internal static class CliPilotInvitationCommands
{
    public static async Task<int> CreateAsync(IHost host, PilotInvitationRequest request, CancellationToken ct)
    {
        if (DomainRefusal(host) is { } refusal)
        {
            Console.Error.WriteLine(refusal);
            return 2;
        }

        try
        {
            await using var scope = host.Services.CreateAsyncScope();
            var service = scope.ServiceProvider.GetRequiredService<IPilotInvitationService>();
            var result = await service.CreateAsync(request, ct).ConfigureAwait(false);
            if (!result.Succeeded)
            {
                Console.Error.WriteLine(result.Message);
                return 2;
            }

            PrintIssued(host, result, created: true);
            return 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.Error.WriteLine($"The pilot invitation could not be created: {ex.GetType().Name}.");
            return 1;
        }
    }

    public static async Task<int> RenewAsync(IHost host, Guid registrationId, int validDays, CancellationToken ct)
    {
        if (DomainRefusal(host) is { } refusal)
        {
            Console.Error.WriteLine(refusal);
            return 2;
        }

        try
        {
            await using var scope = host.Services.CreateAsyncScope();
            var service = scope.ServiceProvider.GetRequiredService<IPilotInvitationService>();
            var result = await service.RenewAsync(registrationId, TimeSpan.FromDays(validDays), ct).ConfigureAwait(false);
            if (!result.Succeeded)
            {
                Console.Error.WriteLine(result.Message);
                return 2;
            }

            PrintIssued(host, result, created: false);
            return 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.Error.WriteLine($"The pilot invitation could not be renewed: {ex.GetType().Name}.");
            return 1;
        }
    }

    /// <summary>
    /// The link names the marketing host and the registration the tenant host. Outside Development both must be real
    /// domains, so a missing configuration cannot produce a <c>.local</c> address for a production restaurant.
    /// </summary>
    private static string? DomainRefusal(IHost host)
    {
        var environment = host.Services.GetRequiredService<IHostEnvironment>();
        var options = host.Services.GetRequiredService<IOptions<TenantOnboardingOptions>>().Value;
        if (environment.IsDevelopment())
            return null;

        foreach (var (key, value) in new[]
                 {
                     (nameof(TenantOnboardingOptions.MarketingBaseDomain), options.MarketingBaseDomain),
                     (nameof(TenantOnboardingOptions.ApplicationBaseDomain), options.ApplicationBaseDomain)
                 })
        {
            if (string.IsNullOrWhiteSpace(value) || HostDomainRegistration.IsDevelopmentOnly(value))
                return $"{TenantOnboardingOptions.SectionName}:{key} is not set to a real domain; nothing was created.";
        }

        return null;
    }

    private static void PrintIssued(IHost host, PilotInvitationCreateResult result, bool created)
    {
        var options = host.Services.GetRequiredService<IOptions<TenantOnboardingOptions>>().Value;
        var environment = host.Services.GetRequiredService<IHostEnvironment>();
        var scheme = environment.IsDevelopment() ? "http" : "https";
        // The token is a query value, never part of the path: request logs and their scopes carry the path only.
        var link = $"{scheme}://{options.MarketingBaseDomain.Trim()}/signup/invite?token={Uri.EscapeDataString(result.Token!)}";

        Console.WriteLine(created ? "Pilot invitation created." : "Pilot invitation renewed; the previous link no longer works.");
        Console.WriteLine($"  RegistrationId: {result.RegistrationId}");
        Console.WriteLine($"  Panel address:  {result.PrimaryDomain}");
        Console.WriteLine($"  Valid until:    {result.ExpiresAtUtc:yyyy-MM-dd HH:mm} UTC");
        Console.WriteLine();
        Console.WriteLine("Invitation link (shown only now; store it safely and share it only after the panel is prepared):");
        Console.WriteLine($"  {link}");
        if (created)
        {
            Console.WriteLine();
            Console.WriteLine("Next: prepare the panel (database, tenant, certificate) with");
            Console.WriteLine($"  provision-signup-request --registration-id {result.RegistrationId}");
        }
    }
}
