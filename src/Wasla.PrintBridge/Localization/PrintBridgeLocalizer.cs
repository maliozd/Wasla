using System.Globalization;
using System.Reflection;
using System.Resources;
using Wasla.PrintBridge.Configuration;
using Wasla.PrintBridge.Models;

namespace Wasla.PrintBridge.Localization;

public sealed class PrintBridgeLocalizer
{
    private static readonly ResourceManager ResourceManager = new(
        "Wasla.PrintBridge.Resources.PrintBridgeResources",
        Assembly.GetExecutingAssembly());

    private readonly PrintBridgeCultureService _cultureService;

    public PrintBridgeLocalizer(PrintBridgeCultureService cultureService) =>
        _cultureService = cultureService;

    public string this[string key] => GetString(key);

    public string GetString(string key, params object[] args)
    {
        var format = ResourceManager.GetString(key, _cultureService.CurrentCulture)
            ?? ResourceManager.GetString(key, CultureInfo.GetCultureInfo(SupportedCultures.Default))
            ?? key;

        return args.Length > 0
            ? string.Format(_cultureService.CurrentCulture, format, args)
            : format;
    }

    public string GetTrayIconState(TrayIconState state) => state switch
    {
        TrayIconState.Printing => GetString("Status.Printing"),
        TrayIconState.Polling => GetString("Status.Polling"),
        TrayIconState.Connected => GetString("Status.Connected"),
        TrayIconState.ConnectionLost => GetString("Status.ConnectionLost"),
        _ => GetString("Status.ConnectionLost")
    };

    public string GetTrayTooltip(TrayIconState state, string productName) => state switch
    {
        TrayIconState.Printing => GetString("Tray.Tooltip.Printing", productName),
        TrayIconState.Polling => GetString("Tray.Tooltip.Polling", productName),
        TrayIconState.Connected => GetString("Tray.Tooltip.Connected", productName),
        TrayIconState.ConnectionLost => GetString("Tray.Tooltip.ConnectionLost", productName),
        _ => productName
    };

    public string GetPlatform(string? platform)
    {
        if (string.IsNullOrWhiteSpace(platform))
            return GetString("Common.Dash");

        var key = $"Platform.{platform}";
        var localized = ResourceManager.GetString(key, _cultureService.CurrentCulture)
            ?? ResourceManager.GetString(key, CultureInfo.GetCultureInfo(SupportedCultures.Default));
        return localized ?? platform;
    }

    /// <summary>The platform's short name where the full one does not fit, or empty when the platform is not known.</summary>
    public string GetShortPlatform(string? platform)
    {
        if (string.IsNullOrWhiteSpace(platform))
            return string.Empty;

        return ResourceManager.GetString($"Platform.{platform}.Short", _cultureService.CurrentCulture) ?? GetPlatform(platform);
    }

    /// <summary>
    /// <paramref name="count"/> with its noun in the language's own plural form (the CLDR rules for whole numbers), from
    /// <c>{key}.One</c>, <c>.Few</c>, <c>.Many</c> and <c>.Other</c>. A language without a form repeats another one.
    /// </summary>
    public string GetPlural(string key, int count) =>
        GetString($"{key}.{PluralForm(_cultureService.CurrentCulture.Name, count)}", count);

    private static string PluralForm(string culture, int count)
    {
        var tens = count % 100;
        var ones = count % 10;
        return culture switch
        {
            SupportedCultures.English => count == 1 ? "One" : "Other",
            SupportedCultures.Russian => tens is >= 11 and <= 14 ? "Many"
                : ones == 1 ? "One"
                : ones is >= 2 and <= 4 ? "Few"
                : "Many",
            SupportedCultures.Arabic => count == 1 ? "One"
                : tens is >= 3 and <= 10 ? "Few"
                : tens >= 11 ? "Many"
                : "Other",
            _ => "Other"
        };
    }

    public string GetRuntimeIssueTitle(PrintBridgeRuntimeIssue issue)
    {
        if (issue.Code == PrintBridgeRuntimeIssueCode.Unexpected)
            return GetString("ConnectionStatus.Error");

        var key = issue.EffectiveTitleResourceKey;
        if (!string.IsNullOrWhiteSpace(key))
            return GetString(key, issue.Args ?? []);

        return GetRuntimeIssueDetail(issue);
    }

    public string GetRuntimeIssueDetail(PrintBridgeRuntimeIssue issue)
    {
        if (issue.Code == PrintBridgeRuntimeIssueCode.Unexpected)
            return string.IsNullOrWhiteSpace(issue.RawMessage)
                ? GetString("ConnectionStatus.Error")
                : issue.RawMessage;

        var key = issue.EffectiveDetailResourceKey;
        if (string.IsNullOrWhiteSpace(key))
            return GetString("ConnectionStatus.Error");

        return GetString(key, issue.Args ?? []);
    }

    public string GetRuntimeIssue(PrintBridgeRuntimeIssue issue) => GetRuntimeIssueDetail(issue);

    public string GetPrinterHealthStatus(PrinterHealthStatus status) => status switch
    {
        PrinterHealthStatus.Ready => GetString("PrinterStatus.Ready"),
        PrinterHealthStatus.NotConfigured => GetString("PrinterStatus.NotConfigured"),
        PrinterHealthStatus.NotFound => GetString("PrinterStatus.NotFound"),
        PrinterHealthStatus.DryRun => GetString("PrinterStatus.DryRun"),
        PrinterHealthStatus.Offline => GetString("PrinterStatus.Offline"),
        PrinterHealthStatus.Paused => GetString("PrinterStatus.Paused"),
        PrinterHealthStatus.Error => GetString("PrinterStatus.Error"),
        _ => GetString("PrinterStatus.NotConfigured")
    };

    public string GetPrintHistoryFilter(PrintHistoryDateFilter filter) => filter switch
    {
        PrintHistoryDateFilter.Today => GetString("PrintHistory.Filter.Today"),
        PrintHistoryDateFilter.Last7Days => GetString("PrintHistory.Filter.Last7Days"),
        PrintHistoryDateFilter.Last30Days => GetString("PrintHistory.Filter.Last30Days"),
        _ => GetString("PrintHistory.Filter.Today")
    };

    public string GetReprintMessage(string messageKey) => messageKey switch
    {
        "PrintBridge.ReprintCreated" or "Reprint.Created" => GetString("Reprint.Created"),
        "PrintBridge.ReprintFailed" or "Reprint.Failed" => GetString("Reprint.Failed"),
        "PrintBridge.ReprintAlreadyPending" or "Reprint.AlreadyPending" => GetString("Reprint.AlreadyPending"),
        "PrintBridge.ReprintOrderNotFound" or "Reprint.OrderNotFound" => GetString("Reprint.OrderNotFound"),
        "PrintBridge.ReprintJobNotFound" or "Reprint.JobNotFound" => GetString("Reprint.JobNotFound"),
        "PrintBridge.ReprintNotAllowed" or "Reprint.NotAllowed" => GetString("Reprint.NotAllowed"),
        _ => GetString("Reprint.Failed")
    };

    public static string GetStringForCulture(string key, string cultureName, params object[] args)
    {
        var culture = SupportedCultures.GetCultureInfo(cultureName);
        var format = ResourceManager.GetString(key, culture)
            ?? ResourceManager.GetString(key, CultureInfo.GetCultureInfo(SupportedCultures.Default))
            ?? key;

        return args.Length > 0 ? string.Format(culture, format, args) : format;
    }
}
