using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Wasla.Integrations.Diagnostics;

/// <summary>
/// Writes the provider capture files while <see cref="ProviderExchangeCaptureOptions"/> is active, one JSON file per
/// exchange in a subfolder per UTC day, and deletes the days older than <see cref="ProviderExchangeCaptureOptions.RetentionDays"/>.
/// Two sources use it: <see cref="ProviderExchangeCaptureHandler"/> for the requests Wasla sends to a provider, and the
/// Api's webhook capture for the provider requests Wasla receives.
/// <para>
/// Never written, by either source: any request or response header (the <c>Authorization</c> value, the Trendyol GO
/// executor and the webhook secrets included), the body of a form request (the Yemeksepeti middleware login with the
/// plugin password), and the values of <c>access_token</c>, <c>refresh_token</c> and <c>id_token</c> in a JSON body.
/// Order data and callback addresses are written as they are: the files hold order customers' names, phones and
/// addresses and order tokens, are for the owner, and are deleted after the retention.
/// </para>
/// <para>
/// It never fails an exchange: a file that cannot be written, or a day that cannot be deleted, is logged as a warning
/// with the error type only.
/// </para>
/// </summary>
public sealed class ProviderCaptureFileWriter(
    IOptions<ProviderExchangeCaptureOptions> options,
    TimeProvider time,
    ILogger<ProviderCaptureFileWriter> logger)
{
    /// <summary>The most characters of one body that a file keeps.</summary>
    public const int MaximumBodyCharacters = 1024 * 1024;

    /// <summary>How often writing also deletes the expired days; the Infrastructure cleanup does it hourly as well.</summary>
    internal static readonly TimeSpan CleanupInterval = TimeSpan.FromHours(1);

    private const string DayFormat = "yyyy-MM-dd";

    /// <summary>Added to a file's name while it is being written; it is renamed to <c>.json</c> when complete.</summary>
    internal const string PartialSuffix = ".partial";

    private static readonly HashSet<string> TokenProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        "access_token", "refresh_token", "id_token"
    };

    private static readonly JsonSerializerOptions FileJson = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private long _nextCleanupTicks;

    /// <summary>True while a folder is configured.</summary>
    public bool IsActive => options.Value.IsActive;

    /// <summary>A body for a file: JSON when it parses, with token values replaced; otherwise text, at most 1 MiB.</summary>
    public static JsonNode? Body(string? text)
    {
        if (text is null)
            return null;
        var truncated = text.Length > MaximumBodyCharacters;
        if (truncated)
            text = text[..MaximumBodyCharacters];

        if (!truncated)
        {
            try
            {
                if (JsonNode.Parse(text) is { } node)
                {
                    Redact(node);
                    return node;
                }
            }
            catch (JsonException)
            {
            }
        }

        return truncated ? text + "\n[truncated]" : text;
    }

    /// <summary>
    /// Writes <paramref name="record"/> as one file in the folder of <paramref name="at"/>'s UTC day. The name starts with
    /// the time, then <paramref name="source"/>, the method and the status, so a folder listing reads like a log. The
    /// file is written under a temporary name and renamed once complete, so a <c>.json</c> file is never half written.
    /// </summary>
    public async Task WriteAsync(DateTimeOffset at, string source, string method, string status, JsonObject record)
    {
        var settings = options.Value;
        if (!settings.IsActive)
            return;

        string? partial = null;
        try
        {
            var day = Path.Combine(Path.GetFullPath(settings.Directory), at.UtcDateTime.ToString(DayFormat, CultureInfo.InvariantCulture));
            Directory.CreateDirectory(day);
            var stamp = at.UtcDateTime.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
            var path = Path.Combine(day, $"{stamp}-{Safe(source)}-{Safe(method)}-{Safe(status)}-{Guid.NewGuid().ToString("N")[..8]}.json");
            partial = path + PartialSuffix;
            await using (var file = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await file.WriteAsync(Encoding.UTF8.GetBytes(record.ToJsonString(FileJson) + "\n"));

            File.Move(partial, path);
            partial = null;
        }
        catch (Exception ex)
        {
            logger.LogWarning("Provider capture could not write a file. Source={Source} Error={Error}", source, ex.GetType().Name);
        }
        finally
        {
            if (partial is not null)
                TryDelete(partial);
        }

        var now = time.GetUtcNow();
        var due = Interlocked.Read(ref _nextCleanupTicks);
        if (now.UtcTicks >= due && Interlocked.CompareExchange(ref _nextCleanupTicks, (now + CleanupInterval).UtcTicks, due) == due)
            DeleteExpired();
    }

    /// <summary>
    /// Deletes the day folders older than the retention: with 30 days, today and the 29 days before it stay. Only
    /// folders named as a day are touched. Returns how many were deleted; never throws.
    /// </summary>
    public int DeleteExpired()
    {
        var settings = options.Value;
        if (!settings.IsActive)
            return 0;

        var root = Path.GetFullPath(settings.Directory);
        if (!Directory.Exists(root))
            return 0;

        var oldestKept = time.GetUtcNow().UtcDateTime.Date.AddDays(1 - settings.RetentionDays);
        string[] folders;
        try
        {
            folders = Directory.GetDirectories(root);
        }
        catch (Exception ex)
        {
            logger.LogWarning("Provider capture could not list its days. Error={Error}", ex.GetType().Name);
            return 0;
        }

        var deleted = 0;
        foreach (var folder in folders)
        {
            if (!DateTime.TryParseExact(Path.GetFileName(folder), DayFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                || day >= oldestKept)
            {
                continue;
            }

            try
            {
                Directory.Delete(folder, recursive: true);
                deleted++;
            }
            catch (Exception ex)
            {
                logger.LogWarning("Provider capture could not delete an expired day. Error={Error}", ex.GetType().Name);
            }
        }

        if (deleted > 0)
            logger.LogInformation("Provider capture deleted expired days. Days={Days}", deleted);
        return deleted;
    }

    private static void Redact(JsonNode node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var name in obj.Select(p => p.Key).ToArray())
                {
                    if (TokenProperties.Contains(name))
                        obj[name] = "[redacted]";
                    else if (obj[name] is { } child)
                        Redact(child);
                }
                break;
            case JsonArray array:
                foreach (var item in array)
                {
                    if (item is not null)
                        Redact(item);
                }
                break;
        }
    }

    /// <summary>A file-name part: letters, digits, dot, dash and underscore; anything else becomes a dash.</summary>
    private static string Safe(string value)
    {
        var chars = value.Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '-').ToArray();
        return chars.Length == 0 ? "none" : new string(chars);
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception)
        {
            // The day folder is deleted with the retention; a left-over partial file goes with it.
        }
    }
}
