using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wasla.Application.Orders;
using Wasla.Infrastructure.CustomerData;

namespace Wasla.Cli;

/// <summary>
/// <c>count-order-customer-data</c> (WAS-369): what the nightly removal would remove, per tenant, without changing
/// anything. It has no option that removes; that is Wasla.Worker's alone. Prints slugs and counts, never an order or its
/// customer. Exit code 0 when every tenant was counted, 1 when one or more could not be.
/// </summary>
internal static class CliOrderCustomerDataCommands
{
    public static async Task<int> CountAsync(IHost host, CancellationToken ct)
    {
        IReadOnlyList<OrderCustomerDataTenant<OrderCustomerDataDue>> tenants;
        try
        {
            await using var scope = host.Services.CreateAsyncScope();
            tenants = await scope.ServiceProvider.GetRequiredService<OrderCustomerDataRun>().CountAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.Error.WriteLine($"The orders could not be counted. {ex.GetType().Name}");
            return 1;
        }

        Console.WriteLine(
            $"Order customer data due for removal: {OrderCustomerDataRetention.PeriodDays} days after the order ended. Counted only, nothing was changed.");
        foreach (var tenant in tenants)
        {
            var name = tenant.IsActive ? tenant.Slug : $"{tenant.Slug} (inactive)";
            if (tenant.Result is { } due)
                Console.WriteLine($"{name}: orders={due.Orders} receipts={due.Receipts} notices={due.Notices} never-ended-orders={due.OpenOrders}");
            else
                Console.Error.WriteLine($"{name}: NOT COUNTED: {tenant.Problem}");
        }

        var counted = tenants.Select(t => t.Result).OfType<OrderCustomerDataDue>().ToList();
        Console.WriteLine(
            $"Total of {counted.Count} tenant(s): orders={counted.Sum(d => d.Orders)} receipts={counted.Sum(d => d.Receipts)} " +
            $"notices={counted.Sum(d => d.Notices)} never-ended-orders={counted.Sum(d => d.OpenOrders)}");
        if (counted.Sum(d => d.OpenOrders) > 0)
            Console.WriteLine("Orders that never ended keep their customer data; the removal does not touch them.");

        return counted.Count == tenants.Count ? 0 : 1;
    }
}
