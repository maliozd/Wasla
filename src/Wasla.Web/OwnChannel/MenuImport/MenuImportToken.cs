using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Wasla.Application.OwnChannel.MenuImport;

namespace Wasla.Web.OwnChannel.MenuImport;

/// <summary>
/// Carries the list as it was read through the review page (WAS-425, WAS-426). Nothing is stored on the server before the
/// restaurant approves, so the page brings the list back, sealed for its tenant and the person who read it: the browser can
/// neither change it nor bring another restaurant's, and whoever signs in next in the same browser cannot open what it kept
/// (menu-import-kept.js). It survives a restart of Web and needs no clean-up.
/// </summary>
public sealed class MenuImportToken(IDataProtectionProvider dataProtection)
{
    /// <summary>A longer one would not fit in a form field (ASP.NET Core's limit is 4 MiB).</summary>
    public const int MaxLength = 3_000_000;

    private static readonly JsonSerializerOptions Json = new() { IgnoreReadOnlyProperties = true };

    /// <summary>The token, or null when the list holds too much text for the page.</summary>
    public string? Seal(Guid tenantId, Guid userId, MenuImportList list)
    {
        using var packed = new MemoryStream();
        using (var brotli = new BrotliStream(packed, CompressionLevel.Optimal, leaveOpen: true))
            JsonSerializer.Serialize(brotli, list, Json);

        var token = WebEncoders.Base64UrlEncode(Protector(tenantId, userId).Protect(packed.ToArray()));
        return token.Length <= MaxLength ? token : null;
    }

    /// <summary>The list, or null when the token is not this tenant's and this person's, was changed or can no longer be read.</summary>
    public MenuImportList? Open(Guid tenantId, Guid userId, string? token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > MaxLength)
            return null;

        try
        {
            using var packed = new MemoryStream(Protector(tenantId, userId).Unprotect(WebEncoders.Base64UrlDecode(token)));
            using var brotli = new BrotliStream(packed, CompressionMode.Decompress);
            return JsonSerializer.Deserialize<MenuImportList>(brotli, Json);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private IDataProtector Protector(Guid tenantId, Guid userId) =>
        dataProtection.CreateProtector("Wasla.OwnChannel.MenuImport.v1", tenantId.ToString("N"), userId.ToString("N"));
}
