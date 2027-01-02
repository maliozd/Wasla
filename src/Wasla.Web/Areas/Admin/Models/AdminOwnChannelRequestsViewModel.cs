using Wasla.Application.Abstractions.Admin;
using Wasla.Application.Abstractions.OwnChannel;

namespace Wasla.Web.Areas.Admin.Models;

public sealed record AdminOwnChannelRequestsViewModel(IReadOnlyList<OwnChannelRequestRow> Requests, DateTime NowUtc);

/// <param name="Page">The business's order page as its own database has it; null when it could not be read.</param>
public sealed record AdminOwnChannelRightViewModel(TenantOperationsDetail Detail, TenantOwnChannelPage? Page);
