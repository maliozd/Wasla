using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Html;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.Extensions.Localization;

namespace Wasla.Web.Legal;

/// <summary>
/// Writes a resource text with its arguments. The text and every configured fact are encoded; only the links and the
/// marks of missing facts are markup.
/// </summary>
public static partial class LegalTextHtml
{
    public static IHtmlContent Write(IStringLocalizer localizer, LegalText text)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        ArgumentNullException.ThrowIfNull(text);

        var html = new HtmlContentBuilder();
        if (text.LeadKey is { } leadKey)
            html.AppendHtml(Strong(localizer[leadKey].Value)).Append(" ");

        html.AppendHtml(Format(localizer[text.Key].Value, [.. text.Arguments.Select(a => Write(localizer, a))]));
        foreach (var name in text.Names)
            html.AppendHtml(TechnicalName(name));
        return html;
    }

    /// <summary>A cookie's or storage entry's name on a line of its own; it may break only after a dot or a dash.</summary>
    private static TagBuilder TechnicalName(string name)
    {
        var code = new TagBuilder("code");
        code.AddCssClass("wm-legal__name");
        code.Attributes["dir"] = "ltr";
        foreach (var part in NamePart().Matches(name).Select(m => m.Value))
        {
            if (code.HasInnerHtml)
                code.InnerHtml.AppendHtml("<wbr>");
            code.InnerHtml.Append(part);
        }

        return code;
    }

    public static IHtmlContent Write(IStringLocalizer localizer, LegalArgument argument) => argument switch
    {
        LegalArgument.Fact fact => WriteFact(localizer, fact),
        LegalArgument.Link link => Link(link.Href, localizer[link.TextKey].Value),
        LegalArgument.Strong strong => Strong(localizer[strong.TextKey].Value),
        LegalArgument.Unverified { Done: true } => HtmlString.Empty,
        LegalArgument.Unverified mark => new HtmlContentBuilder().Append(" ").AppendHtml(Blank(localizer[mark.LabelKey].Value)),
        _ => throw new ArgumentOutOfRangeException(nameof(argument))
    };

    /// <summary>A link; with <paramref name="newTabLabel"/> it opens in a new tab, and a screen reader hears the label.</summary>
    public static IHtmlContent Link(string href, string text, string? newTabLabel = null, string? cssClass = null)
    {
        var link = new TagBuilder("a");
        link.Attributes["href"] = href;
        if (cssClass is not null)
            link.AddCssClass(cssClass);
        link.InnerHtml.Append(text);
        if (newTabLabel is not null)
        {
            link.Attributes["target"] = "_blank";
            link.Attributes["rel"] = "noopener";
            var hint = new TagBuilder("span");
            hint.AddCssClass("visually-hidden");
            hint.InnerHtml.Append($" ({newTabLabel})");
            link.InnerHtml.AppendHtml(hint);
        }

        return link;
    }

    public static IHtmlContent Encode(string text) => new HtmlContentBuilder().Append(text);

    /// <summary>The text with <c>{0}</c>, <c>{1}</c>… replaced by the given content; everything else is encoded.</summary>
    public static IHtmlContent Format(string text, params IHtmlContent[] arguments)
    {
        var html = new HtmlContentBuilder();
        var position = 0;
        foreach (Match match in Placeholder().Matches(text))
        {
            html.Append(text[position..match.Index]);
            html.AppendHtml(arguments[int.Parse(match.Groups[1].ValueSpan, CultureInfo.InvariantCulture)]);
            position = match.Index + match.Length;
        }

        return html.Append(text[position..]);
    }

    private static TagBuilder Strong(string text)
    {
        var strong = new TagBuilder("strong");
        strong.InnerHtml.Append(text);
        return strong;
    }

    /// <summary>What a draft still waits for, in brackets.</summary>
    private static TagBuilder Blank(string label)
    {
        var blank = new TagBuilder("mark");
        blank.AddCssClass("wm-legal__blank");
        blank.InnerHtml.Append($"[{label}]");
        return blank;
    }

    private static IHtmlContent WriteFact(IStringLocalizer localizer, LegalArgument.Fact fact)
    {
        if (string.IsNullOrWhiteSpace(fact.Value))
            return Blank(localizer[fact.LabelKey].Value);

        var value = fact.Value.Trim();
        var element = new TagBuilder("bdi");
        // A phone number has no letter to take its direction from; in Arabic it would read from the wrong end.
        if (!value.Any(char.IsLetter))
            element.Attributes["dir"] = "ltr";
        element.InnerHtml.AppendHtml(fact.IsEmail ? Link("mailto:" + value, value) : Encode(value));
        return element;
    }

    [GeneratedRegex(@"\{(\d)\}")]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"[.\-]*[^.\-]+[.\-]*")]
    private static partial Regex NamePart();
}
