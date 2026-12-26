using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Wasla.Application.Abstractions.PlatformConnections;
using Wasla.Application.PlatformConnections;
using Wasla.Domain.Enums;
using Wasla.Web.Models.Ui;

namespace Wasla.Web.Models.PlatformConnections;

/// <summary>
/// The store change card on a connection's page (WAS-347): shown once its store is locked, with the latest request's
/// status and, while one is open, its withdrawal.
/// </summary>
public sealed record StoreChangeCardModel(Guid ConnectionId, StoreChangeRequestView? Latest, ReceivedAtTimeModel? RequestedAt);

/// <summary>
/// The restaurant's store change request form (WAS-347). Trendyol GO asks for the new store id and, optionally, the new
/// supplier account number; Yemeksepeti asks for the new link or code. The connection comes from the route and the
/// tenant from the server-side context; the server checks every field again.
/// </summary>
public sealed class StoreChangeRequestFormViewModel
{
    [BindNever]
    public Guid ConnectionId { get; set; }

    [BindNever]
    public FoodPlatform Platform { get; set; }

    /// <summary>The current store id as the restaurant knows it; empty for Yemeksepeti, whose Remote ID is Wasla's.</summary>
    [BindNever]
    public string CurrentStoreId { get; set; } = string.Empty;

    [BindNever]
    public string? CurrentSupplierId { get; set; }

    /// <summary>Yemeksepeti: the link or code the current setup was made with.</summary>
    [BindNever]
    public string? CurrentReference { get; set; }

    [Display(Name = "PlatformConnections.StoreChange.NewStoreId")]
    [StringLength(StoreChangeRequestRules.StoreIdMaxLength, ErrorMessage = "Validation.StoreIdMaxLength")]
    public string? StoreId { get; set; }

    [Display(Name = "PlatformConnections.StoreChange.NewSupplierId")]
    [StringLength(StoreChangeRequestRules.SupplierIdMaxLength, ErrorMessage = "Validation.SupplierIdMaxLength")]
    public string? SupplierId { get; set; }

    [Display(Name = "PlatformConnections.StoreChange.NewReference")]
    [StringLength(StoreChangeRequestRules.ReferenceMaxLength, ErrorMessage = "PlatformConnections.Yemeksepeti.Error.TooLong")]
    public string? RestaurantReference { get; set; }

    [Display(Name = "PlatformConnections.StoreChange.Reason")]
    [StringLength(StoreChangeRequestRules.ReasonMaxLength, ErrorMessage = "PlatformConnections.StoreChange.Error.ReasonTooLong")]
    public string? Reason { get; set; }

    public bool IsYemeksepeti => Platform == FoodPlatform.Yemeksepeti;
}
