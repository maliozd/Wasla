using System.Security.Cryptography;
using System.Text;
using Wasla.Application.Abstractions.Couriers;
using Wasla.Infrastructure.Security;

namespace Wasla.Infrastructure.Couriers;

/// <summary>
/// Makes and hashes courier connection codes and phone tokens (WAS-381). The QR secret and the token are 256-bit random
/// values with a SHA-256 hash, as in Print Bridge setup (<see cref="PrintBridgeSetupCode"/>). The six digits are few enough
/// to try them all, so their hash is keyed.
/// </summary>
internal sealed class CourierCodes(byte[] key)
{
    private const string Purpose = "wasla/courier-connection-code/v1";

    /// <summary>The key every process with the same master key derives.</summary>
    public static CourierCodes FromMasterKey() => new(AesSecretManager.DeriveKey(Purpose));

    public static string NewSecret() => PrintBridgeSetupCode.Generate();

    public static string NewDigits()
    {
        var limit = (int)Math.Pow(10, CourierLimits.CodeDigits);
        return RandomNumberGenerator.GetInt32(limit).ToString($"D{CourierLimits.CodeDigits}", System.Globalization.CultureInfo.InvariantCulture);
    }

    public static string HashSecret(string secret) => PrintBridgeSetupCode.Hash(secret);

    public byte[] HashDigits(string digits) => Hash("digits|" + digits);

    /// <summary>The key of a counter of wrong tries: one network's, or with null the one of all networks.</summary>
    public byte[] TriesKey(string? clientNetwork) => Hash(clientNetwork is null ? "all" : "network|" + clientNetwork);

    /// <summary>The secret in the text of a QR code, or null when the text is not one of Wasla's.</summary>
    public static string? SecretOf(string code) =>
        code.StartsWith(CourierLimits.QrPrefix, StringComparison.Ordinal) && code.Length > CourierLimits.QrPrefix.Length
            ? code[CourierLimits.QrPrefix.Length..]
            : null;

    /// <summary>The six digits, typed with or without spaces, or null when it is anything else.</summary>
    public static string? DigitsOf(string code)
    {
        var digits = string.Concat(code.Where(c => !char.IsWhiteSpace(c)));
        return digits.Length == CourierLimits.CodeDigits && digits.All(char.IsAsciiDigit) ? digits : null;
    }

    private byte[] Hash(string value) => HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(value));
}
