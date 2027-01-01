using System.Globalization;

namespace Wasla.Application.Orders;

/// <summary>
/// What a courier reads of the name of the person who ordered (WAS-428): "Deniz Aksoy" becomes "Deniz A.". Enough to ask for
/// them at the door, without the full name on a phone that is carried around.
/// </summary>
public static class CustomerShortName
{
    public static string For(string? name)
    {
        var words = (name ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return words.Length < 2
            ? words.FirstOrDefault() ?? string.Empty
            : $"{words[0]} {StringInfo.GetNextTextElement(words[^1])}.";
    }
}
