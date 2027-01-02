using Wasla.Application.Abstractions.Admin;
using Wasla.Application.Abstractions.OwnChannel;

namespace Wasla.Web.Areas.Admin.Models;

public sealed record AdminOwnChannelRequestsViewModel(IReadOnlyList<AdminOwnChannelRequest> Requests, DateTime NowUtc);

/// <param name="Missing">What kept the page from being published at the last press; null before one.</param>
/// <param name="Note">The reason as it was typed, when it was refused.</param>
public sealed record AdminOwnChannelRequestViewModel(
    AdminOwnChannelRequest Request, IReadOnlyList<OwnChannelProblem>? Missing = null, string? Note = null);
