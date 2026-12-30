using System.Net;
using System.Text;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Email;
using Wasla.Application.Abstractions.Reports;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Email;
using Wasla.Infrastructure.Options;

namespace Wasla.Infrastructure.ReportMail;

/// <summary>
/// The report email (WAS-215), in the reader's email language (WAS-300) and from the information sender. A period without
/// orders uses its own template, which says so and has no file.
/// </summary>
public sealed class ReportMailEmailFactory(EmailTemplateRenderer renderer, IOptions<EmailOptions> options)
{
    public EmailMessage Build(string toEmail, string toName, ReportMailContent content, EmailLanguage language)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toEmail);
        ArgumentNullException.ThrowIfNull(content);

        var code = EmailLanguages.Code(language);
        var template = content.File is null ? "ReportNoOrders" : "Report";
        var profile = EmailSenderSelection.ProfileFor(EmailPurpose.Information, language);
        var tokens = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["FullName"] = toName.Trim(),
            ["RestaurantName"] = content.RestaurantName,
            ["Period"] = content.Period,
            ["ReportUrl"] = content.ReportUrl,
            ["SettingsUrl"] = content.SettingsUrl,
            ["FromName"] = EmailSenders.Resolve(options.Value, profile).FromName
        };

        return new EmailMessage
        {
            ToEmail = toEmail.Trim(),
            ToName = toName.Trim(),
            Subject = Subject(language, content.Period),
            HtmlBody = renderer.Render($"{template}.{code}.html", tokens, htmlEncodeValues: true).Replace("{{FigureRows}}", HtmlRows(content.Figures, language), StringComparison.Ordinal),
            TextBody = renderer.Render($"{template}.{code}.txt", tokens, htmlEncodeValues: false).Replace("{{FigureRows}}", TextRows(content.Figures), StringComparison.Ordinal),
            SenderProfile = profile,
            Attachments = content.File is { } file ? [file] : []
        };
    }

    private static string Subject(EmailLanguage language, string period) => language switch
    {
        EmailLanguage.English => $"Your Wasla order report: {period}",
        EmailLanguage.Arabic => $"تقرير طلباتك في Wasla: {period}",
        _ => $"Wasla sipariş raporunuz: {period}"
    };

    private static string HtmlRows(IReadOnlyList<ReportMailFigure> figures, EmailLanguage language)
    {
        var end = language == EmailLanguage.Arabic ? "left" : "right";
        var rows = new StringBuilder();
        foreach (var figure in figures)
        {
            rows.Append("<tr><td style=\"padding:9px 0; border-bottom:1px solid #E8DED2; font-size:14px; line-height:20px; color:#5F5F5F;\">")
                .Append(WebUtility.HtmlEncode(figure.Label))
                .Append("</td><td align=\"").Append(end).Append("\" style=\"padding:9px 0; border-bottom:1px solid #E8DED2; font-size:15px; line-height:20px; font-weight:700; color:#1F1F1F; white-space:nowrap;\"><span dir=\"auto\">")
                .Append(WebUtility.HtmlEncode(figure.Value))
                .Append("</span></td></tr>");
        }

        return rows.ToString();
    }

    private static string TextRows(IReadOnlyList<ReportMailFigure> figures) =>
        string.Join(Environment.NewLine, figures.Select(f => $"{f.Label}: {f.Value}"));
}
