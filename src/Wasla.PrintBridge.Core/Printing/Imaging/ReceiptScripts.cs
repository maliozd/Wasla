using System.Text;

namespace Wasla.PrintBridge.Printing.Imaging;

internal static class ReceiptScripts
{
    /// <summary>
    /// Whether a text's first letter is Hebrew, Arabic or of another script written from right to left; null for a text
    /// without a letter. Digits and signs do not decide a direction.
    /// </summary>
    public static bool? FirstLetterIsRightToLeft(string text)
    {
        foreach (var rune in text.EnumerateRunes())
        {
            if (Rune.IsLetter(rune))
                return rune.Value is >= 0x0590 and <= 0x08FF or >= 0xFB1D and <= 0xFDFF or >= 0xFE70 and <= 0xFEFF or >= 0x10800 and <= 0x10FFF or >= 0x1E800 and <= 0x1EFFF;
        }

        return null;
    }
}
