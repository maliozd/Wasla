namespace Wasla.Web.PlatformManagement;

/// <summary>
/// How the branch card and the menu screen follow a command under way (WAS-280; decision record
/// <c>docs/integrations/platform-store-management.md</c>, "Screens and live updates"). The pages hand these to their
/// scripts. Each check reads Wasla's database only, never the platform; the server says in every answer whether to ask
/// again, so the end of a check depends on the stored command, not on these numbers.
/// </summary>
public static class PlatformCommandFollow
{
    /// <summary>The pause between two checks of the same branch or product.</summary>
    public const int IntervalSeconds = 5;

    /// <summary>
    /// The longest a page keeps checking one command, should the answers never say it ended: longer than the verification
    /// window (5 minutes after the command became Unknown) and its grace.
    /// </summary>
    public const int MaxMinutes = 10;
}
