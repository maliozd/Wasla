using System.Globalization;
using Wasla.Application.Abstractions.PlatformManagement;

namespace Wasla.Web.PlatformManagement;

/// <summary>
/// The close's reason and duration on the branch card (WAS-334): the form values the card renders from the platform's
/// read, the resource keys of their labels, and the parsing of a posted close. The values say nothing the server takes
/// on trust: the service checks their shape and the platform's client checks them against a fresh read.
/// </summary>
public static class PlatformBranchClosingForm
{
    public const string ReasonField = "closeReason";
    public const string DurationField = "closeDuration";

    private const string UntilReopened = "until-reopened";
    private const string ForToday = "today";
    private const string MinutesPrefix = "minutes-";

    public static string ReasonValue(PlatformBranchCloseReason reason) => reason.ToString();

    public static string DurationValue(PlatformBranchClosingOption closing) => closing.Kind switch
    {
        PlatformBranchClosingKind.UntilReopened => UntilReopened,
        PlatformBranchClosingKind.ForToday => ForToday,
        _ => MinutesPrefix + closing.Minutes!.Value.ToString(CultureInfo.InvariantCulture)
    };

    /// <summary>The label of a closure reason; <see cref="PlatformBranchCloseReason.Unrecognized"/> has one too, for display.</summary>
    public static string ReasonKey(PlatformBranchCloseReason reason) =>
        Enum.IsDefined(reason)
            ? $"PlatformManagement.Branch.CloseReason.{reason}"
            : $"PlatformManagement.Branch.CloseReason.{PlatformBranchCloseReason.Unrecognized}";

    /// <summary>The label of a duration; the timed one takes the minutes as its argument.</summary>
    public static string DurationKey(PlatformBranchClosingKind kind) => $"PlatformManagement.Branch.Closing.{kind}";

    /// <summary>
    /// A posted close: both values present and well formed. Neither present is "no closing" (<paramref name="closing"/>
    /// null, true); one without the other, or a value that does not parse, is false.
    /// </summary>
    public static bool TryParse(string? reason, string? duration, out PlatformBranchClosingRequest? closing)
    {
        closing = null;
        var hasReason = !string.IsNullOrWhiteSpace(reason);
        var hasDuration = !string.IsNullOrWhiteSpace(duration);
        if (!hasReason && !hasDuration)
            return true;
        if (!hasReason || !hasDuration)
            return false;

        // Names only: a number would parse as any value of the enum.
        if (!Enum.TryParse<PlatformBranchCloseReason>(reason, ignoreCase: false, out var parsedReason)
            || !Enum.IsDefined(parsedReason)
            || parsedReason == PlatformBranchCloseReason.Unrecognized
            || reason!.Trim() != parsedReason.ToString())
            return false;

        PlatformBranchClosingOption? option = duration!.Trim() switch
        {
            UntilReopened => new PlatformBranchClosingOption(PlatformBranchClosingKind.UntilReopened),
            ForToday => new PlatformBranchClosingOption(PlatformBranchClosingKind.ForToday),
            var text when text.StartsWith(MinutesPrefix, StringComparison.Ordinal)
                          && int.TryParse(text.AsSpan(MinutesPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var minutes)
                => new PlatformBranchClosingOption(PlatformBranchClosingKind.ForMinutes, minutes),
            _ => null
        };
        if (option is not { IsWellFormed: true })
            return false;

        closing = new PlatformBranchClosingRequest(parsedReason, option);
        return closing.IsWellFormed;
    }
}
