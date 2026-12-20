namespace Wasla.Web.Models.Signup;

/// <summary>
/// The opening page of a pilot invitation (Figma "Pilot davet · Hardal Burger açılışı", K1–K4): the restaurant's name,
/// the invitation summary on a kitchen ticket and the panel address the invitation is bound to. Every value comes from
/// the server-side invitation record; nothing here is read from the request.
/// </summary>
public sealed class PilotInviteWelcomeViewModel
{
    /// <summary>The restaurant name prefilled on the invitation, for example "Hardal Burger".</summary>
    public required string RestaurantName { get; init; }

    /// <summary>District and province as shown on the ticket, for example "Akyazı / Sakarya".</summary>
    public required string LocationLabel { get; init; }

    /// <summary>The owner's full name prefilled on the invitation.</summary>
    public required string ContactName { get; init; }

    /// <summary>The plan's display name, for example "Pro". The ticket adds the pilot label.</summary>
    public required string PlanName { get; init; }

    /// <summary>The panel host the invitation is bound to, for example "hardal-burger.app.wasla.tr".</summary>
    public required string PanelHost { get; init; }

    /// <summary>Where "Open invitation" leads: the signup form in invitation mode.</summary>
    public required string ContinueUrl { get; init; }

    /// <summary>The token-free path of this page, used as the language menu's return address.</summary>
    public required string LanguageReturnUrl { get; init; }
}
