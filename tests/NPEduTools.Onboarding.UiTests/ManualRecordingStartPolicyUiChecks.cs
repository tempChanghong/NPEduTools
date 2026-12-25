using System.Collections.Concurrent;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using NPEduTools.App;
using NPEduTools.Contracts;

internal static partial class Program
{
    private static void RunManualRecordingStartPolicyChecks()
    {
        var dispatcher = Application.Current.Dispatcher;
        string pipe = "NPEduTools.Test.recording-start-policy." + Guid.NewGuid().ToString("N");
        const string displayId = "display-front", speakerA = "speaker-a", speakerB = "speaker-b", micId = "mic-teacher";
        var display = new RecordingDisplay(displayId, "前排教学大屏", 0, 0, 1920, 1080, true);
        int displayLeft = 0; bool useSecondSpeaker = false;
        RecordingEnvironment Inventory() => new(true, null, [display with { Left = displayLeft }], [new(micId, "讲台麦克风", true)],
            [new(speakerA, "讲台扬声器", !useSecondSpeaker), new(speakerB, "教室扩声器", useSecondSpeaker)]);
        var mode = "unknown";
        bool rejectAuthorizedStart = false;
        Guid host = Guid.NewGuid(), ticket = Guid.NewGuid();
        string version = new('e', 64);
        int reads = 0, statusReads = 0;
        var writes = new ConcurrentQueue<HostRequest>();
        RecordingState state = new("Idle", "准备录制");
        var automatic = new AutomaticRecordingState(false, Guid.Empty, "自动录课未启用", null, []);
        using var lifetime = new CancellationTokenSource();
        var server = Task.Run(() => WorkspaceProxy(pipe, request =>
        {
            var rule = Volatile.Read(ref mode);
            var protection = new NoiseProtectionState(false, true, host, null, ManagementSource: "School",
                ClassroomPolicy: new(version, "deny", "deny", StartManualRecording: rule));
            var reply = new HostResponse(1, request.RequestId, "Succeeded", null, "", Recording: Volatile.Read(ref state), Automatic: automatic);
            if (request.Capability == ClassroomActionAccess.ManualRecordingStatusCapability)
            {
                Interlocked.Increment(ref reads);
                reply = rule switch
                {
                    "unknown" => reply with { Outcome = "Rejected", ErrorCode = "PolicyUnavailable", Message = "无法读取策略" },
                    "old" => reply with { Outcome = "Rejected", ErrorCode = "UnknownCapability", Message = "Older fixture" },
                    _ => reply with { NoiseProtection = protection }
                };
            }
            else if (request.Capability == "noise.management.command")
            {
                writes.Enqueue(request);
                reply = reply with { NoiseProtection = protection with { Ticket = ticket } };
            }
            else if (request.Recording is { } command)
            {
                writes.Enqueue(request);
                if (command.Action == "start" && Volatile.Read(ref rejectAuthorizedStart))
                    return Task.FromResult(reply with { Outcome = "Rejected", ErrorCode = "MANAGEMENT_REQUIRED",
                        Message = "请重新核对本班权限和本次录课设置。" });
                var next = command.Action switch
                {
                    "start" => new RecordingState("Recording", "正在录制所选屏幕", 5, 40, 42000, Control: new("Manual", Guid.NewGuid(), "", 0, 0)),
                    "pause" => state with { Phase = "Paused", Message = "已暂停录制" },
                    "resume" => state with { Phase = "Recording", Message = "已继续录制" },
                    "stop" => new RecordingState("Saved", "已保存", OutputFile: Path.Combine(_output, "synthetic.mp4")),
                    _ => throw new InvalidOperationException("Unexpected recording action")
                };
                Volatile.Write(ref state, next); reply = reply with { Recording = next };
            }
            else if (request.Capability == "recording.status") Interlocked.Increment(ref statusReads);
            else if (request.Automatic?.Action != "lease") writes.Enqueue(request);
            return Task.FromResult(reply);
        }, lifetime.Token));
        var client = dispatcher.Invoke(() => new RecordingClient(dispatcher, pipe), DispatcherPriority.Normal);
        var window = new RecordingWindow(client, pipe, () => Task.FromResult(Inventory()));
        try
        {
            Exercise(window, owner =>
            {
                string Label(string id) => ((TextBlock)window.FindName(id)).Text;
                void Start() => Click(window, "RecordStart");
                void ExpectReady() => PumpUntil(() => Button(window, "RecordStart").IsEnabled, "manual recording did not become ready");
                ExpectReady();
                window.Width = 1160; window.Height = 780;
                Assert(Label("ReadyDisplay").Contains("前排教学大屏") && Label("ReadyMicrophone").Contains("讲台麦克风") &&
                    Label("ReadySpeaker").Contains("讲台扬声器"), "the initial summary hid one of the actual sources");
                Snapshot(window, "01-wide-ready-sources.png");
                Start(); PumpUntil(() => Label("RecordingError").Contains("无法核实"), "an uncertain rule was accepted");
                Volatile.Write(ref mode, "deny"); Start(); PumpUntil(() => Label("RecordingError").Contains("学校已禁止"), "school denial missing");
                Assert(writes.IsEmpty, "unknown policy or denial sent a mutation");
                Checks.Add("Source summary resolves Windows default endpoints by name. Unknown and denied policies emit zero mutations.");
                Click(window, "EditSettings"); Check(window, "MicrophoneSound").IsChecked = false; Click(window, "SaveSettings");
                Assert(RecordingWindow.ReadSavedOptions(pipe) is { Microphone: false }, "authorization fixture did not save the microphone selection");
                window.MinHeight = 0; window.Width = 840; window.Height = 480;
                Volatile.Write(ref mode, "both");
                var verification = window.StartVerification;
                void Press(Button button) => button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                void OpenVerification()
                {
                    Start();
                    PumpUntil(() => verification.IsVisible, "recording start did not open inline verification");
                    window.UpdateLayout();
                    string expectedSpeaker = useSecondSpeaker ? "教室扩声器" : "讲台扬声器";
                    Assert(Window.GetWindow(verification) == window && !window.RecordingHeading.IsVisible &&
                        !window.RecordingBodyScroll.IsVisible && !window.RecordingCommandBar.IsVisible &&
                        !Application.Current.Windows.OfType<NoiseManagementDialog>().Any(d => d.IsVisible),
                        "verification opened a new window or left recording actions visible");
                    Assert(verification.ManagementHeading.Text == "开始手动录课 · 管理验证" &&
                        verification.ManagementTarget.Text.Contains("前排教学大屏") && verification.ManagementTarget.Text.Contains("1920 × 1080") &&
                        verification.TargetDetail.Text.Contains(expectedSpeaker) && verification.TargetDetail.Text.Contains("麦克风　　关闭") &&
                        verification.UsbInstructions.Text.Contains("开始录制后即可拔出") && Equals(verification.SubmitManagement.Content, "验证并开始录制"),
                        "verification did not identify the selected screen, both audio choices and the recording action");
                }
                void VerifyStart(string scenario, Func<bool> finished)
                {
                    OpenVerification();
                    if (scenario == "change-default") useSecondSpeaker = true;
                    if (scenario == "move-screen") displayLeft += 1920;
                    if (scenario == "accept") Snapshot(window, "02-narrow-verify-sources.png");
                    verification.ManagementPassword.Password = "synthetic-admin-key";
                    Press(verification.SubmitManagement);
                    Press(verification.SubmitManagement);
                    PumpUntil(finished, "recording verification did not settle: " + scenario);
                    Assert(!verification.IsVisible && verification.ManagementPassword.Password.Length == 0, "verification was not cleared");
                }
                OpenVerification();
                verification.ManagementPassword.Password = "discard-on-cancel";
                Press(verification.CancelManagement);
                PumpUntil(() => Label("RecordingError").Contains("已取消") && window.RecordStart.IsEnabled, "cancel did not restore the start action");
                Assert(verification.ManagementPassword.Password.Length == 0 &&
                    System.Windows.Input.FocusManager.GetFocusedElement(window) == window.RecordStart, "cancel retained the password or lost focus");
                OpenVerification();
                verification.ManagementPassword.Password = "discard-on-takeover";
                Volatile.Write(ref state, new RecordingState("Recording", "自动录课进行中", Control: new("Automatic", Guid.NewGuid(), "", 0, 0)));
                PumpUntil(() => !verification.IsVisible && window.RecordStop.IsVisible, "automatic takeover left stale verification visible");
                Assert(verification.ManagementPassword.Password.Length == 0 && writes.IsEmpty, "automatic takeover retained a password or sent a request");
                Volatile.Write(ref state, new RecordingState("Idle", "准备录制"));
                ExpectReady();
                Checks.Add("Automatic recording preempts the embedded start verification and clears the unsent password.");
                Assert(writes.IsEmpty, "cancelling credential entry sent a write");
                foreach (string change in new[] { "change-default", "move-screen" })
                {
                    VerifyStart(change, () => Button(window, "RecordStart").IsEnabled && Label("RecordingError").Contains("来源已变化"));
                    Assert(writes.All(r => r.NoiseManagement?.Purpose == "start-manual-recording"),
                        "recording started despite a changed default endpoint or screen capture region");
                }
                Checks.Add("No recording starts after cancellation, a default-audio change, or a moved capture screen during authentication.");
                VerifyStart("accept", () => Label("RecordingPhase") == "录制中");
                var issued = writes.TakeLast(2).ToArray();
                Assert(writes.Count == 4 && issued is [{ NoiseManagement: { RecordingTarget: { Options: { SystemAudio: true, Microphone: false } } target } grant },
                    { Recording: { Action: "start" } startRequest }] && target == startRequest &&
                    grant.ClassroomPolicyVersion == version && grant.TargetRequestId == issued[1].RequestId &&
                    issued[1].NoiseAuthorization == ticket && target.ClientId is not null && target.Options.SpeakerId == speakerB &&
                    target.Options.Display == displayId, "submitted recording did not match its single authorized target");
                Assert(RecordingWindow.ReadSavedOptions(pipe) is { SpeakerId: "default", Microphone: false },
                    "the transient pinned endpoint became the teacher's long-term preference");
                Snapshot(window, "03-narrow-recording.png");
                Volatile.Write(ref mode, "deny"); int priorReads = Volatile.Read(ref reads);
                Click(window, "RecordPause"); PumpUntil(() => Label("RecordingPhase") == "已暂停", "pause unavailable");
                Click(window, "RecordPause"); PumpUntil(() => Label("RecordingPhase") == "录制中", "resume unavailable");
                Click(window, "RecordStop");
                Assert(window.StopReview.IsVisible, "stop bypassed inline review");
                window.StopReview.AcceptButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                PumpUntil(() => Label("RecordingPhase") == "已保存", "stop unavailable");
                var controls = writes.TakeLast(3).ToArray();
                Assert(controls.Select(r => r.Recording?.Action).SequenceEqual(["pause", "resume", "stop"]) &&
                    controls.All(r => r.NoiseAuthorization is null && r.Recording?.Control?.SessionId == controls[0].Recording?.Control?.SessionId) &&
                    priorReads == Volatile.Read(ref reads), "an in-session control took a start grant or changed sessions");
                Checks.Add("Both factors authorize exactly one named-screen/explicit-audio start; pause, resume and stop stay tied to the original session.");
                int writesAfterSave = writes.Count;
                Start();
                PumpUntil(() => Label("RecordingError").Contains("学校已禁止"), "the previous saved result cleared the next start denial");
                int afterDenial = Volatile.Read(ref statusReads);
                PumpUntil(() => Volatile.Read(ref statusReads) >= afterDenial + 2, "saved-state polling stopped");
                Assert(Label("RecordingPhase") == "已保存" && Label("RecordingError").Contains("学校已禁止") && writes.Count == writesAfterSave,
                    "saved-state refresh hid the denied start or started another recording");
                Snapshot(window, "04-narrow-denied-after-save.png");
                Checks.Add("An explicit denial of the next recording survives refresh of the previously saved result, with zero extra writes.");
                Volatile.Write(ref mode, "both"); Volatile.Write(ref rejectAuthorizedStart, true);
                int beforeRejectedStart = writes.Count;
                VerifyStart("host-rejected", () => Label("RecordingStartRefusal").Contains("本次录课未开始") &&
                    Label("RecordingStartRefusal").Contains("重新核对本班权限"));
                int afterHostReply = Volatile.Read(ref statusReads);
                PumpUntil(() => Volatile.Read(ref statusReads) >= afterHostReply + 2, "post-rejection status polling stalled");
                Assert(Label("RecordingStartRefusal").Contains("本次录课未开始") && Label("RecordingPhase") == "已保存" &&
                    !Label("RecordingMessage").Contains("未确认") && Button(window, "OpenVideo") is { IsVisible: true, IsEnabled: true } &&
                    client.State.OutputFile == Path.Combine(_output, "synthetic.mp4") && writes.Count == beforeRejectedStart + 2,
                    "a confirmed Host refusal was retried, lost its reason, or hid the original saved video");
                Snapshot(window, "05-narrow-host-refused-original-saved.png");
                Checks.Add("A confirmed Host MANAGEMENT_REQUIRED after authorization retains its actual saved recording and the explicit refusal across normal refresh.");
                Volatile.Write(ref rejectAuthorizedStart, false);
                Volatile.Write(ref mode, "either");
                OpenVerification();
                verification.ManagementPassword.Password = "discard-on-switch";
                verification.UsbChoice.IsChecked = true;
                Assert(!verification.ManagementPassword.IsVisible && verification.ManagementPassword.Password.Length == 0 &&
                    verification.UsbHint.IsVisible, "switching recording verification to USB retained a password");
                int beforeUsb = writes.Count;
                Press(verification.SubmitManagement);
                PumpUntil(() => Label("RecordingPhase") == "录制中", "USB verification did not start recording");
                Assert(writes.Skip(beforeUsb).ToArray() is [{ NoiseManagement: { Secret: null, RecordingTarget: { } usbTarget } },
                    { Recording: { } usbStart, NoiseAuthorization: { } usbTicket }] && usbTarget == usbStart && usbTicket == ticket,
                    "USB recording sent a password or did not use its own target and grant");
                Click(window, "RecordStop");
                Assert(window.StopReview.IsVisible, "stop bypassed inline review");
                window.StopReview.AcceptButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                PumpUntil(() => Label("RecordingPhase") == "已保存", "USB recording did not stop");
                Checks.Add("Switching to teacher USB clears the typed password and authorizes exactly the displayed recording sources.");
                Volatile.Write(ref mode, "old"); int before = writes.Count; Start();
                PumpUntil(() => Label("RecordingPhase") == "录制中", "an old Host could not start");
                Assert(writes.Count == before + 1 && writes.Last() is { NoiseAuthorization: null, Recording.Options.SpeakerId: "default" },
                    "legacy start changed the user's default-source or added a ticket");
                Checks.Add("Explicit UnknownCapability alone restores the legacy unmodified start. Default audio preference remains portable.");
                window.Shutdown();
            });
        }
        finally
        {
            window.Shutdown(); client.Detach(); lifetime.Cancel();
            var done = client.DisposeAsync().AsTask(); PumpUntil(() => done.IsCompleted, "recording client did not stop"); done.GetAwaiter().GetResult();
            try { server.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
            string preferences = StartupPreferencesStore.PathFor(pipe).Replace(".startup.json", ".recording.json", StringComparison.Ordinal);
            if (File.Exists(preferences)) File.Delete(preferences);
        }
    }
}
