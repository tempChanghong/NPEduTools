using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using NPEduTools.App;
using NPEduTools.Contracts;
using NPEduTools.Host;

internal static partial class Program
{
    private sealed record StudyBanjianPolicyFrames(string Password, JsonObject Identity, JsonObject? Scope, JsonObject Policies, string Sha256)
    {
        public static StudyBanjianPolicyFrames Load(string path)
        {
            var body = File.ReadAllBytes(path);
            var fixture = JsonNode.Parse(body)?.AsObject();
            if (fixture?["isolated"]?.GetValue<bool>() != true || fixture["password"]?.GetValue<string>() is not { Length: >= 8 and <= 128 } password ||
                fixture["policies"] is not JsonObject policies || policies["allow"]?["identity"] is not JsonObject identity)
                throw new InvalidDataException("Use a synthetic isolated KV classroom policy fixture.");
            var credential = policies["allow"]!["credential"];
            foreach (string name in new[] { "default", "allow", "password", "deny" })
            {
                if (policies[name] is not JsonObject envelope || !JsonNode.DeepEquals(identity, envelope["identity"]) ||
                    credential is null || !JsonNode.DeepEquals(credential, envelope["credential"]) ||
                    envelope["actionPolicy"]?["schemaVersion"]?.GetValue<int>() != 7)
                    throw new InvalidDataException($"The isolated {name} policy did not belong to the original device and credential.");
            }
            return new(password, identity, fixture["scope"] as JsonObject, policies, Convert.ToHexString(SHA256.HashData(body)));
        }
    }

    private sealed class StudyBanjianPolicyFixture
    {
        private readonly SchoolManagementService _school;
        private readonly JsonObject _identity;
        private readonly JsonObject _credential;
        private readonly StudyBanjianPolicyFrames? _frames;

        public StudyBanjianPolicyFixture(NoiseService noise, string directory, JsonObject identity, StudyBanjianPolicyFrames? frames)
        {
            _school = new(noise, new StudyDeviceService(() => [], directory), directory);
            _identity = identity.DeepClone().AsObject();
            _school.BindSchool(_identity.ToJsonString());
            _frames = frames;
            Secret = frames?.Password ?? RandomNumberGenerator.GetHexString(24);
            var salt = RandomNumberGenerator.GetBytes(16);
            const int iterations = 210000;
            _credential = new()
            {
                ["revision"] = 1L,
                ["verifier"] = new JsonObject
                {
                    ["iterations"] = iterations,
                    ["salt"] = Convert.ToBase64String(salt),
                    ["hash"] = Convert.ToBase64String(Rfc2898DeriveBytes.Pbkdf2(Secret, salt, iterations, HashAlgorithmName.SHA256, 32))
                }
            };
        }

        public string Secret { get; }

        public void Publish(string name)
        {
            var envelope = _frames?.Policies[name]?.DeepClone().AsObject() ?? CreateLocal(name);
            var expected = envelope["actionPolicy"]!;
            _school.ApplySchool(envelope);
            var receipt = _school.ObserveSchool()["actionPolicyReceipt"];
            Assert(receipt?["schemaVersion"]?.GetValue<int>() == 7 &&
                JsonNode.DeepEquals(receipt["revision"], expected["revision"]) &&
                JsonNode.DeepEquals(receipt["policyId"], expected["policyId"]) && receipt["error"] is null,
                $"The actual Host did not persist the {name} fixture rule.");
        }

        private JsonObject CreateLocal(string name)
        {
            (long revision, string? mode, string? factor) = name switch
            {
                "default" => (0, null, null),
                "allow" => (1, "ALLOW", null),
                "password" => (2, "VERIFY", "CLASS_PASSWORD"),
                "deny" => (3, "DENY", null),
                _ => throw new ArgumentException("Unexpected fixture policy mode.", nameof(name))
            };
            string id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"study-banjian-fixture/{revision}/{name}")));
            return new JsonObject
            {
                ["identity"] = _identity.DeepClone(),
                ["credential"] = _credential.DeepClone(),
                ["equipment"] = new JsonObject { ["revision"] = 0L, ["locked"] = false, ["microphoneId"] = null, ["cameraId"] = null },
                ["actionPolicy"] = new JsonObject
                {
                    ["schemaVersion"] = 7, ["revision"] = revision, ["policyId"] = id, ["source"] = mode is null ? "LEGACY" : "CLASS",
                    ["usbKeys"] = new JsonArray(),
                    ["actions"] = new JsonObject
                    {
                        ["stopScheduledMonitoring"] = null, ["exitBackground"] = null, ["switchClassroomMode"] = null,
                        ["startManualStudy"] = null, ["startManualRecording"] = null,
                        ["openStudyBanjian"] = mode is null ? null : new JsonObject { ["mode"] = mode, ["factor"] = factor }
                    }
                }
            };
        }
    }

    private static object VerifyStudyBanjianPolicy(StudyBanjianPolicyFixture policy, string mode, nint owner, nint ordinary,
        nint allowChild, StudyWindow window, Button open, Border stage, TextBlock notice, Action<bool> loud,
        Func<StudyHostState> readStudy, Func<HostRequest, HostResponse> read, Func<NoiseState> readNoise, NoiseState initial)
    {
        Assert(Dialog() is null, $"{mode}: the Allow policy prompted for a password.");
        var allowed = SampleAfter(initial);

        policy.Publish("password");
        WaitForReturn(allowChild, owner, "the Password policy replaced a live Allow permit");
        var tightened = SampleAfter(allowed);
        ExpectRefusal("MANAGEMENT_REQUIRED");
        PreemptPasswordPrompt();

        nint passwordChild = OpenThroughPassword();
        var verified = SampleAfter(tightened);
        CaptureDesktop(owner, $"study-banjian-{mode}-password-reader.png");

        policy.Publish("deny");
        WaitForReturn(passwordChild, owner, "the Deny policy replaced a live password permit");
        ExpectRefusal("CLASSROOM_ACTION_DENIED");
        if (open.IsVisible && open.IsEnabled) ClickOpen();
        var denied = SampleAfter(verified);
        Assert(QuickForeground() == owner && Dialog() is null && window.IsVisible &&
            BanjianWindowTitle(ordinary) == IndependentTitle, $"{mode}: policy denial did not preserve the original windows.");
        CaptureDesktop(owner, $"study-banjian-{mode}-denied.png");
        Checks.Add($"{mode}: native default and Allow opening, live Password revocation, discipline preempted the password prompt, wrong-password rejection, successful existing-password opening, live Deny revocation, and uninterrupted capture.");
        return new
        {
            mode, owner = (long)owner, allowChild = (long)allowChild, passwordChild = (long)passwordChild,
            session = initial.SessionId, beforeFrames = initial.Summary!.Frames, allowFrames = allowed.Summary!.Frames,
            passwordRevocationFrames = tightened.Summary!.Frames, passwordOpenFrames = verified.Summary!.Frames,
            denyFrames = denied.Summary!.Frames, dpi = StudyBanjianDpi(owner)
        };

        void ClickOpen(Action? settle = null) => ClickFixturePoint(owner,
            open.PointToScreen(new Point(open.ActualWidth / 2, open.ActualHeight / 2)), owner, settle ?? (() => { }));

        NoiseManagementDialog? Dialog() => Application.Current.Windows.OfType<NoiseManagementDialog>()
            .FirstOrDefault(candidate => candidate.IsVisible && candidate.Owner == window);

        NoiseState SampleAfter(NoiseState prior)
        {
            var current = readNoise();
            PumpUntil(() => (current = readNoise()).State == "Active" && current.Summary?.Frames >= prior.Summary!.Frames + 5,
                $"{mode}: microphone frames stalled at a policy transition.");
            Assert(current.SessionId is not null && current.SessionId == initial.SessionId,
                $"{mode}: policy transition replaced the active capture session.");
            return current;
        }

        void ExpectRefusal(string code)
        {
            var state = readStudy();
            Assert(state.Phase == "Active" && state.Display is { Available: true, Selected: true } &&
                state.Homework is { State: "READY" }, $"{mode}: the policy did not preserve the original study target.");
            var target = new StudyBanjianOpen(state.Display!.InstanceId, state.Version!, state.Window!,
                state.Manual?.SessionId, state.Homework!.SnapshotId);
            var reply = read(new HostRequest(Protocol.Version, Guid.NewGuid(),
                state.Manual is null ? "study.banjian" : "manual.study.banjian", StudyBanjian: target, StudyBanjianLeased: true));
            Assert(reply.Outcome == "Rejected" && reply.ErrorCode == code,
                $"{mode}: Host authorization returned {reply.Outcome}/{reply.ErrorCode}; expected {code}.");
        }

        void PreemptPasswordPrompt()
        {
            bool opened = false;
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
            timer.Tick += (_, _) =>
            {
                if (Dialog() is not { } dialog) return;
                if (elapsed.Elapsed >= TimeSpan.FromSeconds(13)) { dialog.Close(); return; }
                if (opened) return;
                opened = true;
                loud(true);
            };
            try
            {
                timer.Start();
                ClickOpen(() => PumpUntil(() => opened && Dialog() is null && stage.IsVisible && notice.Text == "注意纪律",
                    $"{mode}: the actual discipline reminder did not close the password prompt.", 16));
                Assert(QuickForeground() == owner, $"{mode}: password verification kept the discipline reminder in the background.");
                CaptureDesktop(owner, $"study-banjian-{mode}-password-preempted.png");
            }
            finally { timer.Stop(); loud(false); }
            PumpUntil(() => !stage.IsVisible && open.IsEnabled, $"{mode}: the password action did not return after discipline.", 12);
        }

        nint OpenThroughPassword()
        {
            nint reader = 0;
            bool usedDialog = false;
            Exception? failed = null;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
            timer.Tick += (_, _) =>
            {
                if (Dialog() is not { } dialog) return;
                timer.Stop();
                try
                {
                    Assert(dialog.Title is "编辑作业 · 本班管理口令" or "查看班笺 · 本班管理口令",
                        $"{mode}: Banjian used an unrelated credential dialog.");
                    dialog.UpdateLayout();
                    var password = ExitVisuals(dialog).OfType<PasswordBox>().Single(box => box.IsVisible);
                    var submit = ExitVisuals(dialog).OfType<Button>().Single(button => button.IsVisible && button.IsDefault);
                    var handle = new WindowInteropHelper(dialog).Handle;
                    PumpUntil(() => QuickForeground() == handle, $"{mode}: password prompt never took native focus.");
                    CaptureDesktop(owner, $"study-banjian-{mode}-password-prompt.png");
                    password.Password = "wrong-" + RandomNumberGenerator.GetHexString(16);
                    Submit(() => PumpUntil(() => password.Password.Length == 0 && submit.IsEnabled,
                        $"{mode}: the wrong password was not rejected by the actual Host."));
                    Assert(dialog.IsVisible && QuickForeground() == handle,
                        $"{mode}: password failure left the verification window.");
                    password.Password = policy.Secret;
                    usedDialog = true;
                    Submit(() => { });

                    void Submit(Action settle) => ClickFixturePoint(handle,
                        submit.PointToScreen(new Point(submit.ActualWidth / 2, submit.ActualHeight / 2)), handle, settle);
                }
                catch (Exception error)
                {
                    failed = error;
                    if (dialog.IsVisible) dialog.Close();
                }
            };
            try
            {
                PumpUntil(() => open.IsVisible && open.IsEnabled, $"{mode}: the verification entry did not become available.");
                timer.Start();
                ClickOpen(() => PumpUntil(() => failed is not null || (reader = QuickForeground()) != owner &&
                    reader != ordinary && BanjianWindowTitle(reader) == "班笺 · 自习",
                    $"{mode}: the existing password never opened an independent reader.", 16));
                if (failed is not null) throw new InvalidOperationException($"{mode}: password verification failed.", failed);
                Assert(usedDialog && Dialog() is null && reader != allowChild,
                    $"{mode}: entering Password mode did not require a new, successful credential verification.");
                return reader;
            }
            finally { timer.Stop(); }
        }
    }
}
