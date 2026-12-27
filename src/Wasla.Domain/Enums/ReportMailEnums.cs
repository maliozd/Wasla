namespace Wasla.Domain.Enums;

/// <summary>How often a user gets the order report by email (WAS-215). Stored; numbers are never reused.</summary>
public enum ReportMailFrequency
{
    /// <summary>Every morning, about the day before.</summary>
    Daily = 1,

    /// <summary>Monday morning, about the last week from Monday to Sunday.</summary>
    Weekly = 2,

    /// <summary>On the first of the month, about the month before.</summary>
    Monthly = 3
}

/// <summary>The file a report email carries (WAS-215). Stored; numbers are never reused.</summary>
public enum ReportMailFormat
{
    Pdf = 1,
    Xlsx = 2
}

/// <summary>Where one report email stands (WAS-215). Stored; numbers are never reused.</summary>
public enum ReportMailStatus
{
    /// <summary>To be sent at <c>NextAttemptAtUtc</c>, for the first time or again after a failure that certainly sent nothing.</summary>
    Waiting = 1,

    /// <summary>Being handed to the mail server. Written before the handover, so a stop here is never taken for "not sent".</summary>
    Sending = 2,

    /// <summary>The mail server accepted it.</summary>
    Sent = 3,

    /// <summary>Every attempt failed and certainly sent nothing.</summary>
    Failed = 4,

    /// <summary>The handover ended without an answer: it may have been sent, so it is never sent again.</summary>
    Unconfirmed = 5,

    /// <summary>Not sent any more: the user lost the right to see reports, was switched off, or stopped the emails.</summary>
    Withdrawn = 6
}
