using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.Extensions.Logging;
using Wasla.Infrastructure.Platform.Yemeksepeti.Direct;
using Wasla.Integrations.Diagnostics;

namespace Wasla.Infrastructure.Diagnostics;

/// <summary>
/// The incoming half of the provider capture (2026-12-24): while the capture is on, each request to a provider webhook
/// path (<c>/webhooks/...</c>, and the older <c>/api/webhooks/...</c>) becomes one file through
/// <see cref="ProviderCaptureFileWriter"/>: the time, the direction (<c>incoming</c>), the source (the provider's path
/// segment), method, address, the request body, the answer's status and body, and the elapsed time or the error type.
/// What is never written is listed on <see cref="ProviderCaptureFileWriter"/>; in particular no header is written, so
/// the middleware tokens and webhook secrets never reach a file. Wasla's own check of its public address (WAS-344) is no
/// provider request and is left out.
/// </summary>
/// <remarks>
/// <para>
/// The request body is written only when the endpoint read it itself, that is when the caller passed the endpoint's
/// own checks (switch, secret, size limit). A refused request is written without its body, so an anonymous caller
/// cannot store data through it, and the endpoint's own size limit still applies because the body is only buffered as
/// the endpoint reads it. An endpoint that reads a body and finds that it is about no restaurant on Wasla keeps it out of
/// the file with <see cref="LeaveBodyOut"/>.
/// </para>
/// <para>
/// The answer is collected in memory and then sent on unchanged; webhook answers are small. The file is written after
/// the answer has been sent, so neither the provider nor the work that follows the answer waits for it, and a file that
/// cannot be written changes nothing.
/// </para>
/// </remarks>
public sealed class ProviderWebhookCaptureMiddleware(RequestDelegate next, ProviderCaptureFileWriter writer, TimeProvider time)
{
    /// <summary>
    /// A webhook body is buffered in memory up to this size, so a request with order data is never spilled to a
    /// temporary file; the receivers' own limits are below it.
    /// </summary>
    internal const int InMemoryBufferBytes = 1024 * 1024;

    private static readonly PathString[] WebhookRoots = [new("/webhooks"), new("/api/webhooks")];

    private static readonly object BodyLeftOutKey = new();

    /// <summary>
    /// Keeps this request's body out of the capture: it may hold the order of another business's customer (WAS-175). An
    /// endpoint calls it before it reads the body, so a failure on the way leaves the body out too.
    /// </summary>
    public static void LeaveBodyOut(HttpContext context) => context.Items[BodyLeftOutKey] = BodyLeftOutKey;

    /// <summary>Takes <see cref="LeaveBodyOut"/> back, once the endpoint knows that the body is about a restaurant on Wasla.</summary>
    public static void KeepBody(HttpContext context) => context.Items.Remove(BodyLeftOutKey);

    public async Task InvokeAsync(HttpContext context, ILogger<ProviderWebhookCaptureMiddleware> logger)
    {
        if (!writer.IsActive || Source(context.Request.Path) is not { } source)
        {
            await next(context);
            return;
        }

        var started = time.GetUtcNow();
        var clock = Stopwatch.StartNew();
        var request = context.Request;
        var method = request.Method;
        var url = request.GetDisplayUrl();
        request.EnableBuffering(bufferThreshold: InMemoryBufferBytes);

        var original = context.Response.Body;
        using var answer = new MemoryStream();
        context.Response.Body = answer;
        string? error = null;
        try
        {
            await next(context);
        }
        catch (Exception ex)
        {
            error = ex.GetType().Name;
            throw;
        }
        finally
        {
            context.Response.Body = original;
            answer.Position = 0;
            if (error is null)
                await answer.CopyToAsync(original, context.RequestAborted);

            var requestBody = context.Items.ContainsKey(BodyLeftOutKey)
                ? "[not captured: not about a restaurant on Wasla]"
                : await ReadRequestBodyAsync(request, logger);
            var record = new JsonObject
            {
                ["capturedAtUtc"] = started.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                ["direction"] = "incoming",
                ["client"] = source,
                ["method"] = method,
                ["url"] = url,
                ["requestBody"] = requestBody,
                ["status"] = error is null ? context.Response.StatusCode : null,
                ["responseContentType"] = context.Response.ContentType,
                ["responseBody"] = ProviderCaptureFileWriter.Body(answer.Length == 0 ? null : Encoding.UTF8.GetString(answer.ToArray())),
                ["elapsedMs"] = clock.ElapsedMilliseconds,
                ["error"] = error
            };
            var status = error is null ? context.Response.StatusCode.ToString(CultureInfo.InvariantCulture) : "error";
            // Started, not awaited: what else runs after the answer (the Yemeksepeti automatic approval, WAS-339) does not
            // wait for the file. The writer never throws.
            context.Response.OnCompleted(() =>
            {
                _ = writer.WriteAsync(started, source, method, status, record);
                return Task.CompletedTask;
            });
        }
    }

    /// <summary>
    /// <c>webhook-{segment}</c> for a path under a webhook root, the segment being the provider's (for example
    /// <c>webhook-yemeksepeti</c>, <c>webhook-trendyol-go</c>); null for any other path and for Wasla's own check.
    /// </summary>
    internal static string? Source(PathString path)
    {
        if (path.Equals(YemeksepetiWebhookRoutes.ReadyPath, StringComparison.OrdinalIgnoreCase))
            return null;

        foreach (var root in WebhookRoots)
        {
            if (!path.StartsWithSegments(root, StringComparison.OrdinalIgnoreCase, out var rest) || !rest.HasValue)
                continue;
            var segment = rest.Value!.TrimStart('/').Split('/', 2)[0];
            return segment.Length == 0 ? null : "webhook-" + segment.ToLowerInvariant();
        }

        return null;
    }

    /// <summary>
    /// The body the endpoint read, as JSON when it parses; a marker when the endpoint did not read it (a refused request)
    /// or it cannot be read again.
    /// </summary>
    private static async Task<JsonNode?> ReadRequestBodyAsync(HttpRequest request, ILogger logger)
    {
        var body = request.Body;
        if (!body.CanSeek)
            return "[not captured: body could not be read]";
        if (body.Position == 0)
            return request.ContentLength is 0 ? null : "[not captured: not read by the endpoint]";

        try
        {
            body.Position = 0;
            using var reader = new StreamReader(body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            var buffer = new char[ProviderCaptureFileWriter.MaximumBodyCharacters + 1];
            var read = await reader.ReadBlockAsync(buffer.AsMemory(), CancellationToken.None);
            return ProviderCaptureFileWriter.Body(new string(buffer, 0, read));
        }
        catch (Exception ex)
        {
            logger.LogWarning("Provider webhook capture could not read a request body. Error={Error}", ex.GetType().Name);
            return "[not captured: body could not be read]";
        }
    }
}
