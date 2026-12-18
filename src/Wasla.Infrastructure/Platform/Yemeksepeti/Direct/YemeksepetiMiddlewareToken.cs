using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Wasla.Infrastructure.Platform.Yemeksepeti.Direct;

/// <summary>
/// Checks the JWT the Delivery Hero POS middleware sends in the Authorization header of every plugin request: signed
/// with HS512 under the plugin secret, with the claim <c>service: middleware</c>. An <c>exp</c> or <c>nbf</c> claim, when
/// present, is honoured with one minute of clock skew. Any other algorithm, <c>none</c> included, is refused.
/// </summary>
internal static class YemeksepetiMiddlewareToken
{
    private static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(1);

    public static bool IsValid(string? authorization, string secret, DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(authorization) || string.IsNullOrEmpty(secret))
            return false;

        const string scheme = "Bearer ";
        if (!authorization.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
            return false;

        var token = authorization[scheme.Length..].Trim();
        var parts = token.Split('.');
        if (parts.Length != 3 || parts.Any(p => p.Length == 0))
            return false;

        if (!TryDecode(parts[0], out var headerBytes) || !TryDecode(parts[1], out var payloadBytes) || !TryDecode(parts[2], out var signature))
            return false;

        try
        {
            using var header = JsonDocument.Parse(headerBytes);
            if (header.RootElement.ValueKind != JsonValueKind.Object
                || !header.RootElement.TryGetProperty("alg", out var alg)
                || alg.ValueKind != JsonValueKind.String
                || alg.GetString() != "HS512")
            {
                return false;
            }

            var expected = HMACSHA512.HashData(Encoding.UTF8.GetBytes(secret), Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]));
            if (!CryptographicOperations.FixedTimeEquals(expected, signature))
                return false;

            using var payload = JsonDocument.Parse(payloadBytes);
            var claims = payload.RootElement;
            if (claims.ValueKind != JsonValueKind.Object
                || !claims.TryGetProperty("service", out var service)
                || service.ValueKind != JsonValueKind.String
                || service.GetString() != "middleware")
            {
                return false;
            }

            if (claims.TryGetProperty("exp", out var exp)
                && (!TryGetTime(exp, out var expiresAt) || now - ClockSkew >= expiresAt))
            {
                return false;
            }

            if (claims.TryGetProperty("nbf", out var nbf)
                && (!TryGetTime(nbf, out var notBefore) || now + ClockSkew < notBefore))
            {
                return false;
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // A JWT NumericDate: seconds since the epoch, possibly with a fraction.
    private static bool TryGetTime(JsonElement value, out DateTimeOffset time)
    {
        time = default;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var seconds)
            || double.IsNaN(seconds) || seconds < 0 || seconds > 253402300799)
        {
            return false;
        }

        time = DateTimeOffset.UnixEpoch.AddSeconds(seconds);
        return true;
    }

    private static bool TryDecode(string base64Url, out byte[] bytes)
    {
        var text = base64Url.Replace('-', '+').Replace('_', '/');
        text = (text.Length % 4) switch
        {
            2 => text + "==",
            3 => text + "=",
            0 => text,
            _ => string.Empty
        };
        bytes = [];
        if (text.Length == 0)
            return false;
        try
        {
            bytes = Convert.FromBase64String(text);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
