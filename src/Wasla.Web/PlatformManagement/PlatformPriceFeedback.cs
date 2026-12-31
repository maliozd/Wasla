using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Domain.Enums;

namespace Wasla.Web.PlatformManagement;

/// <summary>
/// What the menu screen says about a product's price request (WAS-295): the answer to a press of the price dialog, and the
/// state of the product's latest price command. Only a command the platform verified reads as success; a request that is
/// refused says why no price was sent. Badges are the shared kinds of <see cref="PlatformCommandBadges"/>.
/// </summary>
public static class PlatformPriceFeedback
{
    /// <summary>
    /// The HTTP status of an answer, as for the status presses (<see cref="PlatformCommandFeedback.StatusCodeFor"/>): 404 for
    /// a tenant not on Orders and a connection that is not the tenant's, 400 for an invalid request, 200 for every answer the
    /// screen shows.
    /// </summary>
    public static int StatusCodeFor(PlatformCommandAnswer answer) => answer switch
    {
        PlatformCommandAnswer.NotAvailable or PlatformCommandAnswer.ConnectionNotFound => StatusCodes.Status404NotFound,
        PlatformCommandAnswer.InvalidRequest => StatusCodes.Status400BadRequest,
        _ => StatusCodes.Status200OK
    };

    /// <summary>The message of a refusal: nothing was recorded or sent, and the dialog says why. Null for an answer that is not one.</summary>
    public static PlatformCommandMessage? Refusal(PlatformCommandAnswer answer) => answer switch
    {
        PlatformCommandAnswer.Busy => new(PlatformCommandTone.Warning, PlatformCommandText.Busy),
        PlatformCommandAnswer.ConnectionInactive => new(PlatformCommandTone.Danger, PlatformCommandText.ConnectionInactive),
        PlatformCommandAnswer.CapabilityNotSupported => new(PlatformCommandTone.Danger, PlatformCommandText.CapabilityNotSupported),
        PlatformCommandAnswer.BranchNotVerified => new(PlatformCommandTone.Danger, PlatformPriceText.BranchNotVerified),
        PlatformCommandAnswer.ProductNotFound => new(PlatformCommandTone.Danger, PlatformPriceText.ProductNotFound),
        PlatformCommandAnswer.TargetReadFailed => new(PlatformCommandTone.Warning, PlatformPriceText.ReadFailed),
        PlatformCommandAnswer.TargetCommandUnderWay => new(PlatformCommandTone.Warning, PlatformPriceText.UnderWay),
        PlatformCommandAnswer.PreviousRequestUnresolved => new(PlatformCommandTone.Warning, PlatformPriceText.PreviousUnresolved),
        PlatformCommandAnswer.PreviousRequestNeedsReview => new(PlatformCommandTone.Danger, PlatformPriceText.PreviousNeedsReview),
        _ => null
    };

    /// <summary>
    /// The message for a price command in its stored state: verified only when the platform verified it; awaiting
    /// verification while a read is due; uncertain once none is, or when the provider gave no request id; the reason for one
    /// that was not applied.
    /// </summary>
    public static PlatformCommandMessage ForCommand(PlatformPriceCommandSummary command, DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(command);
        return command.Status switch
        {
            PlatformCommandStatus.Verified => new(PlatformCommandTone.Success, PlatformPriceText.Verified),
            PlatformCommandStatus.Unknown when PlatformCommandWindow.AwaitsVerification(command.Status, command.NextReadAt, nowUtc) =>
                new(PlatformCommandTone.Info, PlatformPriceText.AwaitingVerification),
            PlatformCommandStatus.Unknown => new(PlatformCommandTone.Warning, PlatformPriceText.Uncertain),
            PlatformCommandStatus.Pending or PlatformCommandStatus.Sending => new(PlatformCommandTone.Info, PlatformCommandText.Verifying),
            PlatformCommandStatus.Superseded => new(PlatformCommandTone.Info, PlatformCommandText.OutcomeSuperseded),
            PlatformCommandStatus.Failed when command.Outcome == PlatformCommandOutcomes.ItemRejected =>
                new(PlatformCommandTone.Danger, PlatformPriceText.Rejected),
            PlatformCommandStatus.Failed or PlatformCommandStatus.Cancelled =>
                new(PlatformCommandTone.Danger, PlatformCommandFeedback.OutcomeKey(command.Outcome)),
            _ => new(PlatformCommandTone.Warning, PlatformPriceText.Uncertain)
        };
    }

    /// <summary>
    /// The badges of a product's latest price command, with the kinds the status requests use: Verifying while it is
    /// recorded or being sent, Awaiting verification while a read is due, Result uncertain once none is, Not supported or
    /// Failed for one not applied. A verified or superseded command shows none.
    /// </summary>
    public static IReadOnlyList<PlatformCommandBadge> Badges(PlatformPriceCommandSummary? command, DateTime nowUtc) => command switch
    {
        null => [],
        { Status: PlatformCommandStatus.Pending or PlatformCommandStatus.Sending } => [PlatformCommandBadges.Badge(PlatformCommandBadgeKind.Verifying)],
        { Status: PlatformCommandStatus.Unknown } when PlatformCommandWindow.AwaitsVerification(command.Status, command.NextReadAt, nowUtc) =>
            [PlatformCommandBadges.Badge(PlatformCommandBadgeKind.AwaitingVerification)],
        { Status: PlatformCommandStatus.Unknown } => [PlatformCommandBadges.Badge(PlatformCommandBadgeKind.ResultUncertain)],
        { Status: PlatformCommandStatus.Failed, Outcome: PlatformCommandOutcomes.NotSupported } => [PlatformCommandBadges.Badge(PlatformCommandBadgeKind.NotSupported)],
        { Status: PlatformCommandStatus.Failed or PlatformCommandStatus.Cancelled } => [PlatformCommandBadges.Badge(PlatformCommandBadgeKind.Failed)],
        _ => []
    };

    /// <summary>Whether the screen follows the price command: while it is being sent or awaits verification.</summary>
    public static bool IsInProgress(PlatformPriceCommandSummary? command, DateTime nowUtc) =>
        command is not null && PlatformCommandWindow.IsInProgress(command.Status, command.CreatedAt, command.NextReadAt, nowUtc);
}

/// <summary>The <c>PlatformMenu.Price.*</c> resource keys of the price dialog and its messages (WAS-295).</summary>
public static class PlatformPriceText
{
    public const string Edit = "PlatformMenu.Price.Edit";
    public const string EditLabel = "PlatformMenu.Price.EditLabel";
    public const string DialogTitle = "PlatformMenu.Price.DialogTitle";
    public const string DialogProduct = "PlatformMenu.Price.DialogProduct";
    public const string DialogBranch = "PlatformMenu.Price.DialogBranch";
    public const string DialogBranchValue = "PlatformMenu.Price.DialogBranchValue";
    public const string DialogBranchConnected = "PlatformMenu.Price.DialogBranchConnected";
    public const string DialogCurrent = "PlatformMenu.Price.DialogCurrent";
    public const string DialogCurrentNone = "PlatformMenu.Price.DialogCurrentNone";
    public const string DialogNew = "PlatformMenu.Price.DialogNew";
    public const string DialogHint = "PlatformMenu.Price.DialogHint";
    public const string DialogSave = "PlatformMenu.Price.DialogSave";
    public const string DialogCancel = "PlatformMenu.Price.DialogCancel";
    public const string Invalid = "PlatformMenu.Price.Invalid";
    public const string Already = "PlatformMenu.Price.Already";
    public const string AwaitingVerification = "PlatformMenu.Price.AwaitingVerification";
    public const string Verified = "PlatformMenu.Price.Verified";
    public const string Rejected = "PlatformMenu.Price.Rejected";
    public const string Uncertain = "PlatformMenu.Price.Uncertain";
    public const string UnderWay = "PlatformMenu.Price.UnderWay";
    public const string PreviousUnresolved = "PlatformMenu.Price.PreviousUnresolved";
    public const string PreviousNeedsReview = "PlatformMenu.Price.PreviousNeedsReview";
    public const string BranchNotVerified = "PlatformMenu.Price.BranchNotVerified";
    public const string ProductNotFound = "PlatformMenu.Price.ProductNotFound";
    public const string ReadFailed = "PlatformMenu.Price.ReadFailed";
    public const string Request = "PlatformMenu.Price.Request";

    /// <summary>Every key, for the culture parity check.</summary>
    public static IReadOnlyList<string> All { get; } =
    [
        Edit, EditLabel, DialogTitle, DialogProduct, DialogBranch, DialogBranchValue, DialogBranchConnected, DialogCurrent, DialogCurrentNone, DialogNew,
        DialogHint, DialogSave, DialogCancel, Invalid, Already, AwaitingVerification, Verified, Rejected, Uncertain, UnderWay,
        PreviousUnresolved, PreviousNeedsReview, BranchNotVerified, ProductNotFound, ReadFailed, Request
    ];
}
