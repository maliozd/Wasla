using Wasla.Application.Abstractions.Admin;
using Wasla.Domain.Enums;

namespace Wasla.Web.Areas.Admin.Models;

/// <summary>Every restaurant's store change requests for the Wasla team (WAS-347), open ones first.</summary>
public sealed record AdminStoreChangeListViewModel(IReadOnlyList<AdminStoreChangeRequestRow> Requests);

/// <summary>One request with what applying it would do, and the decision while it is open.</summary>
public sealed record AdminStoreChangeDetailViewModel(AdminStoreChangeRequestRow Request, string? DeclineNote = null)
{
    public bool IsOpen => Request.Status == StoreChangeRequestStatus.Open;

    public bool IsYemeksepeti => Request.Platform == FoodPlatform.Yemeksepeti;
}
