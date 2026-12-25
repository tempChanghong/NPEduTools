using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using NPEduTools.App;
using NPEduTools.Contracts;

internal static partial class Program
{
    private static void RunNextRecordingOptionsChecks()
    {
        string pipe = "NPEduTools.Test.next-options." + Guid.NewGuid().ToString("N");
        string path = StartupPreferencesStore.PathFor(pipe).Replace(".startup.json", ".recording.json", StringComparison.Ordinal);
        var original = new RecordingOptions("fixture", Path.Combine(_output, "A"));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        RecordingPreferencesStore.Save(path, original, replaceExisting: false);
        var expected = original with { Microphone = false, OutputDirectory = Path.Combine(_output, "B") };
        var current = original;
        int writes = 0, reads = 0;
        using var lifetime = new CancellationTokenSource();
        var dispatcher = Application.Current.Dispatcher;
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
        var client = new RecordingClient(dispatcher, pipe);
        var id = (Guid)typeof(RecordingClient).GetField("_client", WorkspaceFlags)!.GetValue(client)!;
        var server = Task.Run(() => WorkspaceProxy(pipe, request =>
        {
            Assert(Protocol.Validate(request) is null && request.Recording is null, "sync mutated the running recorder");
            var response = new HostResponse(Protocol.Version, request.RequestId, "Succeeded", null, "已确认",
                Recording: new("Idle", "准备录制"), Automatic: new(true, id, "自动录课已开启", null, []));
            if (request.Capability == "recording.automatic" && request.Automatic is { Action: not "lease" } cmd)
            {
                Assert(cmd.ClientId == id && cmd.Options is not null, "settings toggled scheduling or sent a partial update");
                if (cmd.Action == RecordingContract.CheckNextOptions)
                {
                    Interlocked.Increment(ref reads);
                    Assert(cmd.Options == current, "read-only reconciliation checked the wrong settings");
                }
                else
                {
                    Assert(cmd.Action == RecordingContract.UpdateNextOptions, "unexpected settings mutation");
                    switch (Interlocked.Increment(ref writes))
                    {
                        case 1:
                            Assert(cmd.Options == expected, "first save omitted microphone or folder");
                            current = cmd.Options!;
                            break;
                        case 2:
                            current = cmd.Options!;
                            throw new IOException("lost settings receipt");
                        default:
                            response = response with { Outcome = "Rejected", ErrorCode = "InvalidAutomaticCommand" };
                            break;
                    }
                }
            }
            return Task.FromResult(response);
        }, lifetime.Token));
        var window = new RecordingWindow(client, pipe, () => Task.FromResult(new RecordingEnvironment(true, null,
            [new("fixture", "隔离大屏", 0, 0, 1920, 1080, true)], [new("mic", "隔离麦克风", true)], [new("speaker", "隔离扬声器", true)])));
        try
        {
            Exercise(window, owner =>
            {
                PumpUntil(() => window.RecordStart.IsEnabled && client.AutomaticAvailable, "automatic fixture did not load");
                window.ShowSettingsPanel(() => { });
                window.OutputDirectory.Text = expected.OutputDirectory;
                window.MicrophoneSound.IsChecked = false;
                window.OutputDirectory.BringIntoView();
                Snapshot(window, "next-options-draft.png");
                Click(window, "SaveSettings");
                PumpUntil(() => window.RecordingPreferenceFeedback.Text.Contains("下一场自动录课"), "missing full settings confirmation");
                Assert(current == expected && RecordingWindow.ReadSavedOptions(pipe) == expected && !window.EchoHint.IsVisible,
                    "local file, next settings or echo hint disagrees");
                window.OutputDirectory.BringIntoView();
                Snapshot(window, "next-options-accepted.png");
                window.FpsChoice.SelectedIndex = 1;
                Click(window, "SaveSettings");
                PumpUntil(() => window.CheckSettings.IsVisible && window.CheckSettings.IsEnabled, "lost receipt did not offer a check");
                Assert(window.DraftStatus.Text.Contains("尚未确认") && writes == 2, "lost reply triggered a retry or success");
                Snapshot(window, "next-options-unconfirmed.png");
                Click(window, "CheckSettings");
                PumpUntil(() => !window.CheckSettings.IsVisible && window.RecordingPreferenceFeedback.Text.Contains("下一场自动录课"),
                    "checking did not reconcile the receipt");
                Assert(reads == 1 && writes == 2, "checking replayed the settings update");
                window.OutputDirectory.Text = original.OutputDirectory;
                Click(window, "SaveSettings");
                PumpUntil(() => window.DraftStatus.Text.Contains("不支持同步"), "old Host incorrectly acknowledged the new options");
                Assert(writes == 3 && current.OutputDirectory == expected.OutputDirectory && client.Automatic.Enabled &&
                    RecordingWindow.ReadSavedOptions(pipe)!.OutputDirectory == original.OutputDirectory, "fallback changed the running configuration");
                Checks.Add("Full next-session folder and mic update matched disk and pipe without toggling the schedule");
                Checks.Add("A lost reply offers a read-only check without replaying the write");
                Checks.Add("Legacy automatic Host rejection retains local settings and explains the difference");
                window.Shutdown();
            });
        }
        finally
        {
            window.Shutdown();
            client.Detach();
            lifetime.Cancel();
            var dispose = client.DisposeAsync().AsTask();
            try
            {
                PumpUntil(() => server.IsCompleted && dispose.IsCompleted, "next options fixture did not stop");
                if (server.IsFaulted) throw server.Exception!.GetBaseException();
                dispose.GetAwaiter().GetResult();
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previous);
                File.Delete(path);
            }
        }
    }

    private static void RunRecordingBitrateSettingsChecks()
    {
        RunRecordingDraftRecoveryChecks();
        RunNextRecordingOptionsChecks();
        string pipe = "NPEduTools.Test.recording-budget." + Guid.NewGuid().ToString("N");
        string path = StartupPreferencesStore.PathFor(pipe).Replace(".startup.json", ".recording.json", StringComparison.Ordinal);
        var original = new RecordingOptions("fixture", Path.GetTempPath(), FramesPerSecond: 15, SystemAudio: false, Microphone: false);
        var legacy = JsonSerializer.SerializeToNode(new { Version = 1, Options = original })!;
        legacy["Options"]!.AsObject().Remove(nameof(RecordingOptions.MaximumMegabytesPerHour));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, legacy.ToJsonString());

        using var lifetime = new CancellationTokenSource();
        var firstUpdate = new TaskCompletionSource<AutomaticRecordingCommand>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowReply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lostUpdate = new TaskCompletionSource<AutomaticRecordingCommand>(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = new RecordingState("Recording", "隔离录课进行中", Seconds: 300,
            Control: new("Automatic", Guid.NewGuid(), "fixture", 1, 1));
        RecordingState state = new("Idle", "隔离准备录制");
        var automatic = new AutomaticRecordingState(true, Guid.NewGuid(), "隔离自动录课", null, []);
        var server = Task.Run(() => WorkspaceProxy(pipe, async request =>
        {
            Assert(Protocol.Validate(request) is null && request.Recording is null, "settings sent an invalid request or changed the active recorder");
            var response = new HostResponse(Protocol.Version, request.RequestId, "Succeeded", null, "隔离回执",
                Recording: Volatile.Read(ref state), Automatic: automatic);
            if (request.Automatic is { Action: RecordingContract.SetBitrateBudgetAction } command)
            {
                if (firstUpdate.TrySetResult(command))
                {
                    await allowReply.Task.WaitAsync(lifetime.Token);
                    return response with { Recording = new("Idle", "过期的状态快照") };
                }
                Assert(lostUpdate.TrySetResult(command), "an unconfirmed budget update was replayed");
                throw new IOException("simulated lost response after accepting a settings update");
            }
            Assert(request.Capability == "recording.status" || request.Automatic?.Action == "lease", "settings toggled automatic recording");
            return response;
        }, lifetime.Token));
        var dispatcher = Application.Current.Dispatcher;
        var oldContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
        var client = new RecordingClient(dispatcher, pipe);
        var window = new RecordingWindow(client, pipe, () => Task.FromResult(new RecordingEnvironment(true, null,
            [new("fixture", "隔离测试屏幕", 0, 0, 1920, 1080, true)], [], [])));
        try
        {
            Exercise(window, owner =>
            {
                bool SessionActive() => client.StateAvailable && client.State.Control == active.Control;
                string Label(string name) => ((TextBlock)owner.FindName(name)).Text;
                var choice = (ComboBox)owner.FindName("BudgetChoice");
                var save = Button(owner, "SaveSettings");
                PumpUntil(() => Button(owner, "RecordStart").IsEnabled, "test recording state did not initialize");
                Click(owner, "EditSettings");
                Assert(Equals(choice.SelectedValue, "1000") && Label("BudgetHint").Contains("750"),
                    "old recording options without a size budget did not select the 1 GB default");
                var directory = (TextBox)owner.FindName("OutputDirectory");
                directory.Text = Path.Combine(_output, "unsaved-device-draft");
                Click(owner, "ReturnRecordingSettings");
                Volatile.Write(ref state, active);
                PumpUntil(() => SessionActive() && Button(owner, "EditActiveBudget").IsVisible, "the current session lacks a next-session budget entry");
                Click(owner, "EditActiveBudget");
                bool fpsEnabled = ((ComboBox)owner.FindName("FpsChoice")).IsEnabled;
                bool audioEnabled = ((CheckBox)owner.FindName("SystemSound")).IsEnabled;
                bool pauseEnabled = Button(owner, "RecordPause").IsEnabled;
                bool stopEnabled = Button(owner, "RecordStop").IsEnabled;
                Assert(choice.IsEnabled && !directory.IsEnabled && !fpsEnabled && !audioEnabled && pauseEnabled && stopEnabled,
                    $"active settings did not isolate the budget or blocked current controls: budget={choice.IsEnabled}, directory={directory.IsEnabled}, fps={fpsEnabled}, audio={audioEnabled}, pause={pauseEnabled}, stop={stopEnabled}");
                choice.SelectedValue = "1500";
                var nextHint = (TextBlock)owner.FindName("BudgetNextSessionHint");
                owner.MinWidth = owner.MinHeight = 0;
                owner.Width = 840; owner.Height = 600;
                choice.BringIntoView();
                Snapshot(owner, "recording-bitrate-settings-840-600.png");
                Assert(Label("BudgetHint").Contains(1125.ToString("N0", CultureInfo.CurrentCulture)) && nextHint.IsVisible,
                    $"active budget preview/visibility mismatch: value={choice.SelectedValue}, hint={Label("BudgetHint")}, " +
                    $"next-session hint visible={nextHint.IsVisible} ({nextHint.Visibility})");

                Click(owner, "SaveSettings");
                PumpUntil(() => firstUpdate.Task.IsCompleted, "no specialized automatic recording budget command arrived");
                Assert(firstUpdate.Task.Result is { MaximumMegabytesPerHour: 1500, Options: null } &&
                    RecordingWindow.ReadSavedOptions(pipe) == original with { MaximumMegabytesPerHour = 1500 },
                    "saving the next budget changed other saved preferences or sent full options over the pipe");
                Assert(SessionActive() && !save.IsEnabled && Button(owner, "RecordPause").IsEnabled && Button(owner, "RecordStop").IsEnabled,
                    "pending budget confirmation interrupted the current session or allowed duplicate saves");
                allowReply.SetResult();
                PumpUntil(() => Label("RecordingPreferenceFeedback").Contains("下一场录制生效"), "confirmation for the next session was not displayed");
                Assert(SessionActive() && Button(owner, "RecordStop").IsEnabled, "settings reply replaced a current recording snapshot");

                choice.SelectedValue = "500";
                Click(owner, "SaveSettings");
                PumpUntil(() => lostUpdate.Task.IsCompleted && Label("RecordingPreferenceFeedback").Contains("尚未确认"),
                    "lost receipt was treated as confirmed or was hidden");
                Assert(lostUpdate.Task.Result.MaximumMegabytesPerHour == 500 && Label("RecordingPreferenceFeedback").Contains("已保存到本地") &&
                    RecordingWindow.ReadSavedOptions(pipe) == original with { MaximumMegabytesPerHour = 500 } &&
                    SessionActive() && save.IsEnabled && Button(owner, "RecordStop").IsEnabled,
                    "an unknown reply lost the local settings, the retry, or the current session");
                Snapshot(owner, "recording-bitrate-settings-unconfirmed.png");
                choice.SelectedValue = "1500";
                Click(owner, "ReturnRecordingSettings");
                Click(owner, "EditActiveBudget");
                Assert(directory.Text == original.OutputDirectory, "active editor restored an unrelated device draft");
                Volatile.Write(ref state, new RecordingState("Saved", "本场已保存"));
                PumpUntil(() => window.RecordStart.IsVisible && directory.IsEnabled, "capture controls did not return");
                Assert(directory.Text == Path.Combine(_output, "unsaved-device-draft") && Equals(choice.SelectedValue, "1500") &&
                    RecordingWindow.ReadSavedOptions(pipe) == original with { MaximumMegabytesPerHour = 500 },
                    "budget editor lost the parked folder, revived an old budget or wrote an unsaved draft");
                Checks.Add("Leaving the budget editor preserves a separate parked folder through the end of recording");
                Checks.Add("Legacy defaults to 1 GB; active editor persists only the next session budget and preserves pause/stop. Named-pipe confirmation and lost receipt remain distinct.");
                window.Shutdown();
            });
        }
        finally
        {
            window.Shutdown();
            client.Detach();
            lifetime.Cancel();
            var dispose = client.DisposeAsync().AsTask();
            try
            {
                PumpUntil(() => server.IsCompleted && dispose.IsCompleted, "isolated budget fixture did not stop");
                if (server.IsFaulted) throw server.Exception!.GetBaseException();
                dispose.GetAwaiter().GetResult();
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(oldContext);
                File.Delete(path);
            }
        }
    }
}
