using System.Net;
using System.Reflection;
using System.Text;
using Microsoft.Extensions.Options;
using Wasla.Application.Onboarding;
using Wasla.Infrastructure.Options;

namespace Wasla.Infrastructure.Email;

/// <summary>
/// Fills an email template. Besides the values of its caller, it gives every template <c>{{ImageBaseUrl}}</c>: the
/// public address of the email pictures on the application host, always https, without a query or anything about the
/// reader. The files are in Wasla.Web's <c>wwwroot/images/email</c>; an email read months later still asks for them, so a
/// file there is never changed, renamed or removed (docs/operations/email.md, Pictures).
/// </summary>
public sealed class EmailTemplateRenderer(IOptions<TenantOnboardingOptions>? onboarding = null)
{
    public const string ImagePath = "/images/email";

    private static readonly Assembly Assembly = typeof(EmailTemplateRenderer).Assembly;
    private const string ResourcePrefix = "Wasla.Infrastructure.Email.Templates.";

    private readonly string _imageBaseUrl =
        $"https://{WaslaHostClassifier.NormalizeDomain((onboarding?.Value ?? new TenantOnboardingOptions()).ApplicationBaseDomain)}{ImagePath}";

    public string Render(string templateFileName, IReadOnlyDictionary<string, string> tokens, bool htmlEncodeValues)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(templateFileName);

        var content = LoadTemplate(templateFileName).Replace("{{ImageBaseUrl}}", _imageBaseUrl, StringComparison.Ordinal);
        return ReplaceTokens(content, tokens, htmlEncodeValues);
    }

    private static string LoadTemplate(string templateFileName)
    {
        var resourceName = ResourcePrefix + templateFileName;
        using var stream = Assembly.GetManifestResourceStream(resourceName);
        if (stream is null)
        {
            throw new InvalidOperationException(
                $"Email template not found: {templateFileName}. Expected embedded resource '{resourceName}'.");
        }

        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static string ReplaceTokens(
        string content,
        IReadOnlyDictionary<string, string> tokens,
        bool htmlEncodeValues)
    {
        foreach (var (key, value) in tokens)
        {
            var replacement = htmlEncodeValues
                ? WebUtility.HtmlEncode(value ?? string.Empty)
                : value ?? string.Empty;
            content = content.Replace("{{" + key + "}}", replacement, StringComparison.Ordinal);
        }

        return content;
    }
}
