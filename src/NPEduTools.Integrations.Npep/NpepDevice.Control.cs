using System.Text.Json.Nodes;

namespace NPEduTools.Integrations.Npep;

public sealed partial class NpepDevice
{
    internal static JsonObject RegistrationIdentity(JsonObject registration)
    {
        var identity = new JsonObject();
        foreach (var name in new[] { "serverInstanceId", "deploymentEpoch", "deviceId", "bindingRevision", "credentialGeneration" })
            identity[name] = registration[name]?.DeepClone() ?? throw new NpepException("INVALID_RESPONSE");
        return identity;
    }
    internal async Task<JsonObject> ControlContextAsync(Guid epoch, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            RequireNotificationConnection();
            if (_session is null) throw new NpepException("SESSION_SUPERSEDED");
            var r = (JsonObject)Required()["registration"]!;
            var identity = RegistrationIdentity(r);
            return new() { ["identity"] = identity, ["runId"] = _runId, ["sessionId"] = _session["sessionId"]!.DeepClone(),
                ["statusEpoch"] = _session["statusEpoch"]!.DeepClone(), ["controlEpoch"] = epoch.ToString("D") };
        }
        finally { _gate.Release(); }
    }

    internal Task<JsonObject> ControlAsync(JsonObject context, string path, string response, JsonObject? body, string? definition,
        CancellationToken token) =>
        WithBoundSchoolConnectionAsync(token, (api, bearer, _) => api.ControlAsync(path, response, bearer, body, definition, token),
            studyContext: context, group: NpepGroup.RuntimeDevice);
}
