namespace Wasla.Domain.Enums;

/// <summary>
/// What a platform branch or menu command changes on a food platform (WAS-261, M1). Stored on
/// <c>PlatformTargetState.TargetKind</c> and <c>PlatformCommand.TargetKind</c>. Numbers are stored and never reused.
/// </summary>
public enum PlatformTargetKind
{
    /// <summary>The connection's branch (the provider store). Its statuses are Open and Closed.</summary>
    Store = 1,

    /// <summary>One product of the branch's menu. Its statuses are Active and Passive.</summary>
    Product = 2
}
