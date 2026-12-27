using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using NPEduTools.App;
using NPEduTools.Contracts;
using NPEduTools.Core;
using NPEduTools.Host;
using NPEduTools.Integrations.Npep;

internal static partial class Program
{
    private sealed class StudyBanjianClock(bool manual) : TimeProvider
    {
        private readonly DateTimeOffset _wall = new(2026, 10, 12, 19, manual ? 0 : 1, manual ? 20 : 25, TimeSpan.Zero);
        private readonly Stopwatch _elapsed = Stopwatch.StartNew();
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => _elapsed.ElapsedMilliseconds;
        public override DateTimeOffset GetUtcNow() => new DateTimeOffset(SchoolNow.DateTime,
            TimeZoneInfo.Local.GetUtcOffset(_wall.DateTime)).ToUniversalTime();
        public DateTimeOffset SchoolNow => _wall.AddMilliseconds(GetTimestamp());
    }

    private sealed class StudyBanjianSignal : INoiseCapture
    {
        private int _running;
        private int _loud;
        public bool Loud { set => Volatile.Write(ref _loud, value ? 1 : 0); }
        public string DeviceName => "合成验收音源";
        public event Action<NoiseFrame>? Frame;
        public event Action<string>? Failed { add { } remove { } }
        public void Start() => Volatile.Write(ref _running, 1);
        public void Dispose() => Volatile.Write(ref _running, 0);
        public void Emit()
        {
            if (Volatile.Read(ref _running) == 0) return;
            bool loud = Volatile.Read(ref _loud) != 0;
            Frame?.Invoke(loud ? new(.1, .01, .12, 0, false) : new(.1, .000001, .002, 0, false));
        }
    }

    private const string IndependentTitle = "班笺 · 独立配置";

    private static void RunStudyBanjianAcceptance(bool verifyPolicy, string? policyFramePath, StudyBanjianLiveRun? live, bool leaseOnly)
    {
        Assert(OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19045) && Environment.UserInteractive &&
            Process.GetCurrentProcess().SessionId > 0, "An interactive Windows desktop is required.");
        string executable = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "Banjian", "Banjian.App.exe"));
        Assert(File.Exists(executable), "Place the same Banjian publish used by the app next to the runner.");
        var policyFrames = policyFramePath is null ? null : StudyBanjianPolicyFrames.Load(policyFramePath);
        string folder = Path.Combine(_output, "fixture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var launch = new ProcessStartInfo(executable) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(executable)! };
        launch.ArgumentList.Add("--profile");
        launch.ArgumentList.Add(Path.Combine(folder, "regular-banjian"));
        launch.ArgumentList.Add("--vs-local-profile");
        using var normal = Process.Start(launch) ?? throw new InvalidOperationException("Could not start the ordinary Banjian process.");
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Application.Current.Dispatcher));
        try
        {
            nint ordinaryWindow = 0;
            PumpUntil(() => { normal.Refresh(); return !normal.HasExited && (ordinaryWindow = normal.MainWindowHandle) != 0; },
                "The standalone Banjian window never opened.", 20);
            Assert(BanjianWindowTitle(ordinaryWindow) == IndependentTitle &&
                StudyWindow.FindBorrowedBanjianWindow(normal, executable) == 0,
                "A pre-existing independent profile must never be borrowed.");
            var evidence = new List<object>();
            if (live?.SelectedMode is not "manual")
                RunStudyBanjianCase(folder, ordinaryWindow, normal.Id, manualMode: false, verifyPolicy, policyFrames, live, evidence, leaseOnly);
            if (live?.SelectedMode is not "scheduled")
                RunStudyBanjianCase(folder, ordinaryWindow, normal.Id, manualMode: true, verifyPolicy, policyFrames, live, evidence, leaseOnly);
            if (leaseOnly) return;
            string name = live is not null ? "study-banjian-live-evidence.json" : verifyPolicy ? "study-banjian-policy-evidence.json" : "study-banjian-evidence.json";
            File.WriteAllText(Path.Combine(_output, name),
                JsonSerializer.Serialize(new
                {
                    windows = Environment.OSVersion.VersionString,
                    desktopSession = Process.GetCurrentProcess().SessionId,
                    ordinaryPid = normal.Id,
                    ordinaryWindow = (long)ordinaryWindow,
                    banjianHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(executable))),
                    banjianAssemblyHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.ChangeExtension(executable, ".dll")))),
                    appHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(typeof(StudyWindow).Assembly.Location))),
                    hostHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(typeof(StudyDisplayService).Assembly.Location))),
                    input = "Actual Win32 mouse and screenshots; isolated Host named pipe and deterministic microphone frames",
                    classroomPolicyInput = live is not null ? "Live isolated KV/PostgreSQL through the production NPEP device and runtime" :
                        policyFrames is not null ? "replayed device frames from isolated KV/PostgreSQL" : verifyPolicy ? "synthetic device frames" : null,
                    classroomPolicyFrameHash = policyFrames?.Sha256,
                    cases = evidence
                }, new JsonSerializerOptions { WriteIndented = true }));
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
            if (!normal.HasExited && (!normal.CloseMainWindow() || !normal.WaitForExit(3000)))
                normal.Kill(entireProcessTree: true);
        }
    }

    private static void RunStudyBanjianCase(string folder, nint ordinaryWindow, int ordinaryPid, bool manualMode, bool verifyPolicy,
        StudyBanjianPolicyFrames? policyFrames, StudyBanjianLiveRun? live, List<object> evidence, bool leaseOnly)
    {
        string mode = manualMode ? "manual" : "scheduled";
        void Trace(string detail) => File.AppendAllText(Path.Combine(_output, "runner-progress.log"),
            $"{DateTimeOffset.Now:O} {mode}: {detail}{Environment.NewLine}");
        Trace("begin");
        var clock = new StudyBanjianClock(manualMode);
        using var stop = new CancellationTokenSource();
        var audio = new StudyBanjianSignal();
        var policyDirectory = Path.Combine(folder, mode, "policy");
        var noise = new NoiseService(_ => audio, () => [new("study-test-mic", audio.DeviceName)], clock,
            management: verifyPolicy || live is not null ? new NoiseManagementStore(policyDirectory, clock) : null);
        var config = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "study-device-cases.json")))!
            [0]!["value"]!.DeepClone().AsObject();
        if (policyFrames is not null)
        {
            config["identity"] = policyFrames.Identity.DeepClone();
            if (policyFrames.Scope is { } scope) config["scope"] = scope.DeepClone();
        }
        var settings = config["effective"]!["settings"]!;
        var rules = settings["schedule"]!["rules"]!.AsArray();
        rules[0]!["end"] = live is not null ? "19:30" : verifyPolicy ? "19:04" : "19:02";
        settings["noise"]!["redLineDbfs"] = -40;
        settings["noise"]!["mediumLineDbfs"] = -50;
        settings["noise"]!["highContinuousSeconds"] = 3;
        settings["photos"]!["continuousSeconds"] = 3;
        if (manualMode) rules.Clear();
        var connection = Guid.NewGuid();
        var bridge = Guid.NewGuid();
        long clockSequence = 0;
        SchoolClockFrame SchoolClock() => new(connection, bridge, Interlocked.Increment(ref clockSequence), 0,
            clock.SchoolNow, 0, "Advancing", "isolated school clock");
        bool projection = false;
        var scheduler = new NoiseScheduleService(noise, SchoolClock, () => projection,
            Path.Combine(folder, mode, "scheduler"), clock, background: false);
        var school = new StudySettingsService(SchoolClock, () => projection, clock, background: false, capture: scheduler);
        var manual = new ManualStudyService(noise, school.DisplaySnapshot, () => scheduler.ScheduledDue() || projection,
            Path.Combine(folder, mode, "manual"), clock, background: false, projection: () => projection);
        school.ManualHomeworkNow = manual.HomeworkNow;
        var scheduled = new StudyDisplayService(school.DisplaySnapshot, clock, noise.StudyThresholds,
            Path.Combine(folder, mode, "reminders"), projection: () => projection);
        typeof(StudyDisplayService).GetProperty("BanjianAccess", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(scheduled, noise); // Mirror Host Program wiring without exporting an internal policy seam.
        string pipe = "NPEduTools.Test.study-banjian." + Guid.NewGuid().ToString("N");
        NpepRuntime? runtime = null;
        var livePolicy = live is null ? null : new SchoolManagementService(noise, new StudyDeviceService(() => [], policyDirectory), policyDirectory);
        var server = Task.Run(() => new PipeServer(pipe, new DeviceReader(), _ => { }, noise: noise, study: school,
            studyDisplay: scheduled, manualStudy: manual).RunAsync(stop.Token));
        const string boardContent = "受控班笺验收：完成第八页，写清依据。";
        StudyWindow? window = null;
        var statusTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        try
        {
            if (live is not null)
            {
                string vaultDirectory = live.VaultDirectory ?? Path.Combine(folder, "live-device-vault");
                config["identity"] = live.Register(vaultDirectory, stop.Token);
                config["scope"] = live.Scope.DeepClone();
                runtime = live.StartRuntime(vaultDirectory, livePolicy!, SchoolClock);
                live.WaitForSetup(mode, runtime, livePolicy!);
                Trace("live KV initial policy installed on original pairing");
            }
            school.BindStudy(config["identity"]!.ToJsonString());
            var classroomPolicy = verifyPolicy ? new StudyBanjianPolicyFixture(noise, policyDirectory, config["identity"]!.AsObject(), policyFrames) : null;
            classroomPolicy?.Publish("default");
            var selected = noise.Snapshot();
            var selection = Read(new HostRequest(1, Guid.NewGuid(), "noise.command",
                Noise: new("select", selected.InstanceId, selected.Revision, "study-test-mic")));
            Assert(selection.Outcome == "Succeeded", $"{mode}: fixture could not select isolated signal.");
            school.ApplyStudy(config);
            Trace("configuration accepted");
            if (manualMode)
            {
                var state = manual.Status();
                var started = Read(new HostRequest(1, Guid.NewGuid(), "manual.study.command",
                    ManualStudy: new("start", state.InstanceId, state.Revision, DeviceId: "study-test-mic")));
                Assert(started.Outcome == "Succeeded", "The real Host could not start isolated manual study: " + started.ErrorCode);
            }
            else
            {
                school.ConfirmStudyExecution(config, new JsonObject
                {
                    ["confirmed"] = true,
                    ["version"] = config["version"]!.DeepClone(),
                    ["leaseSeconds"] = 86400
                });
            }
            Trace("capture start validated");
            JsonObject activeConfig = config;
            var frames = Task.Run(async () =>
            {
                int framesSinceConfiguration = 0;
                using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
                while (await timer.WaitForNextTickAsync(stop.Token).ConfigureAwait(false))
                {
                    audio.Emit();
                    if (++framesSinceConfiguration >= 30)
                    {
                        school.ApplyStudy(Volatile.Read(ref activeConfig));
                        framesSinceConfiguration = 0;
                    }
                    if (manualMode) manual.Tick();
                    else { scheduler.Tick(); school.Tick(); }
                }
            });

            try
            {
                PumpUntil(() => noise.Snapshot() is { State: "Active", Summary.SampledSeconds: >= .2 },
                    $"{mode}: real Host did not accumulate synthetic microphone frames.", 10);
                Trace("capture frames arrived");
                if (manualMode)
                    PumpUntil(() => manual.Status() is { State: "Active", StartUtc: { } start } &&
                        clock.GetUtcNow() - start >= TimeSpan.FromSeconds(6),
                        "Initial manual study reminder did not finish while sampling continued.", 8);
                school.ApplyStudy(config);
                PublishHomework(1);
                Trace("homework accepted");
                window = new StudyWindow(pipe, () => { }, muted: true, time: clock, manual: manualMode);
                var surface = (StudySurface)window.Content;
                // These cases exercise the Host snapshot reader even with an edit-capable
                // companion. Never open a tester's default profile in the fixture.
                surface.OpenBanjian = () => window.OpenBanjianAsync(readOnly: true);
                surface.SetBanjianEditMode(false);
                var open = surface.FindName("OpenBanjianButton") as Button
                    ?? throw new InvalidOperationException("The StudySurface is missing its Banjian entry.");
                var stage = (Border)surface.FindName("StageNotice");
                var title = (TextBlock)surface.FindName("NoticeTitle");
                var displayedHomework = (Grid)surface.FindName("HomeworkGrid");
                bool polling = false;
                statusTimer.Tick += PollStatus;
                Refresh();
                window.ShowDisplay();
                window.Activate();
                statusTimer.Start();
                var owner = new WindowInteropHelper(window).Handle;
                string[] StudyTexts() => displayedHomework.Children.OfType<StackPanel>()
                    .SelectMany(panel => panel.Children.OfType<TextBlock>()).Concat(displayedHomework.Children.OfType<TextBlock>())
                    .Select(text => text.Text).ToArray();
                try
                {
                    PumpUntil(() => owner != 0 && window.IsVisible && open.IsVisible && open.IsEnabled,
                        $"{mode}: the study window and enabled Banjian entry never became visible.", 8);
                    if (!leaseOnly && QuickForeground() != owner)
                        ClickFixturePoint(owner, surface.PointToScreen(new Point(12, 12)), QuickForeground(),
                            () => PumpUntil(() => QuickForeground() == owner, $"{mode}: native study activation failed."));
                    PumpUntil(() => StudyTexts().Any(text => text.Contains(boardContent, StringComparison.Ordinal)),
                        $"{mode}: the study window did not render the exact scoped homework.", 6);
                }
                catch
                {
                    Trace($"readiness foreground={QuickForeground():X}, owner={owner:X}, visible={window.IsVisible}, " +
                        $"button={open.IsVisible}/{open.IsEnabled}, homework={string.Join(" | ", StudyTexts())}");
                    if (!leaseOnly && owner != 0 && window.IsVisible) CaptureDesktop(owner, $"study-banjian-{mode}-readiness.png");
                    throw;
                }
                Checks.Add($"{mode}: isolated school configuration, running capture and exact Host homework reached the study window.");

                var before = ReadNoise();
                if (leaseOnly)
                {
                    var opening = surface.OpenBanjian();
                    PumpUntil(() => opening.IsCompleted, $"{mode}: opening timed out.", 10);
                    opening.GetAwaiter().GetResult();
                    nint reader = 0;
                    PumpUntil(() => BanjianWindowTitle(reader = QuickForeground()) == "班笺 · 自习",
                        $"{mode}: reader did not take foreground. {surface.BanjianStatus.Text}", 12);
                    using var process = Process.GetProcessById(ChildPid(reader));
                    _ = process.Handle; // Retain a handle to read the exit code after the owner releases the child.
                    Assert(process.Id != ordinaryPid && StudyWindow.OwnsBanjianWindow(process, reader) &&
                        string.Equals(process.MainModule?.FileName, Path.Combine(AppContext.BaseDirectory, "Banjian", "Banjian.App.exe"),
                            StringComparison.OrdinalIgnoreCase), $"{mode}: unexpected reader process.");
                    PumpUntil(() => noise.Snapshot().Summary!.SampledSeconds >= before.Summary!.SampledSeconds + 1,
                        $"{mode}: capture stopped during reading.", 6);
                    var reading = ReadNoise();
                    classroomPolicy!.Publish("deny");
                    WaitForReturn(reader, owner, "Host lease revocation");
                    PumpUntil(() => process.HasExited && open.IsKeyboardFocused, $"{mode}: reader exit or entry focus was lost.", 6);
                    Assert(process.ExitCode == 0 && BanjianWindowTitle(ordinaryWindow) == IndependentTitle &&
                        IsBanjianWindowVisible(ordinaryWindow) && ChildPid(ordinaryWindow) == ordinaryPid,
                        $"{mode}: unclean exit or unrelated profile was affected.");
                    SameCapture(before, reading, ReadNoise());
                    Checks.Add($"{mode}: Host denial closed the real reader, restored study foreground and entry focus, preserved the independent profile and capture.");
                    return;
                }
                nint child = Launch(owner, open);
                int childPid = ChildPid(child);
                Assert(childPid != ordinaryPid && BanjianWindowTitle(ordinaryWindow) == IndependentTitle, $"{mode}: took over the ordinary Banjian window.");
                Assert(GetWindowRect(owner, out var ownerRect) && GetWindowRect(child, out var childRect) &&
                    childRect.Left >= ownerRect.Left && childRect.Right <= ownerRect.Right &&
                    childRect.Top > ownerRect.Top && childRect.Bottom < ownerRect.Bottom,
                    $"{mode}: companion escapes the study bounds or covers its status.");
                var companion = AutomationElement.FromHandle(child);
                var returnButton = FindBanjianElement(companion, "StudyCompanionReturn");
                CaptureDesktop(owner, $"study-banjian-{mode}-overlay.png");
                var names = BanjianTexts(companion);
                Trace("companion accessible content: " + string.Join(" | ", names));
                Assert(names.Any(text => text.Contains(boardContent, StringComparison.Ordinal)),
                    $"{mode}: Banjian did not display the exact Host-scoped assignment.");
                Assert(!names.Any(text => text.Contains("录入作业", StringComparison.Ordinal) || text.Contains("修改作业", StringComparison.Ordinal)),
                    $"{mode}: companion exposes homework editing.");
                PumpUntil(() => noise.Snapshot().Summary?.SampledSeconds >= before.Summary!.SampledSeconds + 1,
                    $"{mode}: capture did not advance with companion in the foreground.");
                var during = ReadNoise();
                if (live is not null)
                {
                    evidence.Add(VerifyStudyBanjianLive(live, mode, owner, ordinaryWindow, child, window, open,
                        runtime!, livePolicy!, policyDirectory, ReadStudy, Read, ReadNoise, noise.Snapshot, before));
                    return;
                }
                var returnBounds = returnButton.Current.BoundingRectangle;
                Assert(!returnBounds.IsEmpty && !returnButton.Current.IsOffscreen, $"{mode}: return button is not inside the visible viewport.");
                ClickFixturePoint(child, new Point(returnBounds.Left + returnBounds.Width / 2, returnBounds.Top + returnBounds.Height / 2),
                    child, () => WaitForReturn(child, owner, "return"));
                Refresh();
                var afterReturn = ReadNoise();
                SameCapture(before, during, afterReturn);

                classroomPolicy?.Publish("allow");
                child = Launch(owner, open);
                if (classroomPolicy is not null)
                {
                    evidence.Add(VerifyStudyBanjianPolicy(classroomPolicy, mode, owner, ordinaryWindow, child,
                        window, open, stage, title, loud => audio.Loud = loud, ReadStudy, Read, ReadNoise, before));
                    Assert(BanjianWindowTitle(ordinaryWindow) == IndependentTitle, $"{mode}: policy change closed the ordinary Banjian window.");
                    return;
                }
                audio.Loud = true;
                PumpUntil(() => { Refresh(); return stage.IsVisible && title.Text == "注意纪律" && !IsBanjianWindowVisible(child); },
                    $"{mode}: a real Host discipline reminder did not reclaim the foreground.", 14);
                Assert(QuickForeground() == owner && window.IsVisible, $"{mode}: another window took over the discipline reminder.");
                var afterReminder = ReadNoise();
                SameCapture(before, during, afterReminder);
                CaptureDesktop(owner, $"study-banjian-{mode}-discipline.png");
                audio.Loud = false;
                school.ApplyStudy(config);
                Refresh();
                PumpUntil(() => { Refresh(); return !stage.IsVisible && open.IsEnabled; }, $"{mode}: the study entry did not return after the reminder.", 12);
                child = Launch(owner, open);

                if (manualMode)
                {
                    var ending = manual.Status();
                    var end = Read(new HostRequest(1, Guid.NewGuid(), "manual.study.command",
                        ManualStudy: new("end", ending.InstanceId, ending.Revision, ending.SessionId)));
                    Assert(end.Outcome == "Succeeded", "The current manual session could not end: " + end.ErrorCode);
                    PumpUntil(() => { Refresh(); return manual.Status().State == "Ended" && !IsBanjianWindowVisible(child); },
                        "The companion was not withdrawn when manual study ended.", 12);
                }
                else
                {
                    var oldDisplay = scheduled.Snapshot().Display!.InstanceId;
                    var replacement = config.DeepClone().AsObject();
                    replacement["version"] = new string('b', 64);
                    Volatile.Write(ref activeConfig, replacement);
                    school.ApplyStudy(replacement);
                    school.ConfirmStudyExecution(replacement, new JsonObject
                    {
                        ["confirmed"] = true, ["version"] = replacement["version"]!.DeepClone(), ["leaseSeconds"] = 86400
                    });
                    PumpUntil(() => { Refresh(); return scheduled.Snapshot().Display!.InstanceId != oldDisplay && !IsBanjianWindowVisible(child); },
                        "A newer scheduled display kept the old companion.", 12);
                    PublishHomework(2);
                    Refresh();
                    PumpUntil(() => StudyTexts().Any(text => text.Contains(boardContent, StringComparison.Ordinal)),
                        "The replacement window never received its own valid homework snapshot.", 6);
                    nint endingChild = Launch(owner, open);
                    Assert(endingChild != child && IsBanjianWindowVisible(endingChild),
                        "Scheduled end must be tested with a newly open companion.");
                    PumpUntil(() => stage.IsVisible && title.Text == "自习结束" && !IsBanjianWindowVisible(endingChild),
                        "The actual scheduled end did not withdraw its open Banjian window.", 40);
                    Assert(QuickForeground() == owner, "The end reminder did not regain the study foreground.");
                    CaptureDesktop(owner, "study-banjian-scheduled-ended.png");
                    Checks.Add("A replacement scheduled display opened a new companion; when its clock reached the actual end, the end reminder regained foreground and withdrew that currently open window.");
                }
                Assert(BanjianWindowTitle(ordinaryWindow) == IndependentTitle, $"{mode}: the normal Banjian window was closed by the test flow.");
                evidence.Add(new
                {
                    mode, owner = (long)owner, actualChildPid = childPid,
                    session = before.SessionId,
                    beforeFrames = before.Summary!.Frames, openFrames = during.Summary!.Frames,
                    afterReturnFrames = afterReturn.Summary!.Frames, afterReminderFrames = afterReminder.Summary!.Frames,
                    beforeSeconds = before.Summary.SampledSeconds, openSeconds = during.Summary.SampledSeconds,
                    afterReturnSeconds = afterReturn.Summary.SampledSeconds, afterReminderSeconds = afterReminder.Summary.SampledSeconds,
                    dpi = StudyBanjianDpi(owner)
                });
                Checks.Add($"{mode}: Win32 clicks open and return from a separate, read-only Banjian in the study bounds; same actual Host capture session accumulated frames during show, return and discipline; replacement/end withdrew the companion.");

                StudyHostState ReadStudy()
                {
                    var reply = Read(new HostRequest(1, Guid.NewGuid(), manualMode ? "manual.study.status" : "study.status"));
                    var state = reply.Study ?? throw new InvalidOperationException($"{mode}: Host omitted its study state.");
                    if (!window.IsVisible)
                        Trace($"Host display: {state.Phase}/{state.PolicyState}; selected={state.Display?.Selected}; " +
                            $"available={state.Display?.Available}; manual={state.Manual?.State}; clock={state.SchoolNow:O}; " +
                            $"homework={state.Homework?.State}/{state.Homework?.Date}; window={state.Window?.Start:O}/{state.Window?.End:O}");
                    window.Apply(state, reply.Noise ?? ReadNoise(), connection: runtime?.Snapshot());
                    return state;
                }

                void Refresh() => ReadStudy();

                async void PollStatus(object? sender, EventArgs args)
                {
                    if (polling || stop.IsCancellationRequested) return;
                    polling = true;
                    try
                    {
                        var reply = await HostClient.RequestAsync(pipe, manualMode ? "manual.study.status" : "study.status", stop.Token);
                        if (!stop.IsCancellationRequested && reply.Study is { } state) window.Apply(state, reply.Noise, connection: runtime?.Snapshot());
                    }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                    finally { polling = false; }
                }

                NoiseState ReadNoise() => Read(new HostRequest(1, Guid.NewGuid(), "noise.status")).Noise
                    ?? throw new InvalidOperationException("Real Host did not report capture evidence.");

                nint Launch(nint parent, Button button)
                {
                    window.Activate();
                    nint presented = 0;
                    ClickFixturePoint(parent, button.PointToScreen(new Point(button.ActualWidth / 2, button.ActualHeight / 2)), parent,
                        () => PumpUntil(() => (presented = QuickForeground()) != parent && presented != ordinaryWindow &&
                            BanjianWindowTitle(presented) == "班笺 · 自习", $"{mode}: native button did not present a separate Banjian HWND.", 12));
                    Assert(window.IsVisible && window.WindowState != WindowState.Minimized, $"{mode}: opening Banjian hid study.");
                    return presented;
                }
            }
            finally
            {
                Trace("stop status and audio fixture");
                statusTimer.Stop();
                stop.Cancel();
                try { frames.GetAwaiter().GetResult(); } catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            }
        }
        finally
        {
            Trace("shut down study window and private Host pipe");
            window?.Shutdown();
            stop.Cancel();
            try { server.GetAwaiter().GetResult(); } catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            Trace("dispose fixture capture services on worker");
            Task.Run(async () =>
            {
                if (runtime is not null) await runtime.DisposeAsync();
                await manual.DisposeAsync();
                await school.DisposeAsync();
                await scheduler.DisposeAsync();
                await noise.DisposeAsync();
            }).GetAwaiter().GetResult();
            Trace("fixture services disposed");
        }

        HostResponse Read(HostRequest request)
        {
            var reply = HostClient.RequestAsync(pipe, request, stop.Token);
            PumpUntil(() => reply.IsCompleted, $"{mode}: private Host request timed out: {request.Capability}", 10);
            return reply.GetAwaiter().GetResult();
        }

        void PublishHomework(int revision)
        {
            var request = school.StudyHomeworkRequest() ?? throw new InvalidOperationException($"{mode}: no bound homework scope.");
            var homework = new StudyHomeworkSnapshot(request["version"]!.GetValue<string>(), request["date"]!.GetValue<string>(),
                [new("study-banjian-assignment", revision, "物理", "本班今日作业", boardContent, [new("class", "验收班")])]);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(homework, Protocol.Json);
            school.ApplyStudyHomework(JsonNode.Parse(bytes)!.AsObject(), bytes, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        }

        void SameCapture(NoiseState first, NoiseState middle, NoiseState last) =>
            Assert(first.SessionId is not null && first.SessionId == middle.SessionId && middle.SessionId == last.SessionId &&
                first.Summary is { } start && middle.Summary is { } opened && last.Summary is { } later &&
                opened.Frames > start.Frames && later.Frames >= opened.Frames && later.SampledSeconds >= opened.SampledSeconds,
                $"{mode}: showing a companion changed the capture session or lost observations.");
    }

    private static void WaitForReturn(nint window, nint owner, string transition) =>
        PumpUntil(() => !IsBanjianWindowVisible(window) && QuickForeground() == owner,
            $"The study HWND did not regain native foreground after {transition}.", 10);

    private static AutomationElement FindBanjianElement(AutomationElement window, string id)
    {
        var condition = new PropertyCondition(AutomationElement.AutomationIdProperty, id);
        AutomationElement? result = null;
        PumpUntil(() => (result = window.FindFirst(TreeScope.Descendants, condition)) is not null,
            $"The companion did not expose {id} to UI Automation.", 10);
        return result!;
    }

    private static string[] BanjianTexts(AutomationElement tree)
    {
        var candidates = tree.FindAll(TreeScope.Descendants, System.Windows.Automation.Condition.TrueCondition);
        return candidates.Cast<AutomationElement>().Select(element => element.Current.Name).Where(name => !string.IsNullOrEmpty(name)).ToArray();
    }

    private static int ChildPid(nint hwnd)
    {
        Assert(GetWindowThreadProcessId(hwnd, out var pid) != 0 && pid != 0, "The companion HWND lacks a process.");
        return checked((int)pid);
    }

    private static string BanjianWindowTitle(nint hwnd)
    {
        if (hwnd == 0) return "";
        var result = new StringBuilder(128);
        StudyBanjianGetTitle(hwnd, result, result.Capacity);
        return result.ToString();
    }

    private static void CaptureDesktop(nint owner, string file)
    {
        Assert(GetWindowRect(owner, out var rect), "Could not measure native study HWND for its screenshot.");
        using var bitmap = new System.Drawing.Bitmap(rect.Right - rect.Left, rect.Bottom - rect.Top);
        using var graphics = System.Drawing.Graphics.FromImage(bitmap);
        graphics.CopyFromScreen(rect.Left, rect.Top, 0, 0, bitmap.Size);
        bitmap.Save(Path.Combine(_output, file), System.Drawing.Imaging.ImageFormat.Png);
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowTextW", CharSet = CharSet.Unicode)]
    private static extern int StudyBanjianGetTitle(nint hwnd, StringBuilder text, int max);
    [DllImport("user32.dll", EntryPoint = "IsWindowVisible")]
    private static extern bool IsBanjianWindowVisible(nint hwnd);
    [DllImport("user32.dll", EntryPoint = "GetDpiForWindow")]
    private static extern uint StudyBanjianDpi(nint hwnd);
}
