namespace Wasla.Application.OwnChannel;

/// <summary>The neighbourhoods a restaurant delivers to, written by it one per line.</summary>
public static class OwnChannelDeliveryAreas
{
    /// <summary>The names, trimmed, without blanks and repetitions, in the restaurant's order.</summary>
    public static IReadOnlyList<string> Parse(string? text) =>
        (text ?? string.Empty)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    public static string Join(IEnumerable<string> areas) => string.Join('\n', areas);
}
