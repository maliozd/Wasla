using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wasla.Infrastructure.Services;

namespace Wasla.Cli;

/// <summary>
/// <c>adopt-yemeksepeti-connection</c> (WAS-328): moves a Yemeksepeti connection made before the link-or-code setup (the
/// test tenant's, Remote ID <c>wasla-test-hb-54</c>) to a setup in CentralDb and clears the connection's stored
/// credentials. Without <c>--apply</c> it prints the plan and writes nothing. It prints no credential. Exit code 0 done
/// (or planned), 2 refused (nothing written), 1 any other failure.
/// </summary>
internal static class CliYemeksepetiCommands
{
    public static async Task<int> AdoptAsync(IHost host, string slug, string? restaurant, bool apply, CancellationToken ct)
    {
        try
        {
            await using var scope = host.Services.CreateAsyncScope();
            var adoption = scope.ServiceProvider.GetRequiredService<YemeksepetiConnectionAdoption>();
            var result = await adoption.AdoptAsync(slug, restaurant, apply, ct).ConfigureAwait(false);
            if (result.Plan is not { } plan)
            {
                Console.Error.WriteLine(result.Error);
                return 2;
            }

            Console.WriteLine(result.Applied ? "Yemeksepeti connection moved to the setup model." : "Plan (nothing written; add --apply to run it):");
            Console.WriteLine($"  Tenant:            {plan.TenantSlug} ({plan.TenantId})");
            Console.WriteLine($"  Remote ID:         {plan.RemoteId}");
            Console.WriteLine($"  Yemeksepeti code:  {plan.VendorCode}");
            Console.WriteLine($"  Setup:             {(plan.AlreadyAdopted ? "exists already" : "created")}, {plan.Status}");
            Console.WriteLine($"  Stored orders:     {plan.StoredOrders}{(plan.FirstOrderAtUtc is { } first ? $", first {first:yyyy-MM-dd HH:mm} UTC" : string.Empty)}");
            Console.WriteLine($"  Stored credentials:{(plan.ClearsStoredCredentials ? " cleared" : " none")}");
            return 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.Error.WriteLine($"The Yemeksepeti connection could not be moved: {ex.GetType().Name}.");
            return 1;
        }
    }
}
