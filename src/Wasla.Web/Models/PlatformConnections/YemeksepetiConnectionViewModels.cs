using System.ComponentModel.DataAnnotations;
using Wasla.Application.PlatformConnections;
using Wasla.Application.PlatformConnections.Yemeksepeti;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Enums;
using Wasla.Web.Models.Ui;

namespace Wasla.Web.Models.PlatformConnections;

/// <summary>
/// The restaurant's Yemeksepeti form (WAS-328): only its Yemeksepeti link or code. No credential, no Remote ID and no
/// tablet confirmation: Wasla generates the Remote ID and holds the plugin credentials on the server.
/// </summary>
public sealed class YemeksepetiConnectFormViewModel
{
    [Display(Name = "PlatformConnections.Yemeksepeti.ReferenceLabel")]
    [StringLength(YemeksepetiRestaurantLink.RestaurantReferenceMaxLength, ErrorMessage = "PlatformConnections.Yemeksepeti.Error.TooLong")]
    public string? RestaurantReference { get; set; }

    /// <summary>True when the restaurant corrects the link of a setup it may still correct; false for a new connection.</summary>
    public bool IsCorrection { get; set; }
}

/// <summary>The restaurant's Yemeksepeti setup page: its steps, what it asked with, and its connection's controls.</summary>
public sealed class YemeksepetiConnectionPageViewModel
{
    public Guid ConnectionId { get; init; }

    /// <summary>The state the list shows, which decides the badge and the sentence under the title.</summary>
    public PlatformConnectionListState State { get; init; }

    public YemeksepetiLinkProblem? Problem { get; init; }

    /// <summary>The four steps; empty for a connection made before the setup flow.</summary>
    public IReadOnlyList<(YemeksepetiRestaurantStep Step, YemeksepetiStepState State)> Steps { get; init; } = [];

    /// <summary>What the restaurant gave; null for a connection made before the setup flow.</summary>
    public string? RestaurantReference { get; init; }

    public ReceivedAtTimeModel? RequestedAt { get; init; }

    public ReceivedAtTimeModel? LastOrderAt { get; init; }

    /// <summary>Whether the restaurant may correct its link or code now.</summary>
    public bool MayCorrect { get; init; }

    /// <summary>The store change card (WAS-347), once the setup is mapped; null before.</summary>
    public StoreChangeCardModel? StoreChange { get; init; }

    /// <summary>A connection made before WAS-328 that has not been moved to a setup yet.</summary>
    public bool IsLegacy => Steps.Count == 0;

    public bool IsConnected => Steps.Count > 0 && Steps.All(s => s.State == YemeksepetiStepState.Done);
}
