using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Application.Abstractions.Orders;
using Wasla.Infrastructure.Persistence.Tenant;

namespace Wasla.UnitTests.Web;

/// <summary>
/// The receipts <see cref="TenantVisualWebHost"/> seeds must give the Live Screen's receipt warning (WAS-340) the same
/// reading for as long as a host lives. Browser test classes share one host for minutes: a receipt created with the host
/// turned into a waiting receipt one minute later, in the middle of <see cref="LiveScreenLargeSnapshotBrowserTests"/>, and
/// an unchanged snapshot added its marker. Print Bridge presence is left out on purpose: the host's Kitchen device was seen
/// 20 seconds before the host started, so the Live Screen reports it not seen once
/// <c>LiveScreenPrintRules.PrintBridgeUnseenAfter</c> has passed.
/// </summary>
public sealed class TenantVisualWebHostReceiptTests
{
    [Fact]
    public async Task TheSeededReceipts_ReadTheSame_ForTheWholeLifeOfAHost()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync();
        Dictionary<Guid, string> codes;
        await using (var db = await host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, ct))
            codes = await db.Orders.AsNoTracking().ToDictionaryAsync(o => o.Id, o => o.ExternalOrderId, ct);

        var started = DateTime.UtcNow;
        // Right away, past the waiting threshold, and an hour later: longer than any browser test class shares a host.
        foreach (var later in new[] { TimeSpan.Zero, TimeSpan.FromMinutes(2), TimeSpan.FromHours(1) })
        {
            await using var scope = host.Services.CreateAsyncScope();
            var reading = await scope.ServiceProvider.GetRequiredService<ILiveScreenPrintStatusReader>()
                .ReadAsync(TenantVisualWebHost.TenantId, codes.Keys.ToList(), started + later, ct);

            var problems = string.Join(", ", reading.OrderProblems
                .Select(problem => $"{codes[problem.Key]}={problem.Value}")
                .Order(StringComparer.Ordinal));
            Assert.Equal(
                $"{later}: waiting 1, stuck 0, failed 1; YS-10944=Failed, YS-48190=Waiting",
                $"{later}: waiting {reading.Status.WaitingReceipts}, stuck {reading.Status.StuckReceipts}, failed {reading.Status.FailedReceipts}; {problems}");
        }
    }
}
