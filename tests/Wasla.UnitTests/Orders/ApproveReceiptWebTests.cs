using System.Data.Common;
using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.UnitTests.Web;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// The automatic receipt after an operator approves an order over HTTP: the real Approve endpoint and print services in
/// Mock provider mode over SQLite. A browser that goes away while the approval is being saved (page closed or reloaded)
/// loses neither the approval nor its receipt.
/// </summary>
public sealed class ApproveReceiptWebTests : IAsyncLifetime
{
    private static readonly Guid OrderId = TenantVisualWebHost.DetailOrderId;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private TenantVisualWebHost _host = null!;

    public async ValueTask InitializeAsync() => _host = await TenantVisualWebHost.StartAsync();

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ARequestCancelledAfterTheApproval_StillCreatesExactlyOneReceipt()
    {
        using var client = await SignedInClientAsync();
        using var approve = await ApproveRequestAsync(client);
        var gone = new ClientGoneAfterTheApproval(_host.Services.GetRequiredService<IHttpContextAccessor>());
        _host.InterceptTenantDatabase(gone);

        using var page = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var answer = client.SendAsync(approve, page.Token);
        await gone.Approved.WaitAsync(Patience, Ct);
        await page.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => answer);
        await gone.RequestEnded.WaitAsync(Patience, Ct);

        await AssertApprovedAsync(receipts: 1);
    }

    [Fact]
    public async Task AnAnsweredApproval_CreatesExactlyOneReceipt()
    {
        using var client = await SignedInClientAsync();
        using var approve = await ApproveRequestAsync(client);

        using var answer = await client.SendAsync(approve, Ct);

        Assert.True(answer.StatusCode == HttpStatusCode.OK, $"HTTP {(int)answer.StatusCode}; {_host.ServerErrors}");
        await AssertApprovedAsync(receipts: 1);
    }

    [Fact]
    public async Task WithAutomaticReceiptsOff_AnApprovalCreatesNoReceipt()
    {
        await using (var db = await TenantDbAsync())
            await db.Set<TenantOperationalSettings>().ExecuteUpdateAsync(s => s.SetProperty(x => x.AutoPrintReceiptOnAutoApprove, false), Ct);
        using var client = await SignedInClientAsync();
        using var approve = await ApproveRequestAsync(client);

        using var answer = await client.SendAsync(approve, Ct);

        Assert.True(answer.StatusCode == HttpStatusCode.OK, $"HTTP {(int)answer.StatusCode}; {_host.ServerErrors}");
        await AssertApprovedAsync(receipts: 0);
    }

    private async Task AssertApprovedAsync(int receipts)
    {
        await using var db = await TenantDbAsync();
        Assert.Equal(OrderStatus.Preparing, await db.Orders.Where(o => o.Id == OrderId).Select(o => o.InternalStatus).SingleAsync(Ct));
        var jobs = await db.PrintJobs.AsNoTracking().Where(j => j.OrderId == OrderId).Select(j => j.Status).ToListAsync(Ct);
        Assert.Equal(Enumerable.Repeat(PrintJobStatus.Pending, receipts), jobs);
    }

    private Task<TenantDbContext> TenantDbAsync() =>
        _host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, Ct);

    private async Task<HttpClient> SignedInClientAsync()
    {
        var client = new HttpClient(new HttpClientHandler { CookieContainer = new CookieContainer(), UseCookies = true }) { BaseAddress = _host.BaseAddress };
        (await client.GetAsync(TenantVisualWebHost.SignInPath, Ct)).EnsureSuccessStatusCode();
        return client;
    }

    /// <summary>The request the page sends, with the antiforgery token of a page rendered for the same session.</summary>
    private static async Task<HttpRequestMessage> ApproveRequestAsync(HttpClient client)
    {
        var page = await client.GetStringAsync("/orders", Ct);
        var token = Regex.Match(page, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"");
        Assert.True(token.Success, "The Orders page has no antiforgery token.");
        var request = new HttpRequestMessage(HttpMethod.Post, $"/orders/{OrderId}/approve");
        request.Headers.Add("RequestVerificationToken", token.Groups[1].Value);
        request.Headers.Add("X-Requested-With", "XMLHttpRequest");
        return request;
    }

    /// <summary>
    /// Holds the Approve request right after its first committed transaction, the one that stores the approval, until the
    /// server has seen its client disconnect, and tells when the request has ended.
    /// </summary>
    private sealed class ClientGoneAfterTheApproval(IHttpContextAccessor requests) : DbTransactionInterceptor
    {
        private readonly TaskCompletionSource _approved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _used;

        public Task Approved => _approved.Task;
        public Task RequestEnded => _ended.Task;

        public override async Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (requests.HttpContext is not { } http || !http.Request.Path.Value!.EndsWith("/approve", StringComparison.Ordinal)
                || Interlocked.Exchange(ref _used, 1) != 0)
                return;

            http.Response.OnCompleted(() => { _ended.TrySetResult(); return Task.CompletedTask; });
            var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var _ = http.RequestAborted.Register(() => disconnected.TrySetResult());
            _approved.TrySetResult();
            await disconnected.Task;
        }
    }
}
