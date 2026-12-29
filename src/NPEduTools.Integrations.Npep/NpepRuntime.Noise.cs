using System.Diagnostics;
using System.Text.Json.Nodes;

namespace NPEduTools.Integrations.Npep;

public sealed partial class NpepRuntime
{
    private Task _noiseLoop = Task.CompletedTask;
    private long _noiseSequence;
    private void InitializeNoise(INpepNoise? noise)
    {
        if (noise is null || _device is null) return;
        _noiseLoop = Task.Run(async () =>
        {
            while (!_lifetime.IsCancellationRequested)
            {
                try
                {
                    var state = Snapshot();
                    if (state.State is "UNPAIRED" or "SUSPENDED") noise.Bind(null);
                    if (state is { State: "ACTIVE", Connection: "ONLINE", ReportingPaused: false, Busy: false })
                        await NoiseCycleAsync(noise, _lifetime.Token);
                    else noise.Observe(); // Keeps bounded crash checkpoints while offline; never starts capture.
                }
                catch (Exception e) when (Handled(e) || e is InvalidDataException)
                {
                    if (e is NpepException { Status: 401 } refusal)
                        Publish("STOPPED", "设备授权已失效，学校互联已停止。", refusal.Code, requireSuspended: true);
                }
                try { await Task.Delay(TimeSpan.FromSeconds(3), _lifetime.Token); }
                catch (OperationCanceledException) { break; }
            }
        });
    }

    internal async Task NoiseCycleAsync(INpepNoise noise, CancellationToken token)
    {
        long revision = Snapshot().Revision;
        void RequireOriginalConnection() => RequireConnectionRevision(revision, token, requireOnline: true);
        var context = await _device!.ControlContextAsync(Guid.Empty, token);
        RequireOriginalConnection();
        noise.Bind(context["identity"]!.ToJsonString());
        if (_device.Cooling(NpepGroup.NoiseExchange))
        {
            noise.Observe(); // Keep local crash checkpoints running during transport backoff.
            return;
        }
        long sent = Stopwatch.GetTimestamp();
        var reply = await _device.NoiseAsync(new JsonObject {
            ["requestId"] = NpepProtocol.Id(), ["context"] = context.DeepClone(), ["sequence"] = ++_noiseSequence,
            ["status"] = noise.Observe(), ["reports"] = noise.Reports(), ["receipts"] = noise.Receipts()
        }, token);
        RequireOriginalConnection();
        noise.Acknowledge(reply);
        // Publish the new Host's 0.6 context first; management must not pin it to the previous Host's aggregate.
        if (noise is INpepNoiseManagement management)
        {
            try
            {
                await _device.NoiseManagementAsync("status", new JsonObject { ["requestId"] = NpepProtocol.Id(),
                    ["context"] = context.DeepClone(), ["protection"] = management.ObserveProtection() }, token);
            }
            catch (Exception e) when (Handled(e) && e is not NpepException { Status: 401 }
                and not NpepException { Code: "SESSION_SUPERSEDED" or "DEVICE_SUSPENDED" })
            {
                // Registration is advisory, never authority. Its failure must not block
                // manual commands; protected STOP still requires the separate online grant.
            }
        }
        if (reply["command"] is not JsonObject command) return;
        RequireOriginalConnection();
        double remaining = (DateTimeOffset.Parse(command.Text("expiresAt")) - DateTimeOffset.Parse(reply.Text("serverTime"))).TotalSeconds;
        bool managed = false;
        if (noise is INpepNoiseManagement protectedNoise && protectedNoise.RequiresManagement(command))
        {
            try
            {
                await _device.NoiseManagementAsync("authorize", new JsonObject { ["requestId"] = NpepProtocol.Id(),
                    ["context"] = context.DeepClone(), ["commandId"] = command["commandId"]!.DeepClone(),
                    ["instanceId"] = command["instanceId"]!.DeepClone(), ["revision"] = command["revision"]!.DeepClone(),
                    ["sessionId"] = command["sessionId"]!.DeepClone() }, token);
                managed = true;
            }
            catch (NpepException e) when (e.Status != 401 && e.Code is "MANAGEMENT_REQUIRED" or "MANAGEMENT_UNSUPPORTED")
            { /* Execute the untrusted path to persist an explicit rejected receipt. */ }
        }
        void Authorize() {
            RequireOriginalConnection();
            if (Stopwatch.GetElapsedTime(sent).TotalSeconds >= remaining) throw new NpepException("COMMAND_EXPIRED");
        }
        RequireOriginalConnection();
        if (managed) ((INpepNoiseManagement)noise).ExecuteManaged(command, Authorize);
        else noise.Execute(command, Authorize);
    }
}
