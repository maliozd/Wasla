namespace Wasla.Domain.Enums;

/// <summary>How a restaurant's own order numbers run (WAS-358). Stored as int; 0 is the default.</summary>
public enum OrderNumberingMode
{
    /// <summary>1, 2, 3 and so on, without a restart: a number belongs to one order for good.</summary>
    KeepCounting = 0,

    /// <summary>The numbers start from 1 every day at 05:00 Turkey time.</summary>
    RestartDaily = 1
}
