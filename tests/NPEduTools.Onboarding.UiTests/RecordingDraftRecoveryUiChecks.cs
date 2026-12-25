using System.Collections.Concurrent;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using NPEduTools.App;
using NPEduTools.Contracts;

internal static partial class Program
{
    private static void RunRecordingDraftRecoveryChecks()
    {
        CheckRecordingDraft(saved: false, ready: true);
        CheckRecordingDraft(saved: false, ready: false);
        CheckRecordingDraft(saved: true, ready: false);
        CheckRecordingDraft(saved: false, ready: false, probeThrows: true);
        CheckRecordingDraft(saved: true, ready: false, probeThrows: true);
    }

    private static void CheckRecordingDraft(bool saved, bool ready, bool probeThrows = false)
    {
        string pipe = "NPEduTools.Test.recording-draft." + Guid.NewGuid().ToString("N");
        string path = StartupPreferencesStore.PathFor(pipe).Replace(".startup.json", ".recording.json", StringComparison.Ordinal);
        var baseline = saved
            ? new RecordingOptions("rear", Path.Combine(_output, "已保存目录"), SpeakerId: "speaker", MicrophoneId: "mic")
            : new RecordingOptions("front", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "NPEduTools"));
        if (saved)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            RecordingPreferencesStore.Save(path, baseline, replaceExisting: false);
        }
        var catalog = new RecordingEnvironment(true, null,
            [new("front", "讲台屏幕", 0, 0, 1920, 1080, true), new("rear", "后排屏幕", 1920, 0, 1920, 1080, false)],
            [new("mic", "讲台麦克风", true)], [new("speaker", "讲台扬声器", true)]);
        const string fault = "未能检测录制组件";
        var retry = new TaskCompletionSource<RecordingEnvironment>(TaskCreationOptions.RunContinuationsAsynchronously);
        int probes = 0;
        Task<RecordingEnvironment> Probe() => (++probes) switch
        {
            1 when probeThrows => Task.FromException<RecordingEnvironment>(new IOException(fault)),
            1 when !ready => Task.FromResult(catalog with
            {
                Ready = false, Error = fault,
                Displays = [catalog.Displays[0] with { Primary = false }, catalog.Displays[1] with { Primary = true }]
            }),
            2 => retry.Task,
            _ => Task.FromResult(catalog)
        };

        var starts = new ConcurrentQueue<RecordingOptions>();
        using var lifetime = new CancellationTokenSource();
        var protection = new NoiseProtectionState(false, true, Guid.NewGuid(), null);
        var server = Task.Run(() => WorkspaceProxy(pipe, request =>
        {
            var reply = new HostResponse(Protocol.Version, request.RequestId, "Succeeded", null, "",
                Recording: new("Idle", "准备录制"), Automatic: new(false, Guid.Empty, "自动录课未开启", null, [], NextState: "Disabled"));
            if (request.Capability == ClassroomActionAccess.ManualRecordingStatusCapability)
                reply = reply with { NoiseProtection = protection };
            if (request.Recording is { Action: "start", Options: { } options })
            {
                starts.Enqueue(options);
                // Inspect the actual request without starting a recorder.
                reply = reply with { Outcome = "Rejected", ErrorCode = saved ? "BUSY" : "CLASSROOM_ACTION_DENIED", Message = "隔离后台拒绝录制" };
            }
            return Task.FromResult(reply);
        }, lifetime.Token));
        var dispatcher = Application.Current.Dispatcher;
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
        var client = new RecordingClient(dispatcher, pipe);
        var window = new RecordingWindow(client, pipe, Probe);
        try
        {
            Exercise(window, owner =>
            {
                void CheckStart(RecordingOptions expected)
                {
                    int before = starts.Count;
                    var folder = window.IdleRecordingSummary.IsVisible ? window.ReadyDirectory.Text : window.OutputDirectory.Text;
                    Assert(folder == expected.OutputDirectory, "recording page showed the wrong directory");
                    Click(owner, "RecordStart");
                    PumpUntil(() => starts.Count > before && window.RecordStart.IsEnabled, "no recording request received");
                    Assert(starts.Count == before + 1 && starts.Last() == expected && RecordingWindow.ReadSavedOptions(pipe) == expected,
                        "start request, disk preferences and expected settings diverged");
                }

                PumpUntil(() => probes == 1 && client.StateAvailable && window.EditSettings.IsEnabled, "initial probe unavailable");
                Click(owner, "EditSettings");
                var draft = baseline with
                {
                    OutputDirectory = Path.Combine(_output, "临时录课"), Microphone = false, MaximumMegabytesPerHour = 1500,
                    Display = probeThrows ? baseline.Display : saved ? "front" : "rear",
                    SpeakerId = probeThrows || saved ? "default" : "speaker"
                };
                if (!ready)
                {
                    window.OutputDirectory.Text = draft.OutputDirectory;
                    Assert(!window.RecordStart.IsEnabled && !window.SaveSettings.IsEnabled && window.ResetDraft.IsVisible,
                        "failed probe enabled recording or lost the unsaved change");
                    Click(owner, "ResetDraft");
                    Assert(window.RecordingError.Text == fault && window.OutputDirectory.Text == baseline.OutputDirectory,
                        "reset hid the device fault or kept the draft");
                }
                window.OutputDirectory.Text = draft.OutputDirectory;
                window.MicrophoneSound.IsChecked = false;
                window.BudgetChoice.SelectedValue = "1500";
                if (!probeThrows) window.DisplayChoice.SelectedValue = draft.Display;
                window.SpeakerChoice.SelectedValue = draft.SpeakerId;
                Click(owner, "ReturnRecordingSettings");
                Assert(Equals(window.EditSettings.Content, "继续编辑") && window.ReadyDirectory.Text == baseline.OutputDirectory,
                    "return did not park the draft");
                Click(owner, "EditSettings");
                Click(owner, "RefreshDevicesButton");
                Assert(probes == 2 && !window.SaveSettings.IsEnabled && !window.RecordStart.IsEnabled, "probe did not freeze capture");
                if (saved || probeThrows) Click(owner, "ReturnRecordingSettings");
                retry.SetResult(catalog);
                PumpUntil(() => window.RecordStart.IsEnabled, "retry never recovered");
                if (!saved && !probeThrows) Click(owner, "ReturnRecordingSettings");
                Assert(window.RecordingError.Text == "" && window.ReadyMicrophone.Text.Contains("讲台麦克风") &&
                    window.ReadyDisplay.Text == (saved ? "后排屏幕" : "讲台屏幕") &&
                    RecordingWindow.ReadSavedOptions(pipe) == (saved ? baseline : null), "retry altered original sources or disk preferences");
                CheckStart(baseline);

                Click(owner, "EditSettings");
                Assert(window.OutputDirectory.Text == draft.OutputDirectory && window.MicrophoneSound.IsChecked == false &&
                    Equals(window.BudgetChoice.SelectedValue, "1500") && Equals(window.DisplayChoice.SelectedValue, draft.Display) &&
                    Equals(window.SpeakerChoice.SelectedValue, draft.SpeakerId) && Equals(window.RecordStart.Content, "保存并开始录制"),
                    "draft was lost or adopted as the baseline");
                window.OutputDirectory.Text = "relative";
                Click(owner, "SaveSettings");
                Assert(window.RecordingError.Text.Contains("完整的保存目录"), "invalid path did not explain the error");
                Click(owner, "ReturnRecordingSettings");
                Assert(window.RecordingError.Text == (client.State.Error ?? "") && window.ReadyDirectory.Text == baseline.OutputDirectory,
                    "return retained the path error or cleared the backend error: " + window.RecordingError.Text);
                Click(owner, "EditSettings");
                Click(owner, "SaveSettings");
                Assert(window.RecordingError.Text.Contains("完整的保存目录"), "invalid path was silently saved");
                window.OutputDirectory.Text = draft.OutputDirectory;
                Assert(window.RecordingError.Text == (client.State.Error ?? "") && RecordingWindow.ReadSavedOptions(pipe) == baseline,
                    "correcting a path retained the error or saved it prematurely");
                if (!probeThrows)
                {
                    Click(owner, "SaveSettings");
                    Assert(RecordingWindow.ReadSavedOptions(pipe) == draft, "explicit save did not persist the draft");
                }
                // Also exercise the editor's combined save-and-start action after a probe exception.
                CheckStart(draft);
                Checks.Add($"Recording draft survives retry and starts use only committed options (saved={saved}, ready={ready}, exception={probeThrows}).");
                window.Shutdown();
            });
        }
        finally
        {
            window.Shutdown(); client.Detach(); lifetime.Cancel();
            var done = client.DisposeAsync().AsTask();
            PumpUntil(() => done.IsCompleted, "recording draft client did not stop");
            SynchronizationContext.SetSynchronizationContext(previous);
            File.Delete(path);
            done.GetAwaiter().GetResult();
            try { server.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
        }
    }
}
