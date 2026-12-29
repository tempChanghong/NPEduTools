using System.Net.Http.Headers;
using System.Text.Json.Nodes;

namespace NPEduTools.Integrations.Npep;

public sealed partial class NpepApi
{
    internal async Task<JsonObject> NoiseAsync(string bearer, JsonObject body, CancellationToken token)
    {
        NpepNoiseProtocol.Validate("exchangeRequest", body);
        using var request = new HttpRequestMessage(HttpMethod.Post, "device/noise-exchange");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        request.Headers.Add("X-NPEP-Version", "0.6"); request.Headers.Add("X-Request-Id", body.Text("requestId"));
        var bytes = System.Text.Encoding.UTF8.GetBytes(body.ToJsonString());
        if (bytes.Length > 65536) throw new NpepException("PAYLOAD_TOO_LARGE");
        request.Content = new ByteArrayContent(bytes); request.Content.Headers.ContentType = new("application/json");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        int status = (int)response.StatusCode;
        if (status is >= 300 and < 400) throw new NpepException("REDIRECT_REJECTED");
        if (status is 404 or 426) throw new NpepException("NOISE_UNSUPPORTED", status);
        var envelope = await ReadEnvelopeAsync(response, 65536, deadline.Token, request);
        if (envelope.Text("protocolVersion") != "0.6" || envelope.Text("requestId") != body.Text("requestId")) throw new NpepException("INVALID_RESPONSE");
        if (!response.IsSuccessStatusCode)
        {
            string code = envelope["error"]?["code"]?.GetValue<string>() ?? "INVALID_RESPONSE";
            throw new NpepException(code.Length <= 100 ? code : "INVALID_RESPONSE", status,
                RetryAfterSeconds(response, envelope["error"]?["retryAfterSeconds"]?.GetValue<int>()));
        }
        NpepNoiseProtocol.Validate("exchangeEnvelope", envelope);
        return (JsonObject)envelope["data"]!.DeepClone();
    }
}

public sealed partial class NpepDevice
{
    internal Task<JsonObject> NoiseAsync(JsonObject body, CancellationToken token) =>
        WithBoundSchoolConnectionAsync(token, (api, bearer, _) => api.NoiseAsync(bearer, body, token),
            studyContext: body["context"]?.AsObject() ?? throw new NpepException("INVALID_REQUEST"), group: NpepGroup.NoiseExchange);
}
