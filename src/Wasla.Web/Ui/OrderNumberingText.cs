using System.Globalization;
using Microsoft.Extensions.Localization;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Time;

namespace Wasla.Web.Ui;

/// <summary>What Order settings says about a chosen order numbering that has not started yet (WAS-358).</summary>
public static class OrderNumberingText
{
    /// <summary>When the new choice starts to apply, in Turkey time; null while no change is waiting.</summary>
    public static string? Pending(TenantOrderSettingsResult settings, IStringLocalizer localizer)
    {
        if (settings.OrderNumberingChangesAtUtc is not { } changesAt)
            return null;

        var local = TimeZoneInfo.ConvertTimeFromUtc(
            DateTime.SpecifyKind(changesAt, DateTimeKind.Utc), TimeZoneHelper.ResolveTurkeyTimeZone());
        return string.Format(
            CultureInfo.CurrentCulture,
            localizer["Settings.OrderNumbering.Pending"].Value,
            local.ToString("g", CultureInfo.CurrentCulture));
    }
}
