using System.Text.RegularExpressions;

namespace Wasla.Application.Tours;

/// <summary>
/// The key format of <see cref="Abstractions.Tours.IUserProductTourService"/>: a lower-case name and its version, for
/// example <c>live-screen-intro:v1</c>. The screens that wrote these rows are gone; the per-user record stays.
/// </summary>
public static class ProductTourKeys
{
    public static bool IsStorable(string? tourKey) =>
        tourKey is not null
        && Regex.IsMatch(tourKey, "^[a-z0-9-]{1,48}:v[1-9][0-9]{0,2}$");
}
