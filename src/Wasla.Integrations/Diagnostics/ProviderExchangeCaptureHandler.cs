using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Wasla.Integrations.Diagnostics;

/// <summary>
/// Writes each exchange of a real provider HTTP client to its own JSON file while
/// <see cref="ProviderExchangeCaptureOptions"/> is active: the time, client name, method, full address, the request body,
/// the status, the response content type and body, and the elapsed time or the error type.
/// <para>
/// Never written: any request or response header (the Authorization value and the Trendyol GO executor included), the
/// body of a form request (the Yemeksepeti middleware login with the plugin password), and the values of
/// <c>access_token</c>, <c>refresh_token</c> and <c>id_token</c> in a JSON response. Order data and callback addresses are
/// written as they are: the files are for the owner and stay on the server until fetched and deleted.
/// </para>
/// <para>
/// It never changes or fails an exchange: a body is buffered so the client can still read it, and a file that cannot
/// be written is logged as a warning with the error type only.
/// </para>
/// </summary>
internal sealed class ProviderExchangeCaptureHandler(
    string clientName,
    IOptions<ProviderExchangeCaptureOptions> options,
    TimeProvider time,
    ILogger<ProviderExchangeCaptureHandler> logger) : DelegatingHandler
{
    /// <summary>The most characters of one body that a file keeps.</summary>
    internal const int MaximumBodyCharacters = 1024 * 1024;

    private static readonly HashSet<string> TokenProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        "access_token", "refresh_token", "id_token"
    };

    private static readonly JsonSerializerOptions FileJson = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var started = time.GetUtcNow();
        if (!settings.IsActiveAt(started))
            return await base.SendAsync(request, cancellationToken);

        // Taken before sending: an inner handler may still change the request.
        var url = request.RequestUri?.AbsoluteUri;
        var form = request.Content is FormUrlEncodedContent;
        var requestBody = form ? null : await ReadAsync(request.Content, cancellationToken);
        var clock = Stopwatch.StartNew();
        HttpResponseMessage response;
        try
        {
            response = await base.SendAsync(request, cancellationToken);
        }
        catch (Exception ex)
        {
            await WriteAsync(settings, started, Record(started, request, url, form, requestBody, clock.ElapsedMilliseconds, null, null, ex.GetType().Name));
            throw;
        }

        var responseBody = await ReadAsync(response.Content, cancellationToken);
        await WriteAsync(settings, started, Record(started, request, url, form, requestBody, clock.ElapsedMilliseconds, response, responseBody, null));
        return response;
    }

    private JsonObject Record(
        DateTimeOffset started,
        HttpRequestMessage request,
        string? url,
        bool form,
        string? requestBody,
        long elapsedMs,
        HttpResponseMessage? response,
        string? responseBody,
        string? error) => new()
    {
        ["capturedAtUtc"] = started.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
        ["client"] = clientName,
        ["method"] = request.Method.Method,
        ["url"] = url,
        ["requestBody"] = form ? "[not captured: form request]" : Body(requestBody),
        ["status"] = response is null ? null : (int)response.StatusCode,
        ["responseContentType"] = response?.Content.Headers.ContentType?.ToString(),
        ["responseBody"] = Body(responseBody),
        ["elapsedMs"] = elapsedMs,
        ["error"] = error
    };

    /// <summary>The body as JSON when it parses, with token values replaced; otherwise as text.</summary>
    private static JsonNode? Body(string? text)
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

    private async Task<string?> ReadAsync(HttpContent? content, CancellationToken ct)
    {
        if (content is null)
            return null;
        try
        {
            await content.LoadIntoBufferAsync();
            return await content.ReadAsStringAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Provider exchange capture could not read a body. Client={Client} Error={Error}", clientName, ex.GetType().Name);
            return "[not captured: body could not be read]";
        }
    }

    private async Task WriteAsync(ProviderExchangeCaptureOptions settings, DateTimeOffset started, JsonObject record)
    {
        try
        {
            var folder = Path.GetFullPath(settings.Directory);
            Directory.CreateDirectory(folder);
            var status = record["status"]?.ToString() ?? "error";
            var stamp = started.UtcDateTime.ToString("yyyyMMdd-HHmmss-fff", System.Globalization.CultureInfo.InvariantCulture);
            var name = $"{stamp}-{clientName}-{record["method"]}-{status}-{Guid.NewGuid().ToString("N")[..8]}.json";
            await using var file = new FileStream(Path.Combine(folder, name), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await file.WriteAsync(Encoding.UTF8.GetBytes(record.ToJsonString(FileJson) + "\n"));
        }
        catch (Exception ex)
        {
            logger.LogWarning("Provider exchange capture could not write a file. Client={Client} Error={Error}", clientName, ex.GetType().Name);
        }
    }
}
