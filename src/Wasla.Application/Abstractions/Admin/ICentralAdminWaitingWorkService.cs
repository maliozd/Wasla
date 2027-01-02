namespace Wasla.Application.Abstractions.Admin;

/// <summary>
/// What waits for the Wasla team in Central Admin: how many of each, and since when the longest-waiting one waits.
/// CentralDb only. The menu shows the counts on every Admin page and the overview lists them; within one request they
/// are read once.
/// </summary>
public interface ICentralAdminWaitingWorkService
{
    Task<CentralAdminWaitingWork> GetAsync(CancellationToken ct);
}

/// <param name="OldestSinceUtc">Since when the longest-waiting one waits, or null when nothing waits or no time is recorded.</param>
public sealed record WaitingWorkItem(int Count, DateTime? OldestSinceUtc)
{
    public static WaitingWorkItem None { get; } = new(0, null);
}

/// <param name="Registrations">Paid registrations without a tenant yet, as the overview's attention list shows them.</param>
/// <param name="YemeksepetiSetups">Setups whose next step is the operator's (<c>YemeksepetiLinkRules.WaitsForOperator</c>).</param>
/// <param name="StoreChanges">Open store change requests.</param>
/// <param name="OwnChannelRequests">Open requests for the own order channel (WAS-410).</param>
/// <param name="ContactNotifications">
/// Contact messages whose e-mail notification needs attention (<c>ContactNotificationRetry</c>). A message has no read or
/// answered state, so this is the only part of the contact messages that is known to wait.
/// </param>
public sealed record CentralAdminWaitingWork(
    WaitingWorkItem Registrations,
    WaitingWorkItem YemeksepetiSetups,
    WaitingWorkItem StoreChanges,
    WaitingWorkItem OwnChannelRequests,
    WaitingWorkItem ContactNotifications);
