using System.Globalization;
using Wasla.Domain.Entities.Central;

namespace Wasla.Application.OwnChannel;

/// <summary>
/// A domain name a restaurant typed, checked and written in one way (WAS-424). Only a name made here is stored or asked for at
/// a registry: letters, digits and hyphens between dots, never an address, a path or a number.
/// </summary>
public sealed record OwnDomainName
{
    private static readonly IdnMapping Names = new() { UseStd3AsciiRules = true };

    private OwnDomainName(string ascii) => Ascii = ascii;

    /// <summary>As the registries write it: <c>xn--kurguocakba-9zb.com</c> for <c>kurguocakbaşı.com</c>.</summary>
    public string Ascii { get; }

    /// <summary>As people read it.</summary>
    public string Text => TextOf(Ascii);

    public IReadOnlyList<string> Labels => Ascii.Split('.');

    /// <summary>
    /// The name in what was typed, also when it was copied from a browser: the scheme, <c>www.</c> and what follows the name
    /// are left out. Null when it is not a domain name with its ending.
    /// </summary>
    public static OwnDomainName? Read(string? typed)
    {
        // The capital İ first: lower case of every culture but Turkish makes two characters of it.
        var text = (typed ?? string.Empty).Trim().Replace('İ', 'i').ToLowerInvariant();
        if (text.IndexOf("://", StringComparison.Ordinal) is var scheme and >= 0)
            text = text[(scheme + 3)..];
        if (text.IndexOfAny(['/', '?', '#']) is var end and >= 0)
            text = text[..end];
        if (text.EndsWith('.'))
            text = text[..^1];
        if (text.StartsWith("www.", StringComparison.Ordinal))
            text = text[4..];
        if (text.Length is 0 or > OwnChannelRequest.DomainNameMaxLength)
            return null;

        string ascii;
        try
        {
            ascii = Names.GetAscii(text).ToLowerInvariant();
        }
        catch (ArgumentException)
        {
            return null;
        }

        var labels = ascii.Split('.');
        return ascii.Length <= OwnChannelRequest.DomainNameMaxLength && labels.Length > 1 && labels.All(IsLabel) && IsEnding(labels[^1])
            ? new OwnDomainName(ascii)
            : null;
    }

    /// <summary>A stored name as people read it.</summary>
    public static string TextOf(string ascii)
    {
        try
        {
            return Names.GetUnicode(ascii);
        }
        catch (ArgumentException)
        {
            return ascii;
        }
    }

    private static bool IsLabel(string label) =>
        label.Length is > 0 and <= 63 && label[0] != '-' && label[^1] != '-' && label.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-');

    /// <summary>No ending is made of digits, so a number such as 192.0.2.1 is not a name.</summary>
    private static bool IsEnding(string label) =>
        label.Length > 1 && (label.All(char.IsAsciiLetterLower) || label.StartsWith("xn--", StringComparison.Ordinal));
}
