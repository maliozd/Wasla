using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Wasla.Integrations.Diagnostics;

/// <summary>
/// Writes each exchange of a real provider HTTP client to its own file through <see cref="ProviderCaptureFileWriter"/>
/// while the capture is on: the time, the direction (<c>outgoing</c>), the client name, method, full address, the
/// request body, the status, the response content type and body, and the elapsed time or the error type. What is never
/// written is listed on <see cref="ProviderCaptureFileWriter"/>; this handler adds the form rule: the body of a form
/// request (the Yemeksepeti middleware login with the plugin password) is not read at all.
/// <para>
/// It never changes or fails an exchange: a body is buffered so the client can still read it.
/// </para>
/// </summary>
internal sealed class ProviderExchangeCaptureHandler(
    string clientName,
    ProviderCaptureFileWriter writer,
    TimeProvider time,
    ILogger<ProviderExchangeCaptureHandler> logger) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (!writer.IsActive)
            return await base.SendAsync(request, cancellationToken);

        var started = time.GetUtcNow();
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
            await WriteAsync(started, request, Record(started, request, url, form, requestBody, clock.ElapsedMilliseconds, null, null, ex.GetType().Name));
            throw;
        }

        var responseBody = await ReadAsync(response.Content, cancellationToken);
        await WriteAsync(started, request, Record(started, request, url, form, requestBody, clock.ElapsedMilliseconds, response, responseBody, null));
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
        ["capturedAtUtc"] = started.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
        ["direction"] = "outgoing",
        ["client"] = clientName,
        ["method"] = request.Method.Method,
        ["url"] = url,
        ["requestBody"] = form ? "[not captured: form request]" : ProviderCaptureFileWriter.Body(requestBody),
        ["status"] = response is null ? null : (int)response.StatusCode,
        ["responseContentType"] = response?.Content.Headers.ContentType?.ToString(),
        ["responseBody"] = ProviderCaptureFileWriter.Body(responseBody),
        ["elapsedMs"] = elapsedMs,
        ["error"] = error
    };

    private Task WriteAsync(DateTimeOffset started, HttpRequestMessage request, JsonObject record) =>
        writer.WriteAsync(started, clientName, request.Method.Method, record["status"]?.ToString() ?? "error", record);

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
}
