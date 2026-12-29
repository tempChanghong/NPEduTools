using System.Text.Json.Nodes;

namespace NPEduTools.Integrations.Npep;

public sealed partial class NpepApi
{
    // Gateways can return HTML, empty or oversized error bodies. Preserve a
    // transient HTTP failure without accepting any of that body as protocol data.
    // Successful responses and all correlated-envelope/schema checks remain strict.
    private static async Task<JsonObject> ReadEnvelopeAsync(HttpResponseMessage response, int limit, CancellationToken token,
        HttpRequestMessage request, bool retryUnreadableBody = false)
    {
        if (response.Content.Headers.ContentLength > limit) throw UnreadableResponse(response);
        using var buffer = new MemoryStream();
        var block = new byte[4096];
        try
        {
            using var stream = await response.Content.ReadAsStreamAsync(token);
            int read;
            while ((read = await stream.ReadAsync(block, token)) > 0)
            {
                if (buffer.Length + read > limit) throw UnreadableResponse(response);
                buffer.Write(block, 0, read);
            }
        }
        // This I/O is HTTP content, not the credential store. In particular,
        // HttpIOException from a truncated response must not latch STOPPED.
        catch (IOException error)
        {
            int status = (int)response.StatusCode;
            if (status is 401 or 403 or 429 or >= 500 and <= 599) throw UnreadableResponse(response);
            throw new HttpRequestException("NPEP response body could not be received.", error);
        }
        JsonObject envelope;
        try { envelope = NpepProtocol.Parse(buffer.ToArray()); }
        catch (NpepException error) when (error.Code == "INVALID_RESPONSE")
        {
            if (retryUnreadableBody && (response.IsSuccessStatusCode || (int)response.StatusCode == 408))
                throw new NpepException("TEMPORARILY_UNAVAILABLE", (int)response.StatusCode, RetryAfterSeconds(response));
            throw UnreadableResponse(response);
        }
        // Keep correlation, protocol and schema failures outside the transport retry path.
        ValidateResponse(response, () =>
        {
            if (envelope.Text("requestId") != request.Headers.GetValues("X-Request-Id").Single() ||
                envelope.Text("protocolVersion") != request.Headers.GetValues("X-NPEP-Version").Single())
                throw new NpepException("INVALID_RESPONSE");
            if (!response.IsSuccessStatusCode && (envelope["error"] is not JsonObject error ||
                error["code"] is not JsonValue code || !code.TryGetValue<string>(out var text) ||
                !System.Text.RegularExpressions.Regex.IsMatch(text, "^[A-Z0-9_]{1,120}$") ||
                error["retryAfterSeconds"] is { } retry && (retry is not JsonValue value || !value.TryGetValue<int>(out int seconds) || seconds is < 1 or > 3600)))
                throw new NpepException("INVALID_RESPONSE");
        });
        return envelope;
    }

    private static void ValidateResponse(HttpResponseMessage response, Action validate)
    {
        try { validate(); }
        catch (NpepException error) when (error.Code == "INVALID_RESPONSE") { throw UnreadableResponse(response); }
    }

    private static NpepException UnreadableResponse(HttpResponseMessage response)
    {
        int status = (int)response.StatusCode;
        // A received authorization refusal stays terminal even if its body is lost.
        if (status is 401 or 403)
        {
            Guid? id = response.RequestMessage?.Headers.TryGetValues("X-Request-Id", out var ids) == true &&
                Guid.TryParseExact(ids.FirstOrDefault(), "D", out var parsed) ? parsed : null;
            return new("AUTH_INVALID", status) { RefusedRequestId = id };
        }
        if (status is not (429 or >= 500 and <= 599)) return new("INVALID_RESPONSE");
        return new(status == 429 ? "RATE_LIMITED" : "TEMPORARILY_UNAVAILABLE", status, RetryAfterSeconds(response));
    }

    private static int? RetryAfterSeconds(HttpResponseMessage response, int? secondsFromBody = null)
    {
        var header = response.Headers.RetryAfter;
        double? seconds = header?.Delta?.TotalSeconds ??
            (header?.Date - (response.Headers.Date ?? DateTimeOffset.UtcNow))?.TotalSeconds;
        return seconds is { } value ? Math.Max(secondsFromBody ?? 0, (int)Math.Clamp(Math.Ceiling(value), 1, 3600)) : secondsFromBody;
    }
}
