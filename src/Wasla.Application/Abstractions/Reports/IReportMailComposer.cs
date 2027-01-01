using Wasla.Application.Abstractions.Email;
using Wasla.Domain.Enums;

namespace Wasla.Application.Abstractions.Reports;

/// <summary>
/// Writes one report for an email (WAS-215) in the reader's language: the summary in the report page's own formats, and the
/// export's own PDF or Excel file. The email's templates hold the labels. Implemented by Wasla.Web, which owns both.
/// </summary>
public interface IReportMailComposer
{
    ReportMailContent Compose(OrderReport report, string restaurantName, string tenantHost, EmailLanguage language, ReportMailFormat format);
}

/// <param name="Period">The report's days as the page writes them.</param>
/// <param name="Figures">Null for a period without orders.</param>
/// <param name="File">Null for a period without orders: the email itself says so.</param>
/// <param name="ReportUrl">The same report on the restaurant's own host.</param>
/// <param name="SettingsUrl">Where the reader changes or stops these emails.</param>
public sealed record ReportMailContent(
    string RestaurantName,
    string Period,
    ReportMailFigures? Figures,
    EmailAttachment? File,
    string ReportUrl,
    string SettingsUrl);

/// <summary>The period's summary, each value as the report page writes it.</summary>
/// <param name="OrderValue">The value of every order, cancelled ones included.</param>
/// <param name="CompletedAverage">A dash while no order was delivered.</param>
/// <param name="Platforms">Empty unless several platforms had orders.</param>
public sealed record ReportMailFigures(
    string OrderValue,
    string OrderCount,
    string DeliveredCount,
    string CancelledCount,
    string CancellationRate,
    string CompletedValue,
    string CompletedAverage,
    IReadOnlyList<ReportMailPlatform> Platforms);

/// <param name="Orders">The number of orders in words, such as "78 orders".</param>
/// <param name="SharePercent">The platform's part of <see cref="ReportMailFigures.OrderValue"/>: 0 only for nothing, 100 only for all of it.</param>
public sealed record ReportMailPlatform(FoodPlatform Platform, string Name, string Orders, string OrderValue, int SharePercent);
