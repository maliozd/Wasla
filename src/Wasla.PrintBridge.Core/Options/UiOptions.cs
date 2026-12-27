namespace Wasla.PrintBridge.Options;

public sealed class UiOptions
{
    public const string SectionName = "Ui";

    public string Language { get; set; } = string.Empty;

    /// <summary>One of <see cref="UiThemes"/>; anything else, also empty, means <see cref="UiThemes.System"/>.</summary>
    public string Theme { get; set; } = UiThemes.System;

    public bool StartWithWindows { get; set; } = true;

    public bool MinimizeToTray { get; set; } = true;

    /// <summary>A separate copy to change and then publish; every property is a value.</summary>
    public UiOptions Clone() => (UiOptions)MemberwiseClone();
}

/// <summary>Light or dark for the app's window and dialogs (WAS-361).</summary>
public static class UiThemes
{
    /// <summary>Follows the Windows app theme.</summary>
    public const string System = "system";
    public const string Light = "light";
    public const string Dark = "dark";

    public static readonly IReadOnlyList<string> All = [System, Light, Dark];

    public static bool IsKnown(string? theme) => theme is not null && All.Contains(theme, StringComparer.Ordinal);

    /// <summary>The saved value, or <see cref="System"/> for one this version does not know.</summary>
    public static string Normalize(string? theme) => IsKnown(theme) ? theme! : System;
}
