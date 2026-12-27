using Wasla.Application.Orders;

namespace Wasla.Web.Models.Orders;

public static class OrderListUrlHelper
{
    /// <summary>The Orders list. "Back to orders" on an order's details only ever leads here.</summary>
    public const string ListPath = "/orders";

    private const int MaxReturnUrlLength = 2048;
    private const string RowAnchorPrefix = "order-";

    /// <summary>The id of an order's row on the list, which a return link names as its fragment.</summary>
    public static string RowAnchor(Guid orderId) => RowAnchorPrefix + orderId.ToString("D");

    /// <summary>
    /// The details link of a list row. It carries the list's own address (filters, search, sort, page and page size)
    /// and the row's anchor, so the details page can lead back to the same list at the same row.
    /// </summary>
    public static string BuildDetailsHref(string basePath, OrderFilterViewModel filters, Guid orderId)
    {
        var returnUrl = Build(basePath, filters) + "#" + RowAnchor(orderId);
        return $"/orders/details/{orderId:D}?returnUrl={Uri.EscapeDataString(returnUrl)}";
    }

    /// <summary>
    /// The "Back to orders" target of an order's details: the given address only when it is the local Orders list
    /// (<c>/orders</c>, optionally with a query and a row anchor), otherwise <c>/orders</c>. The path is fixed, so no
    /// other page or host can be reached through it; the query only selects filters the list validates itself, and a
    /// fragment is kept only when it names an order row.
    /// </summary>
    public static string ResolveReturnUrl(string? returnUrl)
    {
        if (string.IsNullOrEmpty(returnUrl) || returnUrl.Length > MaxReturnUrlLength)
            return ListPath;

        var hash = returnUrl.IndexOf('#');
        var pathAndQuery = hash < 0 ? returnUrl : returnUrl[..hash];
        var fragment = hash < 0 ? null : returnUrl[(hash + 1)..];

        if (!string.Equals(pathAndQuery, ListPath, StringComparison.Ordinal)
            && !pathAndQuery.StartsWith(ListPath + "?", StringComparison.Ordinal))
            return ListPath;

        foreach (var c in pathAndQuery)
        {
            if (char.IsControl(c) || char.IsWhiteSpace(c) || c == '\\')
                return ListPath;
        }

        var keepFragment = fragment is not null
            && fragment.StartsWith(RowAnchorPrefix, StringComparison.Ordinal)
            && Guid.TryParseExact(fragment[RowAnchorPrefix.Length..], "D", out _);

        return keepFragment ? pathAndQuery + "#" + fragment : pathAndQuery;
    }

    /// <summary>The list with another status filter (null for every status), back on page 1.</summary>
    public static string BuildWithStatus(string basePath, OrderFilterViewModel filters, Domain.Enums.OrderStatus? status) =>
        Build(basePath, FirstPageCopy(filters, status, filters.StartDate, filters.EndDate));

    /// <summary>The list with another date range, as if both dates were chosen by hand, back on page 1 (WAS-324).</summary>
    public static string BuildWithDates(string basePath, OrderFilterViewModel filters, DateOnly startDate, DateOnly endDate) =>
        Build(basePath, FirstPageCopy(filters, filters.Status, startDate, endDate));

    private static OrderFilterViewModel FirstPageCopy(
        OrderFilterViewModel filters, Domain.Enums.OrderStatus? status, DateOnly? startDate, DateOnly? endDate) => new()
        {
            Platform = filters.Platform,
            Status = status,
            StartDate = startDate,
            EndDate = endDate,
            Search = filters.Search,
            SortBy = filters.SortBy,
            SortDirection = filters.SortDirection,
            Page = 1,
            PageSize = filters.PageSize
        };

    public static string Build(
        string basePath,
        OrderFilterViewModel filters,
        int? page = null,
        string? sortBy = null,
        string? sortDirection = null)
    {
        var pairs = new List<KeyValuePair<string, string>>();

        if (filters.Platform.HasValue)
            pairs.Add(new("platform", filters.Platform.Value.ToString()));
        if (filters.Status.HasValue)
            pairs.Add(new("status", filters.Status.Value.ToString()));
        if (filters.StartDate.HasValue)
            pairs.Add(new("startDate", OrdersReceivedAtQueryRange.FormatWebDate(filters.StartDate.Value)));
        if (filters.EndDate.HasValue)
            pairs.Add(new("endDate", OrdersReceivedAtQueryRange.FormatWebDate(filters.EndDate.Value)));
        if (!string.IsNullOrWhiteSpace(filters.Search))
            pairs.Add(new("search", filters.Search.Trim()));

        pairs.Add(new("page", (page ?? filters.Page).ToString()));
        pairs.Add(new("pageSize", filters.PageSize.ToString()));
        pairs.Add(new("sortBy", sortBy ?? filters.SortBy));
        pairs.Add(new("sortDirection", sortDirection ?? filters.SortDirection));

        var query = pairs
            .Where(p => !string.IsNullOrWhiteSpace(p.Value))
            .Select(p => $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value)}")
            .ToList();

        return query.Count == 0 ? basePath : basePath + "?" + string.Join("&", query);
    }

    public static SortHeaderLink BuildSortHeaderLink(
        string basePath,
        OrderFilterViewModel filters,
        string sortBy,
        string title)
    {
        var currentBy = filters.SortBy;
        var currentDir = filters.SortDirection;

        var nextDir = "asc";
        if (string.Equals(currentBy, sortBy, StringComparison.OrdinalIgnoreCase))
        {
            nextDir = string.Equals(currentDir, "asc", StringComparison.OrdinalIgnoreCase) ? "desc" : "asc";
        }
        else
        {
            // Time columns start newest first.
            nextDir = sortBy is Wasla.Application.Orders.OrderListSort.OrderedAt or Wasla.Application.Orders.OrderListSort.ReceivedAt ? "desc" : "asc";
        }

        SortHeaderDirection? direction = null;
        if (string.Equals(currentBy, sortBy, StringComparison.OrdinalIgnoreCase))
        {
            direction = string.Equals(currentDir, "asc", StringComparison.OrdinalIgnoreCase)
                ? SortHeaderDirection.Ascending
                : SortHeaderDirection.Descending;
        }

        // Changing the sort keeps every filter, the search and the page size, and returns to page 1.
        var href = Build(basePath, filters, page: 1, sortBy: sortBy, sortDirection: nextDir);
        return new SortHeaderLink(href, title, direction);
    }
}

public enum SortHeaderDirection
{
    Ascending,
    Descending
}

/// <summary>A sortable column header. <see cref="Direction"/> is set only on the column the list is sorted by.</summary>
public sealed record SortHeaderLink(string Href, string Title, SortHeaderDirection? Direction)
{
    public bool IsActive => Direction.HasValue;

    /// <summary>The <c>aria-sort</c> value for the header cell, or null for a column the list is not sorted by.</summary>
    public string? AriaSort => Direction switch
    {
        SortHeaderDirection.Ascending => "ascending",
        SortHeaderDirection.Descending => "descending",
        _ => null
    };
}
