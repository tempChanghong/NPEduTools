using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Controls;
using System.Windows.Threading;
using NPEduTools.App;
using NPEduTools.Contracts;
using NPEduTools.Host;
using NPEduTools.Integrations.Npep;

internal static partial class Program
{
    private sealed record LivePolicyTuple(int SchemaVersion, long Revision, string PolicyId);
    private sealed record LiveCapturePoint(double ElapsedMs, string Stage, string Connection, Guid? SessionId, long Frames, bool ReaderVisible);

    private sealed class StudyBanjianLiveRun(Uri origin, string binding, string password, string markers,
        string serverInstanceId, string deploymentEpoch, JsonObject scope, string? previousVault, string? selectedMode)
    {
        private const string AppVersion = "1.1.15";
        public JsonObject Scope => scope;
        public string Binding => binding;
        public string? VaultDirectory => previousVault;
        public string? SelectedMode => selectedMode;

        public static StudyBanjianLiveRun Load(string fixturePath, string markers)
        {
            var data = JsonNode.Parse(File.ReadAllBytes(fixturePath))?.AsObject();
            if (data?["isolated"]?.GetValue<bool>() != true ||
                !Uri.TryCreate(data["guestOrigin"]?.GetValue<string>(), UriKind.Absolute, out var relay) ||
                !relay.IsLoopback || relay.UserInfo.Length != 0 || relay.PathAndQuery != "/" || relay.Fragment.Length != 0 ||
                data["classroomPassword"]?.GetValue<string>() is not { Length: >= 8 and <= 128 } secret ||
                data["classes"]?["target"] is not JsonObject target)
                throw new InvalidDataException("Use the isolated live KV loopback fixture and dedicated target classroom.");
            string Required(JsonObject value, string field) => value[field]?.GetValue<string>() is { Length: > 0 } valid ? valid :
                throw new InvalidDataException("Missing isolated live manifest field " + field);
            var targetScope = new JsonObject
            {
                ["schoolId"] = Required(data, "schoolId"), ["termId"] = Required(data, "termId"),
                ["gradeId"] = Required(data, "gradeId"), ["classId"] = Required(target, "classId")
            };
            string markerRoot = Path.GetFullPath(markers);
            if (!Directory.Exists(markerRoot)) throw new DirectoryNotFoundException("Isolated coordination share is not available.");
            string? previous = Environment.GetEnvironmentVariable("NPEP_STUDY_LIVE_FIXTURE_VAULT");
            if (previous is not null)
            {
                previous = Path.GetFullPath(previous);
                var privateRoot = Path.GetDirectoryName(Path.GetFullPath(fixturePath))! + Path.DirectorySeparatorChar;
                if (!previous.StartsWith(privateRoot, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(previous))
                    throw new DirectoryNotFoundException("The previous vault must belong to an earlier run of this isolated fixture.");
            }
            string? mode = Environment.GetEnvironmentVariable("NPEP_STUDY_LIVE_FIXTURE_MODE");
            if (mode is not (null or "scheduled" or "manual")) throw new InvalidDataException("Invalid isolated fixture mode.");
            return new(relay, Required(target, "bindingId"), secret, markerRoot,
                Required(data, "serverInstanceId"), Required(data, "deploymentEpoch"), targetScope, previous, mode);
        }

        public JsonObject Register(string directory, CancellationToken token)
        {
            using var device = new NpepDevice(directory);
            var view = device.View();
            if (view["state"]?.GetValue<string>() == "UNPAIRED")
            {
                var info = WaitTask(device.InspectServerAsync(origin.GetLeftPart(UriPartial.Authority), token), "check the isolated KV identity");
                Assert(info["serverInstanceId"]?.GetValue<string>() == serverInstanceId &&
                    info["deploymentEpoch"]?.GetValue<string>() == deploymentEpoch, "The guest relay reached an unexpected KV deployment.");
                var candidate = WaitTask(device.BeginClassAsync(origin.GetLeftPart(UriPartial.Authority), info,
                    "原 Win10 自习策略验收", AppVersion, binding, password, token), "pair the original Win10 isolated device");
                if (candidate["approval"] is not JsonObject)
                    candidate = WaitTask(device.PollApprovalAsync(token), "check original synthetic classroom preauthorization");
                var approval = candidate["approval"]?.AsObject() ?? throw new InvalidOperationException("Expected the dedicated classroom to preauthorize its original test device.");
                Assert(JsonNode.DeepEquals(approval["schoolId"], scope["schoolId"]) &&
                    JsonNode.DeepEquals(approval["administrativeClassId"], scope["classId"]) &&
                    approval["screenBindingId"]?.GetValue<string>() == binding, "The pairing approval did not name the isolated class and screen.");
                view = WaitTask(device.ConfirmAsync(approval["approvalId"]!.GetValue<string>(), token), "confirm the isolated classroom pairing");
            }

            var registration = view["registration"] as JsonObject;
            Assert(view["state"]?.GetValue<string>() == "ACTIVE" && registration?["screenBindingId"]?.GetValue<string>() == binding &&
                JsonNode.DeepEquals(registration["administrativeClassId"], scope["classId"]),
                "The test did not retain the original isolated classroom binding.");
            var identity = new JsonObject();
            foreach (string field in new[] { "serverInstanceId", "deploymentEpoch", "deviceId", "bindingRevision", "credentialGeneration" })
                identity[field] = registration![field]!.DeepClone();
            return identity;
        }

        public NpepRuntime StartRuntime(string directory, SchoolManagementService policy, Func<SchoolClockFrame> clock)
        {
            var runtime = new NpepRuntime(directory, AppVersion, () => new HostResponse(Protocol.Version, Guid.Empty,
                "Succeeded", null, "Isolated runtime evidence", SchoolClock: clock()), schoolManagement: policy);
            // Production starts this lane alongside the study-settings lanes. Here the local
            // study settings/clock are controlled inputs so only the real school policy traffic is interrupted.
            typeof(NpepRuntime).GetMethod("InitializeSchoolManagement", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(runtime, null);
            return runtime;
        }

        public void WaitForSetup(string mode, NpepRuntime runtime, SchoolManagementService policy)
        {
            var setup = WaitMarker("setup", mode, 180);
            var expected = ReadMarkerTuple(setup);
            PumpUntil(() => runtime.Snapshot() is { State: "ACTIVE", Connection: "ONLINE", ReportingPaused: false } &&
                PolicyReceipt(policy) == expected, $"{mode}: live KV did not install the actual initial Console rule.", 75);
        }

        public JsonObject WaitMarker(string stage, string mode, double timeoutSeconds)
        {
            string path = MarkerPath(stage, mode);
            JsonObject? result = null;
            PumpUntil(() =>
            {
                if (!File.Exists(path)) return false;
                try { result = JsonNode.Parse(File.ReadAllBytes(path))?.AsObject(); }
                catch (IOException) { return false; }
                catch (JsonException) { return false; }
                return result is not null;
            }, $"{mode}: isolated {stage} marker did not arrive.", timeoutSeconds);
            return result!;
        }

        public void Record(string stage, string mode, object report)
        {
            string path = MarkerPath(stage, mode), staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var body = JsonSerializer.SerializeToUtf8Bytes(report);
            File.WriteAllBytes(staging, body);
            File.Move(staging, path, overwrite: true);
            File.WriteAllBytes(Path.Combine(_output, Path.GetFileName(path)), body);
        }

        private string MarkerPath(string stage, string mode) => Path.Combine(markers, $"{stage}-{mode}.json");

        private static T WaitTask<T>(Task<T> task, string operation)
        {
            PumpUntil(() => task.IsCompleted, $"Timed out attempting to {operation}.", 28);
            return task.GetAwaiter().GetResult();
        }
    }

    private static LivePolicyTuple ReadMarkerTuple(JsonObject marker) => new(marker["schemaVersion"]?.GetValue<int>() ?? 7,
        (marker["requiredRevision"] ?? marker["revision"])?.GetValue<long>() ?? throw new InvalidDataException("Missing policy revision on the isolated marker."),
        (marker["policyId"] ?? marker["requiredPolicyId"])?.GetValue<string>() ?? throw new InvalidDataException("Missing policy digest on the isolated marker."));

    private static LivePolicyTuple? PolicyReceipt(SchoolManagementService policy)
    {
        var receipt = policy.ObserveSchool()["actionPolicyReceipt"] as JsonObject;
        return receipt?["error"] is null && receipt?["schemaVersion"]?.GetValue<int>() is { } schema &&
            receipt["revision"]?.GetValue<long>() is { } revision && receipt["policyId"]?.GetValue<string>() is { } digest
            ? new(schema, revision, digest) : null;
    }

    private static object VerifyStudyBanjianLive(StudyBanjianLiveRun run, string mode, nint owner, nint ordinary, nint child,
        StudyWindow window, Button open, NpepRuntime runtime, SchoolManagementService policy, string policyDirectory, Func<StudyHostState> readStudy,
        Func<HostRequest, HostResponse> read, Func<NoiseState> readNoise, Func<NoiseState> snapshotNoise, NoiseState initial)
    {
        var start = Stopwatch.StartNew();
        var timeline = new List<LiveCapturePoint>();
        string stage = "allow";
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        timer.Tick += (_, _) => Sample();
        var before = readNoise();
        var baseline = PolicyReceipt(policy) ?? throw new InvalidOperationException("Original live policy receipt was absent.");
        double? appliedAt = null, closedAt = null;
        timer.Start();
        try
        {
            Sample();
            CaptureDesktop(owner, $"study-banjian-{mode}-before-offline.png");
            run.Record("ready", mode, new { mode, bindingId = run.Binding, policyId = baseline.PolicyId, revision = baseline.Revision,
                sessionId = before.SessionId, frames = before.Summary!.Frames });
            stage = "disconnecting";
            PumpUntil(() => runtime.Snapshot() is { State: "ACTIVE", Connection: "OFFLINE", ReportingPaused: false },
                $"{mode}: the production runtime did not observe the isolated device transport failure.", 60);
            stage = "offline";
            var offlineFirst = Sample();
            PumpUntil(() => snapshotNoise().Summary?.Frames >= offlineFirst.Frames + 8 && start.Elapsed.TotalSeconds >= 12,
                $"{mode}: monitoring stopped while disconnected.", 16);
            var offlineLast = Sample();
            var observedBaseline = PolicyReceipt(policy);
            nint offlineForeground = QuickForeground();
            CaptureDesktop(owner, $"study-banjian-{mode}-offline-reader.png");
            var localPolicy = read(new HostRequest(Protocol.Version, Guid.NewGuid(), "noise.management.status.classroom-policy.v7"));
            string? appliedRule = localPolicy.NoiseProtection?.ClassroomPolicy?.OpenStudyBanjian;
            var storedPolicy = JsonNode.Parse(File.ReadAllBytes(Path.Combine(policyDirectory, "classroom-action-policy.json")))?["Policy"];
            string? policySource = storedPolicy?["source"]?.GetValue<string>();
            string? readerStatus = ((StudySurface)window.Content).FindName("BanjianStatus") is TextBlock feedback ? feedback.Text : null;
            File.WriteAllBytes(Path.Combine(_output, $"offline-observed-{mode}.json"), JsonSerializer.SerializeToUtf8Bytes(new
            {
                baseline, observedBaseline, offlineFirst, offlineLast, offlineForeground = (long)offlineForeground,
                foregroundTitle = BanjianWindowTitle(offlineForeground), child = (long)child, readerStatus, appliedRule, policySource,
                localPolicyOutcome = localPolicy.Outcome, localPolicyError = localPolicy.ErrorCode,
                transportError = runtime.Snapshot().Error
            }));
            Assert(observedBaseline == baseline && policySource == "CLASS" && localPolicy.Outcome == "Succeeded" &&
                appliedRule is null or "default" or "allow", $"{mode}: offline Host lost its own class's no-password policy.");
            Assert(offlineFirst.ReaderVisible && offlineLast.ReaderVisible && timeline.All(point => point.ReaderVisible),
                $"{mode}: offline reading HWND withdrew before a newer policy arrived.");
            Assert(offlineLast.Connection == "OFFLINE", $"{mode}: the relay did not maintain a continuous disconnection.");
            run.Record("offline", mode, new { mode, bindingId = run.Binding, policyId = baseline.PolicyId, revision = baseline.Revision,
                sessionId = offlineLast.SessionId, frames = offlineLast.Frames, readerVisible = offlineLast.ReaderVisible,
                isForeground = offlineForeground == child, connection = offlineLast.Connection, transportError = runtime.Snapshot().Error });

            var published = ReadMarkerTuple(run.WaitMarker("published", mode, 120));
            Assert(published != baseline && published.Revision > baseline.Revision, $"{mode}: Console did not publish a stricter new policy.");
            stage = "reconnecting";
            PumpUntil(() =>
            {
                double now = start.Elapsed.TotalMilliseconds;
                if (!IsBanjianWindowVisible(child)) closedAt ??= now;
                var actual = PolicyReceipt(policy);
                if (actual == published) appliedAt ??= now;
                return actual == published && closedAt.HasValue && runtime.Snapshot() is { State: "ACTIVE", Connection: "ONLINE" };
            }, $"{mode}: relay resumed but the newly applied policy did not revoke the reading window.", 75);
            var after = readNoise();
            stage = "reconnected";
            Assert(closedAt >= appliedAt - 100 && closedAt - appliedAt <= 3000,
                $"{mode}: reader withdrew before the new rule or remained visible after applying it.");
            Assert(after.SessionId == initial.SessionId && after.Summary!.Frames > offlineLast.Frames &&
                window.IsVisible && BanjianWindowTitle(ordinary) == IndependentTitle, $"{mode}: reconnect disturbed the original capture or ordinary window.");

            var current = readStudy();
            var target = new StudyBanjianOpen(current.Display!.InstanceId, current.Version!, current.Window!, current.Manual?.SessionId, current.Homework!.SnapshotId);
            var denied = read(new HostRequest(Protocol.Version, Guid.NewGuid(), mode == "manual" ? "manual.study.banjian" : "study.banjian",
                StudyBanjian: target, StudyBanjianLeased: true));
            string expectedError = mode == "manual" ? "CLASSROOM_ACTION_DENIED" : "MANAGEMENT_REQUIRED";
            Assert(denied.Outcome == "Rejected" && denied.ErrorCode == expectedError && open.IsVisible,
                $"{mode}: reconnected Host did not enforce the actual stricter Console rule.");
            CaptureDesktop(owner, $"study-banjian-{mode}-policy-applied.png");
            run.Record("received", mode, new { mode, bindingId = run.Binding, schemaVersion = published.SchemaVersion,
                policyId = published.PolicyId, requiredRevision = published.Revision, revision = published.Revision,
                sessionId = after.SessionId, frames = after.Summary!.Frames, closeAfterApplyMs = closedAt - appliedAt,
                errorCode = denied.ErrorCode, readerVisible = IsBanjianWindowVisible(child) });
            var marker = run.WaitMarker("receipt", mode, 120);
            var observation = marker["observed"] as JsonObject ?? throw new InvalidDataException("Missing the actual Console receipt observation.");
            var received = ReadMarkerTuple(observation);
            Assert(received == published && marker["expected"]?["bindingId"]?.GetValue<string>() == run.Binding && observation["error"] is null,
                $"{mode}: Console observed a receipt for a different binding or revision.");
            Sample();
            Assert(timeline.All(point => point.SessionId == initial.SessionId) &&
                timeline.Zip(timeline.Skip(1)).All(pair => pair.First.Frames <= pair.Second.Frames),
                $"{mode}: frame timeline changed capture identity or moved backward.");
            Checks.Add($"{mode}: real KV transport loss retained reader and capture; current Console revision revoked reader after recovery and the same revision returned in the Console receipt.");
            return new { mode, sameSession = initial.SessionId, baseline, published, received, dpi = StudyBanjianDpi(owner),
                beforeFrames = before.Summary.Frames, offlineFrames = offlineLast.Frames, reconnectedFrames = after.Summary.Frames,
                closeAfterApplyMs = closedAt - appliedAt, samples = timeline };
        }
        finally
        {
            timer.Stop();
            File.WriteAllBytes(Path.Combine(_output, $"study-banjian-{mode}-frame-timeline.json"), JsonSerializer.SerializeToUtf8Bytes(timeline));
        }

        LiveCapturePoint Sample()
        {
            var noise = snapshotNoise();
            var point = new LiveCapturePoint(start.Elapsed.TotalMilliseconds, stage, runtime.Snapshot().Connection, noise.SessionId,
                noise.Summary?.Frames ?? 0, IsBanjianWindowVisible(child));
            timeline.Add(point);
            return point;
        }
    }
}
