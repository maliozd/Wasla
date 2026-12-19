namespace Wasla.Domain.Enums;

/// <summary>
/// Where a platform branch or menu command stands (WAS-261, M1). Stored on <c>PlatformCommand.Status</c>.
/// <see cref="Verified"/>, <see cref="Failed"/>, <see cref="Superseded"/> and <see cref="Cancelled"/> are final;
/// <see cref="Unknown"/> becomes final when its verification window ends. No status leads to a second write.
/// Numbers are stored and never reused.
/// </summary>
public enum PlatformCommandStatus
{
    /// <summary>Recorded under the connection lock. Nothing has been sent.</summary>
    Pending = 1,

    /// <summary>Committed right before the single write request. From here the write may have reached the provider.</summary>
    Sending = 2,

    /// <summary>A provider read showed the target status.</summary>
    Verified = 3,

    /// <summary>The write may have been applied, but no read confirmed it.</summary>
    Unknown = 4,

    /// <summary>The provider did not apply the change. The outcome says why.</summary>
    Failed = 5,

    /// <summary>A newer command for the same target replaced it. Its reading stops.</summary>
    Superseded = 6,

    /// <summary>Ended without a provider result: never sent, or its store changed.</summary>
    Cancelled = 7
}
