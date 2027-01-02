using Wasla.Domain.Entities.Central;

namespace Wasla.Application.Abstractions.Couriers;

/// <summary>Lengths, lifetimes and limits of couriers and their connection codes (WAS-381).</summary>
public static class CourierLimits
{
    public const int NameLength = 120;

    /// <summary>A Turkish number without the country code, as <c>ContactPhoneNumber</c> stores it.</summary>
    public const int PhoneDigits = ContactMessageLimits.PhoneDigits;

    /// <summary>The digits a courier types when the QR code cannot be scanned.</summary>
    public const int CodeDigits = 6;

    /// <summary>What the QR code starts with, so the app tells it from any other QR code. The secret follows.</summary>
    public const string QrPrefix = "WASLA-KURYE:";

    public static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(30);

    /// <summary>The window in which wrong typed codes are counted.</summary>
    public static readonly TimeSpan TriesWindow = TimeSpan.FromMinutes(30);

    /// <summary>Wrong typed codes one client network may send in a window.</summary>
    public const int TriesPerNetwork = 5;

    /// <summary>
    /// Wrong typed codes all networks together may send in a window. Six digits are a million values, so this keeps the
    /// chance of guessing a waiting code small even from many networks at once. The QR code still works meanwhile.
    /// </summary>
    public const int TriesOfAllNetworks = 30;

    /// <summary>How long a courier can take back what they reported at the door. The platform hears of it only after that (owner's decision, WAS-428).</summary>
    public static readonly TimeSpan UndoTime = TimeSpan.FromSeconds(10);

    /// <summary>Packages one trip request may name. More than a courier carries.</summary>
    public const int PackagesPerTrip = 50;

    /// <summary>How long a trip that ended stays on the phone, for its summary.</summary>
    public static readonly TimeSpan EndedTripShownFor = TimeSpan.FromHours(12);
}
