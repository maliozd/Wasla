using Wasla.Domain.Enums;

namespace Wasla.Application.Abstractions.Reports;

/// <summary>A user's own report emails (WAS-215): the choice, and what became of the last one. See docs/orders/reporting.md.</summary>
public interface IReportMailSettingsService
{
    /// <summary>Null when the user is gone, switched off or may not see reports.</summary>
    Task<ReportMailSettings?> GetAsync(Guid tenantId, Guid userId, CancellationToken ct);

    /// <summary>Saves the choice of the signed-in user. False when the user may not get report emails; nothing is saved then.</summary>
    Task<bool> SaveAsync(Guid tenantId, Guid userId, bool enabled, ReportMailFrequency frequency, ReportMailFormat format, CancellationToken ct);
}

/// <param name="Email">The account's address, the only one the emails go to.</param>
/// <param name="Language">The account's email language, else Turkish (WAS-300).</param>
/// <param name="NextDueAtUtc">When the next email is due; null while they are off.</param>
/// <param name="CanSend">False when this installation sends no email (<c>Email:Provider</c> is not <c>Smtp</c>).</param>
/// <param name="Last">The latest email that was due, whatever became of it.</param>
public sealed record ReportMailSettings(
    bool IsEnabled,
    ReportMailFrequency Frequency,
    ReportMailFormat Format,
    string Email,
    EmailLanguage Language,
    DateTime? NextDueAtUtc,
    bool CanSend,
    ReportMailRecord? Last);

public sealed record ReportMailRecord(ReportMailStatus Status, DateOnly PeriodStart, DateOnly PeriodEnd, DateTime DueAtUtc, DateTime? SentAtUtc);
