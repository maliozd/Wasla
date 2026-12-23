using Microsoft.AspNetCore.Http;
using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Domain.Enums;

namespace Wasla.Web.PlatformManagement;

/// <summary>How a message about a platform command reads: its alert colour and how urgently it is announced.</summary>
public enum PlatformCommandTone
{
    Info = 0,
    Success,
    Warning,
    Danger
}

/// <summary>One localized message about a platform command: a <c>SharedResource</c> key and its tone.</summary>
public sealed record PlatformCommandMessage(PlatformCommandTone Tone, string ResourceKey)
{
    /// <summary>The Bootstrap alert class of the tone.</summary>
    public string AlertClass => Tone switch
    {
        PlatformCommandTone.Success => "alert-success",
        PlatformCommandTone.Warning => "alert-warning",
        PlatformCommandTone.Danger => "alert-danger",
        _ => "alert-info"
    };
}

/// <summary>
/// Maps what <see cref="IPlatformCommandService"/> answered, and the state of a stored command, to localized messages
/// (WAS-273). The branch card and the menu screen (WAS-274) both use it, so a command reads the same on every screen.
/// Only a command the provider showed in a read (<see cref="PlatformCommandStatus.Verified"/>) or a fresh read that already
/// showed the target (<see cref="PlatformCommandAnswer.AlreadyInTarget"/>) reads as success; nothing else ever does.
/// </summary>
public static class PlatformCommandFeedback
{
    /// <summary>
    /// The HTTP status an answer gets. A tenant not on Orders, another tenant's connection and an unknown connection all get
    /// 404, as a page that does not exist; an invalid request 400; every other answer is shown on the screen.
    /// </summary>
    public static int StatusCodeFor(PlatformCommandAnswer answer) => answer switch
    {
        PlatformCommandAnswer.NotAvailable or PlatformCommandAnswer.ConnectionNotFound => StatusCodes.Status404NotFound,
        PlatformCommandAnswer.InvalidRequest => StatusCodes.Status400BadRequest,
        PlatformCommandAnswer.Busy
            or PlatformCommandAnswer.AlreadyInTarget
            or PlatformCommandAnswer.CommandRecorded
            or PlatformCommandAnswer.ConnectionInactive
            or PlatformCommandAnswer.CapabilityNotSupported => StatusCodes.Status200OK,
        _ => StatusCodes.Status404NotFound
    };

    /// <summary>The message for a command request's answer, or null for an answer the screen does not show (404, 400).</summary>
    /// <param name="nowUtc">The time of the answer: an Unknown command awaits verification only until then (WAS-280).</param>
    public static PlatformCommandMessage? ForAnswer(PlatformCommandResult result, DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(result);
        return result.Answer switch
        {
            PlatformCommandAnswer.Busy => new(PlatformCommandTone.Warning, PlatformCommandText.Busy),
            PlatformCommandAnswer.ConnectionInactive => new(PlatformCommandTone.Danger, PlatformCommandText.ConnectionInactive),
            PlatformCommandAnswer.CapabilityNotSupported => new(PlatformCommandTone.Danger, PlatformCommandText.CapabilityNotSupported),
            PlatformCommandAnswer.AlreadyInTarget when result.Observed is { } observed && AlreadyKey(observed.Status) is { } already =>
                new(PlatformCommandTone.Success, already),
            PlatformCommandAnswer.CommandRecorded when result.Command is { } command =>
                ForCommand(
                    command.Status,
                    command.Outcome,
                    command.TargetStatus,
                    PlatformCommandWindow.AwaitsVerification(command.Status, command.NextReadAt, nowUtc)),
            _ => null
        };
    }

    /// <summary>
    /// The message for a recorded command in <paramref name="status"/>: success only for
    /// <see cref="PlatformCommandStatus.Verified"/>; for <see cref="PlatformCommandStatus.Unknown"/>, "awaiting verification"
    /// while <paramref name="awaitsVerification"/> (WAS-280) and "result uncertain" after; and the reason for a command that
    /// was not applied.
    /// </summary>
    public static PlatformCommandMessage ForCommand(
        PlatformCommandStatus status,
        string? outcome,
        PlatformTargetStatus targetStatus,
        bool awaitsVerification = false) => status switch
    {
        PlatformCommandStatus.Verified when VerifiedKey(targetStatus) is { } verified => new(PlatformCommandTone.Success, verified),
        PlatformCommandStatus.Unknown when awaitsVerification => new(PlatformCommandTone.Info, PlatformCommandText.AwaitingVerification),
        PlatformCommandStatus.Unknown => new(PlatformCommandTone.Warning, PlatformCommandText.ResultUncertain),
        PlatformCommandStatus.Pending or PlatformCommandStatus.Sending => new(PlatformCommandTone.Info, PlatformCommandText.Verifying),
        PlatformCommandStatus.Superseded => new(PlatformCommandTone.Info, PlatformCommandText.OutcomeSuperseded),
        PlatformCommandStatus.Failed or PlatformCommandStatus.Cancelled => new(PlatformCommandTone.Danger, OutcomeKey(outcome)),
        // No command targets any other status; should one appear, it is never shown as success.
        _ => new(PlatformCommandTone.Warning, PlatformCommandText.ResultUncertain)
    };

    /// <summary>The reason a command was not applied, from its stored outcome key.</summary>
    public static string OutcomeKey(string? outcome) => outcome switch
    {
        PlatformCommandOutcomes.Throttled => PlatformCommandText.OutcomeThrottled,
        PlatformCommandOutcomes.Conflict => PlatformCommandText.OutcomeConflict,
        PlatformCommandOutcomes.NotSupported => PlatformCommandText.OutcomeNotSupported,
        PlatformCommandOutcomes.Rejected => PlatformCommandText.OutcomeRejected,
        PlatformCommandOutcomes.AuthFailed => PlatformCommandText.OutcomeAuthFailed,
        PlatformCommandOutcomes.StoreChanged => PlatformCommandText.OutcomeStoreChanged,
        PlatformCommandOutcomes.Superseded => PlatformCommandText.OutcomeSuperseded,
        // Removed or deactivated connection, a write the client refused, a stopped request: nothing was sent.
        _ => PlatformCommandText.OutcomeNotSent
    };

    private static string? VerifiedKey(PlatformTargetStatus status) => status switch
    {
        PlatformTargetStatus.Open => PlatformCommandText.VerifiedOpen,
        PlatformTargetStatus.Closed => PlatformCommandText.VerifiedClosed,
        PlatformTargetStatus.Active => PlatformCommandText.VerifiedActive,
        PlatformTargetStatus.Passive => PlatformCommandText.VerifiedPassive,
        _ => null
    };

    private static string? AlreadyKey(PlatformTargetStatus status) => status switch
    {
        PlatformTargetStatus.Open => PlatformCommandText.AlreadyOpen,
        PlatformTargetStatus.Closed => PlatformCommandText.AlreadyClosed,
        PlatformTargetStatus.Active => PlatformCommandText.AlreadyActive,
        PlatformTargetStatus.Passive => PlatformCommandText.AlreadyPassive,
        _ => null
    };
}

/// <summary>
/// The shared <c>PlatformManagement.Command.*</c> resource keys (WAS-273). The branch card and the menu screen use these
/// names; every key exists in tr-TR, en-US, ar-SA and ru-RU.
/// </summary>
public static class PlatformCommandText
{
    public const string Busy = "PlatformManagement.Command.Busy";
    public const string ConnectionInactive = "PlatformManagement.Command.ConnectionInactive";
    public const string CapabilityNotSupported = "PlatformManagement.Command.CapabilityNotSupported";
    public const string Invalid = "PlatformManagement.Command.Invalid";
    public const string NoAnswer = "PlatformManagement.Command.NoAnswer";
    public const string Sending = "PlatformManagement.Command.Sending";

    public const string Verifying = "PlatformManagement.Command.Verifying";
    public const string AwaitingVerification = "PlatformManagement.Command.AwaitingVerification";
    public const string ResultUncertain = "PlatformManagement.Command.ResultUncertain";

    public const string VerifiedOpen = "PlatformManagement.Command.VerifiedOpen";
    public const string VerifiedClosed = "PlatformManagement.Command.VerifiedClosed";
    public const string VerifiedActive = "PlatformManagement.Command.VerifiedActive";
    public const string VerifiedPassive = "PlatformManagement.Command.VerifiedPassive";

    public const string AlreadyOpen = "PlatformManagement.Command.AlreadyOpen";
    public const string AlreadyClosed = "PlatformManagement.Command.AlreadyClosed";
    public const string AlreadyActive = "PlatformManagement.Command.AlreadyActive";
    public const string AlreadyPassive = "PlatformManagement.Command.AlreadyPassive";

    public const string OutcomeThrottled = "PlatformManagement.Command.Outcome.Throttled";
    public const string OutcomeConflict = "PlatformManagement.Command.Outcome.Conflict";
    public const string OutcomeNotSupported = "PlatformManagement.Command.Outcome.NotSupported";
    public const string OutcomeRejected = "PlatformManagement.Command.Outcome.Rejected";
    public const string OutcomeAuthFailed = "PlatformManagement.Command.Outcome.AuthFailed";
    public const string OutcomeStoreChanged = "PlatformManagement.Command.Outcome.StoreChanged";
    public const string OutcomeSuperseded = "PlatformManagement.Command.Outcome.Superseded";
    public const string OutcomeNotSent = "PlatformManagement.Command.Outcome.NotSent";

    public const string BadgesLabel = "PlatformManagement.Command.BadgesLabel";
    public const string BadgeVerifying = "PlatformManagement.Command.Badge.Verifying";
    public const string BadgeResultUncertain = "PlatformManagement.Command.Badge.ResultUncertain";
    public const string BadgeDrifted = "PlatformManagement.Command.Badge.Drifted";
    public const string BadgeFailed = "PlatformManagement.Command.Badge.Failed";
    public const string BadgeNotSupported = "PlatformManagement.Command.Badge.NotSupported";
    public const string BadgeAwaitingVerification = "PlatformManagement.Command.Badge.AwaitingVerification";

    /// <summary>Every shared key, for the culture parity check.</summary>
    public static IReadOnlyList<string> All { get; } =
    [
        Busy, ConnectionInactive, CapabilityNotSupported, Invalid, NoAnswer, Sending,
        Verifying, AwaitingVerification, ResultUncertain,
        VerifiedOpen, VerifiedClosed, VerifiedActive, VerifiedPassive,
        AlreadyOpen, AlreadyClosed, AlreadyActive, AlreadyPassive,
        OutcomeThrottled, OutcomeConflict, OutcomeNotSupported, OutcomeRejected, OutcomeAuthFailed, OutcomeStoreChanged,
        OutcomeSuperseded, OutcomeNotSent,
        BadgesLabel, BadgeVerifying, BadgeResultUncertain, BadgeDrifted, BadgeFailed, BadgeNotSupported, BadgeAwaitingVerification
    ];
}
