using System.Diagnostics.CodeAnalysis;

namespace Wasla.Integrations.Platform.StoreMenu;

/// <summary>
/// How a store or menu call ended (WAS-266). The caller decides from the outcome alone; it never sees provider text or a
/// response body. <see cref="Unknown"/> is the default value, so an outcome nobody set never reads as success.
/// </summary>
public enum PlatformCallOutcome
{
    /// <summary>
    /// No usable answer. After a write, the provider may have applied the change: a timeout, a dropped connection, a 5xx
    /// or a status outside the documented ones. After a read, the state is not known. Only a later read can tell.
    /// </summary>
    Unknown = 0,

    /// <summary>The provider answered with success (2xx). For a write this is not proof: only a read-back is.</summary>
    Succeeded,

    /// <summary>The provider refused the request: 400 or any other 4xx not listed here. Nothing was applied.</summary>
    Rejected,

    /// <summary>The provider refused the credentials (401 or 403).</summary>
    AuthFailed,

    /// <summary>
    /// The platform does not offer the call for this store: a 404 declared as plain text (Trendyol GO stores moved by
    /// the Uber Eats migration answer in plain text). Every other 404 is <see cref="Rejected"/>. Its body is never parsed.
    /// </summary>
    NotSupported,

    /// <summary>A concurrent change on the same store (409). Only a read-back tells whether the target state holds.</summary>
    Conflict,

    /// <summary>The provider throttled the request (429). The request is not repeated.</summary>
    Throttled
}

/// <summary>Why a call did not succeed, in more detail than its <see cref="PlatformCallOutcome"/>, for diagnostics.</summary>
public enum PlatformCallFailure
{
    /// <summary>The call succeeded.</summary>
    None = 0,

    /// <summary>The provider answered with an unsuccessful status (<see cref="PlatformCallResult.StatusCode"/>).</summary>
    Status,

    /// <summary>No answer within the client's request timeout.</summary>
    Timeout,

    /// <summary>The connection could not be made or was dropped before a complete answer arrived.</summary>
    ConnectionFailed,

    /// <summary>A successful read whose content could not be read as the documented shape.</summary>
    UnreadableResponse,

    /// <summary>A branch lookup ended without the connection's store: the list ended or the page cap was reached.</summary>
    StoreNotFound
}

/// <summary>
/// The classified result of one store or menu call. It carries no provider text, body or credential, so it may be
/// logged and stored as it is.
/// </summary>
public sealed class PlatformCallResult
{
    private PlatformCallResult(PlatformCallOutcome outcome, PlatformCallFailure failure, int? statusCode)
    {
        Outcome = outcome;
        Failure = failure;
        StatusCode = statusCode;
    }

    public PlatformCallOutcome Outcome { get; }

    /// <summary><see cref="PlatformCallFailure.None"/> exactly when <see cref="Outcome"/> is <see cref="PlatformCallOutcome.Succeeded"/>.</summary>
    public PlatformCallFailure Failure { get; }

    /// <summary>The HTTP status the provider answered with, or null when no answer arrived or no HTTP call was made.</summary>
    public int? StatusCode { get; }

    public bool IsSuccess => Outcome == PlatformCallOutcome.Succeeded;

    public static PlatformCallResult Success(int? statusCode = null) =>
        new(PlatformCallOutcome.Succeeded, PlatformCallFailure.None, statusCode);

    /// <summary>A result that is not a success. Throws for <see cref="PlatformCallOutcome.Succeeded"/> or <see cref="PlatformCallFailure.None"/>.</summary>
    public static PlatformCallResult Failed(PlatformCallOutcome outcome, PlatformCallFailure failure, int? statusCode = null)
    {
        if (outcome == PlatformCallOutcome.Succeeded || !Enum.IsDefined(outcome))
            throw new ArgumentOutOfRangeException(nameof(outcome), outcome, "A failed result needs an outcome other than Succeeded.");
        if (failure == PlatformCallFailure.None || !Enum.IsDefined(failure))
            throw new ArgumentOutOfRangeException(nameof(failure), failure, "A failed result needs a failure.");

        return new PlatformCallResult(outcome, failure, statusCode);
    }

    public override string ToString() =>
        $"PlatformCallResult {{ Outcome = {Outcome}, Failure = {Failure}, StatusCode = {StatusCode?.ToString() ?? "none"} }}";
}

/// <summary>The classified result of one read: <see cref="Value"/> is set exactly when the read succeeded.</summary>
public sealed class PlatformCallResult<T>
    where T : class
{
    private PlatformCallResult(PlatformCallResult call, T? value)
    {
        Call = call;
        Value = value;
    }

    public PlatformCallResult Call { get; }

    /// <summary>What the provider reported. Null unless <see cref="IsSuccess"/>.</summary>
    public T? Value { get; }

    public PlatformCallOutcome Outcome => Call.Outcome;

    public PlatformCallFailure Failure => Call.Failure;

    public int? StatusCode => Call.StatusCode;

    [MemberNotNullWhen(true, nameof(Value))]
    public bool IsSuccess => Call.IsSuccess;

    public static PlatformCallResult<T> Success(T value, int? statusCode = null)
    {
        ArgumentNullException.ThrowIfNull(value);
        return new PlatformCallResult<T>(PlatformCallResult.Success(statusCode), value);
    }

    /// <summary>A read that did not succeed, with the classification of <paramref name="call"/>.</summary>
    public static PlatformCallResult<T> Failed(PlatformCallResult call)
    {
        ArgumentNullException.ThrowIfNull(call);
        if (call.IsSuccess)
            throw new ArgumentException("A failed read needs a result that is not a success.", nameof(call));

        return new PlatformCallResult<T>(call, null);
    }

    public static PlatformCallResult<T> Failed(PlatformCallOutcome outcome, PlatformCallFailure failure, int? statusCode = null) =>
        Failed(PlatformCallResult.Failed(outcome, failure, statusCode));

    /// <summary>Names the classification only, never the value.</summary>
    public override string ToString() => Call.ToString();
}
