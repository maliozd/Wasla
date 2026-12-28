using Wasla.Application.Abstractions.PlatformConnections;
using Wasla.Application.PlatformConnections.Yemeksepeti;
using Wasla.Domain.Entities.Central;

namespace Wasla.Application.PlatformConnections;

/// <summary>
/// When a platform connection's store is locked (WAS-347, owner decisions of 2026-12-23 and 2026-12-24). After the first
/// connection the restaurant cannot change which store the connection is connected to; a store change is a request the
/// Wasla team applies or turns down in Central Admin. The credentials stay the restaurant's to edit: they say how Wasla
/// calls the provider, not which store is connected. Removing the connection and connecting the platform again stays
/// the restaurant's own step, with any store.
/// <list type="bullet">
/// <item>Trendyol GO (and every platform Wasla polls): from the first successful order check (<c>LastSuccessfulSync</c>),
/// which shows the store and supplier work. Until then the restaurant corrects a typing error itself.</item>
/// <item>Yemeksepeti: once the setup is mapped, that is from the moment the restaurant may no longer correct its link or
/// code (<see cref="YemeksepetiLinkRules.RestaurantMayCorrect"/>). A connection made before the setup flow has no setup
/// and offers no request.</item>
/// </list>
/// </summary>
public static class PlatformStoreLockRules
{
    /// <summary>The resource key of an edit refused because the connection's store is locked.</summary>
    public const string StoreLockedKey = "PlatformConnections.StoreLocked";

    /// <summary>Whether a polled connection's store is locked: after its first successful order check.</summary>
    public static bool IsPolledConnectionLocked(DateTime? lastSuccessfulSyncUtc) => lastSuccessfulSyncUtc is not null;

    /// <summary>Whether a Yemeksepeti connection's store is locked: once its setup is mapped.</summary>
    public static bool IsYemeksepetiLocked(YemeksepetiSetupState? setup) => setup is not null && !setup.RestaurantMayCorrect;
}

/// <summary>The limits and resource keys of a store change request (WAS-347).</summary>
public static class StoreChangeRequestRules
{
    public const int ReasonMaxLength = StoreChangeRequest.ReasonMaxLength;

    public const int DecisionNoteMaxLength = StoreChangeRequest.DecisionNoteMaxLength;

    /// <summary>The longest Trendyol GO store id the request accepts: the create form's limit.</summary>
    public const int StoreIdMaxLength = 100;

    public const int SupplierIdMaxLength = CreatePlatformConnectionCommandValidator.MaxSupplierIdLength;

    public const int ReferenceMaxLength = StoreChangeRequest.ReferenceMaxLength;
}
