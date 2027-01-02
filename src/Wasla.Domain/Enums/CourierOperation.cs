namespace Wasla.Domain.Enums;

/// <summary>What a courier's phone asked for (WAS-428). Numbers are stored and never reused.</summary>
public enum CourierOperationKind
{
    /// <summary>The operation was undone before it arrived, so all that is known of it is its number.</summary>
    NeverArrived = 0,
    Refuse = 1,
    StartTrip = 2,
    Deliver = 3,
    ReportUndelivered = 4,
    Undo = 5
}

/// <summary>Where a courier's operation stands (WAS-428). Numbers are stored and never reused.</summary>
public enum CourierOperationState
{
    /// <summary>Nothing is left to do.</summary>
    Finished = 1,

    /// <summary>A report that can still be undone. Nothing of it is in the delivery yet and nobody was told.</summary>
    Waiting = 2,

    /// <summary>The handover is in the delivery; the order's "delivered" step still has to run.</summary>
    Recorded = 3,

    /// <summary>The courier took the report back in time.</summary>
    Undone = 4,

    /// <summary>
    /// It came to nothing: the delivery ended in another way while the report waited, for example by a cancellation, or the
    /// report could not be recorded for half an hour.
    /// </summary>
    Overtaken = 5
}
