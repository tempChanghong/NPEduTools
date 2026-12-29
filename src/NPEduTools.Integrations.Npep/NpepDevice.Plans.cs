using System.Text.Json.Nodes;
namespace NPEduTools.Integrations.Npep;
public sealed partial class NpepDevice
{
    internal Task<JsonObject> PlanAsync(JsonObject context, string path, string response, JsonObject? body,
        string? definition, CancellationToken token) =>
        WithBoundSchoolConnectionAsync(token, (api, bearer, _) =>
            api.PlanAsync(path, response, bearer, body, definition, token), studyContext: context, group: NpepGroup.RuntimeDevice);
}
