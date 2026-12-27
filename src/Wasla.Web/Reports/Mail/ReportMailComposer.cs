using System.Globalization;
using Microsoft.Extensions.Localization;
using Wasla.Application.Abstractions.Email;
using Wasla.Application.Abstractions.Reports;
using Wasla.Application.Orders;
using Wasla.Application.Reports;
using Wasla.Domain.Enums;
using Wasla.Web.Localization;
using Wasla.Web.Models.Reports;
using Wasla.Web.Reports.Export;
using Wasla.Web.Routing;

namespace Wasla.Web.Reports.Mail;

/// <summary>
/// Writes a report for an email (WAS-215) with the report page's labels and formats and the export's own file writers, in
/// the reader's email language. It runs outside a request, so it sets that language for its own work and puts the thread's
/// back. It calculates no figure.
/// </summary>
public sealed class ReportMailComposer(IStringLocalizer<SharedResource> localizer) : IReportMailComposer
{
    public const string SettingsPath = "/reports/schedule";

    public ReportMailContent Compose(OrderReport report, string restaurantName, string tenantHost, EmailLanguage language, ReportMailFormat format)
    {
        ArgumentNullException.ThrowIfNull(report);

        var (culture, uiCulture) = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureOf(language);
        try
        {
            var period = report.Filter.Period;
            var hasOrders = report.Summary.OrderCount > 0;
            return new ReportMailContent(
                ReportExportText.Clean(restaurantName),
                ReportFormat.Range(period.StartDate, period.EndDate),
                hasOrders ? Figures(report) : [],
                hasOrders ? File(report, restaurantName, format) : null,
                TenantWelcomeUrlBuilder.BuildMailUrl(tenantHost, PageUrl(period)),
                TenantWelcomeUrlBuilder.BuildMailUrl(tenantHost, SettingsPath));
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = uiCulture;
        }
    }

    private List<ReportMailFigure> Figures(OrderReport report)
    {
        var f = report.Summary;
        var figures = new List<ReportMailFigure>
        {
            new(L("Reports.TotalOrders"), ReportFormat.Count(f.OrderCount)),
            new(L("Reports.Outcome.Delivered"), ReportFormat.Count(f.CompletedOrderCount)),
            new(L("Reports.Outcome.Cancelled"), Text("Reports.Mail.CancelledValue", ReportFormat.Count(f.CancelledOrderCount), ReportFormat.Percent(f.CancellationRate))),
            new(L("Reports.CompletedValue"), ReportFormat.Money(f.CompletedOrderValue)),
            new(L("Reports.AverageCompletedValue"), ReportFormat.Money(f.AverageCompletedOrderValue))
        };
        if (report.Platforms.Count > 1)
        {
            figures.AddRange(report.Platforms.Select(p => new ReportMailFigure(
                L(ReportFormat.PlatformKey(p.Platform)),
                Text("Reports.Mail.PlatformValue", ReportFormat.Count(p.Figures.OrderCount), ReportFormat.Money(p.Figures.CompletedOrderValue)))));
        }

        return figures;
    }

    private EmailAttachment File(OrderReport report, string restaurantName, ReportMailFormat format)
    {
        var document = new ReportExportBuilder(localizer).Build(report, restaurantName);
        var exportFormat = format == ReportMailFormat.Xlsx ? ReportExportFormat.Xlsx : ReportExportFormat.Pdf;
        var content = exportFormat == ReportExportFormat.Xlsx ? ReportXlsxWriter.Write(document) : ReportPdfWriter.Write(document);
        return new EmailAttachment(ReportExportFormats.FileName(document, exportFormat), ReportExportFormats.ContentType(exportFormat), content);
    }

    private static string PageUrl(OrderReportPeriod period) =>
        FormattableString.Invariant($"{ReportPageQuery.PagePath}?preset=custom&startDate={OrdersReceivedAtQueryRange.FormatWebDate(period.StartDate)}&endDate={OrdersReceivedAtQueryRange.FormatWebDate(period.EndDate)}");

    /// <summary>The panel's culture of an email language, with the panel's Gregorian calendar.</summary>
    private static CultureInfo CultureOf(EmailLanguage language) =>
        SupportedCultures.AllCultureInfos.First(c => string.Equals(c.TwoLetterISOLanguageName, EmailLanguages.Code(language), StringComparison.Ordinal));

    private string Text(string key, params object[] values) => string.Format(CultureInfo.CurrentCulture, L(key), values);

    private string L(string key) => localizer[key].Value;
}
