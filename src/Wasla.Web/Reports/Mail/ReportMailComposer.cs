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
/// Writes a report for an email (WAS-215) with the report page's formats and the export's own file writers, in the reader's
/// email language. It runs outside a request, so it sets that language for its own work and puts the thread's back. It
/// calculates no figure, only each platform's share of the order value for its bar.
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
                hasOrders ? Figures(report) : null,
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

    private ReportMailFigures Figures(OrderReport report)
    {
        var f = report.Summary;
        return new ReportMailFigures(
            ReportFormat.Money(f.OrderValue),
            ReportFormat.Count(f.OrderCount),
            ReportFormat.Count(f.CompletedOrderCount),
            ReportFormat.Count(f.CancelledOrderCount),
            ReportFormat.Percent(f.CancellationRate),
            ReportFormat.Money(f.CompletedOrderValue),
            ReportFormat.Money(f.AverageCompletedOrderValue),
            report.Platforms.Count > 1 ? report.Platforms.Select(p => Platform(p, f.OrderValue)).ToList() : []);
    }

    private ReportMailPlatform Platform(OrderReportPlatformRow row, decimal total) => new(
        row.Platform,
        L(ReportFormat.PlatformKey(row.Platform)),
        string.Format(CultureInfo.CurrentCulture, L("Reports.Mail.PlatformOrders"), ReportFormat.Count(row.Figures.OrderCount)),
        ReportFormat.Money(row.Figures.OrderValue),
        SharePercent(row.Figures.OrderValue, total));

    private static int SharePercent(decimal part, decimal total) => (ReportPresenter.Share(part, total) ?? 0m) switch
    {
        <= 0m => 0,
        >= 1m => 100,
        var share => Math.Clamp((int)Math.Round(share * 100m), 1, 99)
    };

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

    private string L(string key) => localizer[key].Value;
}
