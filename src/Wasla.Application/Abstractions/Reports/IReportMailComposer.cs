using Wasla.Application.Abstractions.Email;
using Wasla.Domain.Enums;

namespace Wasla.Application.Abstractions.Reports;

/// <summary>
/// Writes one report for an email (WAS-215) in the reader's language: the summary with the report page's own labels and
/// formats, and the export's own PDF or Excel file. Implemented by Wasla.Web, which owns both.
/// </summary>
public interface IReportMailComposer
{
    ReportMailContent Compose(OrderReport report, string restaurantName, string tenantHost, EmailLanguage language, ReportMailFormat format);
}

/// <param name="Period">The report's days as the page writes them.</param>
/// <param name="Figures">Label and value, in reading order. Empty for a period without orders.</param>
/// <param name="File">Null for a period without orders: the email itself says so.</param>
/// <param name="ReportUrl">The same report on the restaurant's own host.</param>
/// <param name="SettingsUrl">Where the reader changes or stops these emails.</param>
public sealed record ReportMailContent(
    string RestaurantName,
    string Period,
    IReadOnlyList<ReportMailFigure> Figures,
    EmailAttachment? File,
    string ReportUrl,
    string SettingsUrl);

public sealed record ReportMailFigure(string Label, string Value);
