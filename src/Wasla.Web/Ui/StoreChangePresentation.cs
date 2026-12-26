using Wasla.Application.Abstractions.Admin;
using Wasla.Application.Abstractions.PlatformConnections;
using Wasla.Domain.Enums;

namespace Wasla.Web.Ui;

/// <summary>
/// How the restaurant's connection pages and Central Admin word a store change request (WAS-347): resource keys and a
/// colour family only. Who may ask and what applying does are decided in Application and Infrastructure.
/// </summary>
public static class StoreChangePresentation
{
    private const string Prefix = "PlatformConnections.StoreChange.";
    private const string AdminPrefix = "Admin.StoreChanges.";

    /// <summary>The restaurant's request page for a connection.</summary>
    public static string RequestUrl(Guid connectionId) => $"/platform-connections/{connectionId}/store-change";

    public static string WithdrawUrl(Guid connectionId) => $"/platform-connections/{connectionId}/store-change/withdraw";

    /// <summary>The line about the latest decided request on the connection's page: its key and its tone.</summary>
    public static (string Key, string Tone) LastDecision(StoreChangeRequestStatus status) => status switch
    {
        StoreChangeRequestStatus.Applied => (Prefix + "Last.Applied", "success"),
        StoreChangeRequestStatus.Declined => (Prefix + "Last.Declined", "danger"),
        _ => (Prefix + "Last.Withdrawn", "neutral")
    };

    /// <summary>The message for a refused request, by error; null for <see cref="StoreChangeRequestError.Invalid"/>, which names its own key.</summary>
    public static string? ErrorKey(StoreChangeRequestError error) => error switch
    {
        StoreChangeRequestError.NotLocked => Prefix + "Error.NotLocked",
        StoreChangeRequestError.AlreadyOpen => Prefix + "Error.AlreadyOpen",
        StoreChangeRequestError.SameStore => Prefix + "Error.SameStore",
        StoreChangeRequestError.NoOpenRequest => Prefix + "Error.NotOpen",
        _ => null
    };

    /// <summary>Central Admin: a status's label and Bootstrap badge.</summary>
    public static (string LabelKey, string BadgeCss) AdminStatus(StoreChangeRequestStatus status) => status switch
    {
        StoreChangeRequestStatus.Open => (AdminPrefix + "Status.Open", "text-bg-warning"),
        StoreChangeRequestStatus.Applied => (AdminPrefix + "Status.Applied", "text-bg-success"),
        StoreChangeRequestStatus.Declined => (AdminPrefix + "Status.Declined", "text-bg-danger"),
        _ => (AdminPrefix + "Status.Withdrawn", "text-bg-secondary")
    };

    /// <summary>Central Admin: the message after applying or turning down.</summary>
    public static string AdminResultKey(AdminStoreChangeResult result, FoodPlatform platform, bool applying) => result switch
    {
        AdminStoreChangeResult.Done when applying && platform == FoodPlatform.Yemeksepeti => AdminPrefix + "Done.AppliedYemeksepeti",
        AdminStoreChangeResult.Done when applying => AdminPrefix + "Done.Applied",
        AdminStoreChangeResult.Done => AdminPrefix + "Done.Declined",
        AdminStoreChangeResult.NotOpen => AdminPrefix + "Error.NotOpen",
        AdminStoreChangeResult.ConnectionGone => AdminPrefix + "Error.ConnectionGone",
        AdminStoreChangeResult.StoreMoved => AdminPrefix + "Error.StoreMoved",
        AdminStoreChangeResult.NoteRequired => AdminPrefix + "Error.NoteRequired",
        AdminStoreChangeResult.NoteTooLong => AdminPrefix + "Error.NoteTooLong",
        _ => AdminPrefix + "Error.NotOpen"
    };

    /// <summary>Every resource key these screens can render from the mappings above, for the culture parity tests.</summary>
    public static IEnumerable<string> ResourceKeys()
    {
        var statuses = Enum.GetValues<StoreChangeRequestStatus>();
        var decisions = statuses.Select(s => LastDecision(s).Key);
        var errors = Enum.GetValues<StoreChangeRequestError>().Select(ErrorKey).OfType<string>();
        var admin = statuses.Select(s => AdminStatus(s).LabelKey);
        var results = Enum.GetValues<AdminStoreChangeResult>()
            .SelectMany(r => new[] { FoodPlatform.TrendyolYemek, FoodPlatform.Yemeksepeti }
                .SelectMany(p => new[] { AdminResultKey(r, p, true), AdminResultKey(r, p, false) }));
        return decisions.Concat(errors).Concat(admin).Concat(results).Distinct();
    }
}
