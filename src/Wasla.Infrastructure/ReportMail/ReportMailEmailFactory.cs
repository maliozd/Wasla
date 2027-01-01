using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Email;
using Wasla.Application.Abstractions.Reports;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Email;
using Wasla.Infrastructure.Options;

namespace Wasla.Infrastructure.ReportMail;

/// <summary>
/// The report email (WAS-215), in the reader's email language (WAS-300) and from the information sender. A period without
/// orders uses its own template, which says so and has no file. The figures are the composer's; the templates hold the labels.
/// </summary>
public sealed partial class ReportMailEmailFactory(EmailTemplateRenderer renderer, IOptions<EmailOptions> options)
{
    public EmailMessage Build(string toEmail, string toName, ReportMailContent content, EmailLanguage language)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toEmail);
        ArgumentNullException.ThrowIfNull(content);

        var code = EmailLanguages.Code(language);
        var profile = EmailSenderSelection.ProfileFor(EmailPurpose.Information, language);
        var tokens = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["FullName"] = toName.Trim(),
            ["RestaurantName"] = content.RestaurantName,
            ["Period"] = content.Period,
            ["PeriodUpper"] = content.Period.ToUpper(CultureInfo.GetCultureInfo(code)),
            ["ReportUrl"] = content.ReportUrl,
            ["SettingsUrl"] = content.SettingsUrl,
            ["FromName"] = EmailSenders.Resolve(options.Value, profile).FromName
        };

        var template = "ReportNoOrders";
        IReadOnlyList<ReportMailPlatform> platforms = [];
        if (content is { Figures: { } figures, File: { } file })
        {
            template = "Report";
            platforms = figures.Platforms;
            tokens["OrderValue"] = figures.OrderValue;
            tokens["OrderCount"] = figures.OrderCount;
            tokens["DeliveredCount"] = figures.DeliveredCount;
            tokens["CancelledCount"] = figures.CancelledCount;
            tokens["CancelledRate"] = figures.CancellationRate;
            tokens["CompletedValue"] = figures.CompletedValue;
            tokens["CompletedAverage"] = figures.CompletedAverage;
            tokens["FileName"] = file.FileName;
        }

        return new EmailMessage
        {
            ToEmail = toEmail.Trim(),
            ToName = toName.Trim(),
            Subject = Subject(language, content.Period),
            HtmlBody = WithPlatforms(renderer.Render($"{template}.{code}.html", tokens, htmlEncodeValues: true), platforms, p => HtmlRow(p, language)),
            TextBody = WithPlatforms(renderer.Render($"{template}.{code}.txt", tokens, htmlEncodeValues: false), platforms, p => TextRow(p, language)),
            SenderProfile = profile,
            Attachments = content.File is { } attachment ? [attachment] : []
        };
    }

    private static string Subject(EmailLanguage language, string period) => language switch
    {
        EmailLanguage.English => $"Your Wasla order report: {period}",
        EmailLanguage.Arabic => $"تقرير طلباتك في Wasla: {period}",
        _ => $"Wasla sipariş raporunuz: {period}"
    };

    /// <summary>
    /// Fills the part of the template between <c>{{#Platforms}}</c> and <c>{{/Platforms}}</c>, or takes it out when there
    /// is nothing to compare. Each marker has its own line.
    /// </summary>
    private static string WithPlatforms(string body, IReadOnlyList<ReportMailPlatform> platforms, Func<ReportMailPlatform, string> row) =>
        PlatformsPart().Replace(body, part => platforms.Count == 0
            ? string.Empty
            : part.Groups[1].Value.Replace("{{PlatformRows}}", string.Join(Environment.NewLine, platforms.Select(row)), StringComparison.Ordinal));

    [GeneratedRegex(@"^[ \t]*\{\{#Platforms\}\}\r?\n(.*?)^[ \t]*\{\{/Platforms\}\}\r?\n", RegexOptions.Multiline | RegexOptions.Singleline)]
    private static partial Regex PlatformsPart();

    /// <summary>In Arabic the amount stands in a left-to-right isolate, as in the template.</summary>
    private static string TextRow(ReportMailPlatform platform, EmailLanguage language) => language == EmailLanguage.Arabic
        ? $"{platform.Name}: {platform.Orders}، \u2066{platform.OrderValue}\u2069"
        : $"{platform.Name}: {platform.Orders}, {platform.OrderValue}";

    /// <summary>
    /// The platform's name, orders and order value above a bar of its share. The bar is two table cells with their own
    /// colours, so it shows with pictures blocked and in Outlook; in Arabic it grows from the right.
    /// </summary>
    private static string HtmlRow(ReportMailPlatform platform, EmailLanguage language)
    {
        var rtl = language == EmailLanguage.Arabic;
        var (start, end, direction) = rtl ? ("right", "left", " dir=\"rtl\"") : ("left", "right", string.Empty);
        var (namePadding, startCorners, endCorners) = rtl
            ? ("14px 0 6px 8px", "0 5px 5px 0", "5px 0 0 5px")
            : ("14px 8px 6px 0", "5px 0 0 5px", "0 5px 5px 0");
        var color = platform.Platform switch
        {
            FoodPlatform.Yemeksepeti => "#E0115F",
            FoodPlatform.OwnChannel => "#2F6FB0",
            _ => "#06A85A"
        };
        var (filled, rest) = platform.SharePercent switch
        {
            <= 0 => (string.Empty, Bar(" class=\"w-track\"", string.Empty, "#EFE9DF", "5px")),
            >= 100 => (Bar(string.Empty, string.Empty, color, "5px"), string.Empty),
            var share => (Bar(string.Empty, $"{share}%", color, startCorners), Bar(" class=\"w-track\"", string.Empty, "#EFE9DF", endCorners))
        };

        return $"""
                        <tr>
                          <td class="w-text" valign="bottom" align="{start}" style="padding:{namePadding}; text-align:{start}; font-size:16px; line-height:24px; font-weight:600; color:#28231F;">{WebUtility.HtmlEncode(platform.Name)}</td>
                          <td class="w-text s-break" valign="bottom" align="{end}" style="padding:14px 0 6px 0; text-align:{end}; font-size:16px; line-height:24px; color:#28231F; white-space:nowrap;"><span class="w-quiet" style="color:#665F58; white-space:nowrap;">{WebUtility.HtmlEncode(platform.Orders)}</span>&nbsp; <span class="w-auto" dir="ltr" style="font-weight:700; white-space:nowrap;">{WebUtility.HtmlEncode(platform.OrderValue)}</span></td>
                        </tr>
                        <tr>
                          <td colspan="2" style="padding:0;"><table role="presentation"{direction} width="100%" cellspacing="0" cellpadding="0" border="0" style="width:100%;"><tr>{filled}{rest}</tr></table></td>
                        </tr>
            """;

        static string Bar(string cssClass, string width, string color, string corners) =>
            $"<td{cssClass}{(width.Length == 0 ? "" : $" width=\"{width}\"")} height=\"10\" bgcolor=\"{color}\" style=\"{(width.Length == 0 ? "" : $"width:{width}; ")}height:10px; background-color:{color}; border-radius:{corners}; font-size:0; line-height:0;\">&nbsp;</td>";
    }
}
