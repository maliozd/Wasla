namespace Wasla.Application.Abstractions.Notifications;

public static class NotificationSoundOptions
{
    // A stored name keeps its file: replacing a sound reuses its name so saved settings stay valid.
    // bell3 was retired; a setting that still holds it reads as the default.
    public static readonly IReadOnlyList<string> AllowedNames =
        ["bell1", "bell2", "bell4", "bell5", "bell6", "bell7", "bell8"];
}

