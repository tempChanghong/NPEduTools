using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using NPEduTools.App;
using NPEduTools.Contracts;

internal static partial class Program
{
    private static void RunRecordingPreferencesChecks()
    {
        RunRecordingProbeEditingChecks();
        RunRecordingDeviceSelectionChecks();
        foreach (string scenario in new[]
            { "version", "null-options", "invalid-options", "oversized", "invalid-json", "changed-damage", "backup-lock", "locked", "valid", "absent" })
            RunRecordingPreferencesCheck(scenario);
    }

    private static void RunRecordingPreferencesCheck(string scenario)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        string pipe = "NPEduTools.Test.recording-preferences." + Guid.NewGuid().ToString("N");
        string path = StartupPreferencesStore.PathFor(pipe).Replace(".startup.json", ".recording.json", StringComparison.Ordinal);
        var options = new RecordingOptions("fixture", Path.GetTempPath(), FramesPerSecond: 15, MaximumHeight: 720,
            SystemAudio: false, Microphone: false);
        string valid = JsonSerializer.Serialize(new { Version = 1, Options = options });
        string? content = scenario switch
        {
            "version" => JsonSerializer.Serialize(new { Version = 999, Options = options }),
            "null-options" => "{\"Version\":1,\"Options\":null}",
            "invalid-options" => JsonSerializer.Serialize(new { Version = 1, Options = options with { FramesPerSecond = 60 } }),
            "oversized" => new string(' ', 16385),
            "invalid-json" or "changed-damage" or "backup-lock" => "{",
            "valid" or "locked" => valid,
            _ => null
        };
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (content is not null) File.WriteAllText(path, content);
        byte[]? original = content is null ? null : File.ReadAllBytes(path);
        var type = typeof(RecordingWindow).Assembly.GetType("NPEduTools.App.RecordingClient")!;
        var client = Activator.CreateInstance(type, [Application.Current.Dispatcher, pipe])!;
        type.GetMethod("Detach")!.Invoke(client, null);
        var poll = (Task)type.GetField("_poll", flags)!.GetValue(client)!;
        PumpUntil(() => poll.IsCompleted, "isolated preferences client did not stop its poll");
        type.GetMethod("Apply", flags)!.Invoke(client,
            [new HostResponse(Protocol.Version, Guid.NewGuid(), "Succeeded", null, "隔离状态", Recording: new("Idle", "隔离准备录制"))]);
        Func<Task<RecordingEnvironment>> probe = () => Task.FromResult(new RecordingEnvironment(true, null,
            [new("fixture", "隔离测试屏幕", 0, 0, 1920, 1080, true)], [], []));
        var constructor = typeof(RecordingWindow).GetConstructors(flags).Single(c => c.GetParameters().Length == 3);
        RecordingWindow? window = null;
        bool invalid = scenario is not ("valid" or "absent");
        FileStream? held = null;
        try
        {
            if (scenario == "locked") held = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            window = (RecordingWindow)constructor.Invoke([client, pipe, probe]);
            Exercise(window, owner =>
            {
                try
                {
                    string Feedback() => ((TextBlock)owner.FindName("RecordingError")).Text;
                    string Warning() => ((TextBlock)owner.FindName("PreferenceWarningText")).Text;
                    string[] Backups() => Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".damaged.*.bak");
                    Assert(Button(owner, "RecordStart").IsEnabled, "preferences problem prevents choosing temporary options with a ready synthetic device");
                    if (invalid)
                    {
                        Assert(Warning().Contains(scenario == "locked" ? "暂时无法读取" : "原文件已保留"),
                            "unreadable preferences did not explain their state");
                        Assert(((TextBox)owner.FindName("OutputDirectory")).Text != options.OutputDirectory, "invalid file partially applied saved options");
                    }
                    else if (scenario == "valid")
                    {
                        Assert(((TextBox)owner.FindName("OutputDirectory")).Text == options.OutputDirectory &&
                            ((ComboBox)owner.FindName("FpsChoice")).SelectedIndex == 1 &&
                            ((ComboBox)owner.FindName("QualityChoice")).SelectedIndex == 1, "valid preferences were not restored");
                    }
                    Click(owner, "EditSettings");
                    Check(owner, "SystemSound").IsChecked = Check(owner, "MicrophoneSound").IsChecked = false;
                    Assert(!invalid || !Button(owner, "SaveSettings").IsEnabled,
                        "T12: save is offered for unreadable preferences, but cannot persist anything");
                    Click(owner, "SaveSettings"); // Saves only isolated preferences; never click Start.
                    if (invalid)
                    {
                        if (scenario == "locked")
                        {
                            Assert(!Button(owner, "BeginPreferenceRecovery").IsVisible && Button(owner, "ReloadPreferences").IsVisible,
                                "a sharing violation must expose re-read only");
                            held!.Dispose();
                            Click(owner, "ReloadPreferences");
                            Assert(((TextBox)owner.FindName("OutputDirectory")).Text == options.OutputDirectory &&
                                Button(owner, "SaveSettings").IsEnabled && Backups().Length == 0 &&
                                File.ReadAllBytes(path).SequenceEqual(original!),
                                "the same window did not restore the original choices after the file lock cleared");
                            Checks.Add("locked: same recording window re-reads after an actual exclusive lock; no reset or backup");
                            return;
                        }
                        Assert(File.ReadAllBytes(path).SequenceEqual(original!), "invalid preferences were silently overwritten");
                        Assert(Warning().Contains("原文件已保留") && Button(owner, "BeginPreferenceRecovery").IsVisible,
                            "the damaged file warning disappeared or offered no recovery");
                        if (scenario == "version")
                        {
                            owner.Width = 540; owner.Height = 630;
                            Snapshot(owner, "invalid-preferences-minimum.png");
                            Click(owner, "BeginPreferenceRecovery");
                            Snapshot(owner, "invalid-preferences-confirmation.png");
                            var cancel = Button(owner, "CancelPreferenceRecovery");
                            Assert(cancel.IsKeyboardFocused && !Button(owner, "RecordStart").IsEnabled,
                                "confirmation did not focus cancel or suspend starting a recording");
                            cancel.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(cancel)!,
                                Environment.TickCount, Key.Escape) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
                            Assert(Button(owner, "BeginPreferenceRecovery").IsKeyboardFocused && Button(owner, "RecordStart").IsEnabled &&
                                File.ReadAllBytes(path).SequenceEqual(original!) && Backups().Length == 0,
                                "Escape did not cancel recovery without changing the original file");
                            Click(owner, "BeginPreferenceRecovery");
                            File.WriteAllText(path, valid);
                            Click(owner, "ConfirmPreferenceRecovery");
                            Assert(File.ReadAllText(path) == valid && Backups().Length == 0 && Button(owner, "SaveSettings").IsEnabled,
                                "recovery clobbered a newly repaired preferences file");
                            Checks.Add("version: Escape cancels and restores focus; a repaired file arriving during confirmation is loaded without replacing it");
                        }
                        else if (scenario == "changed-damage")
                        {
                            Click(owner, "BeginPreferenceRecovery");
                            File.WriteAllText(path, "[");
                            Click(owner, "ConfirmPreferenceRecovery");
                            Assert(File.ReadAllText(path) == "[" && Backups().Length == 0 && Warning().Contains("已变化") &&
                                !Button(owner, "SaveSettings").IsEnabled,
                                "the same-size damaged file changed during confirmation and was still reset");
                            Checks.Add("changed-damage: changing a damaged file while confirmation is open preserves the newer bytes");
                        }
                        else if (scenario == "backup-lock")
                        {
                            Click(owner, "BeginPreferenceRecovery");
                            using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                            {
                                Click(owner, "ConfirmPreferenceRecovery");
                                Assert(Warning().Contains("未能备份") && !Button(owner, "SaveSettings").IsEnabled,
                                    "a failed backup was treated as a successful reset");
                            }
                            Assert(File.ReadAllBytes(path).SequenceEqual(original!) && Backups().Length == 0,
                                "a failed backup altered preferences");
                            Click(owner, "BeginPreferenceRecovery");
                            Click(owner, "ConfirmPreferenceRecovery");
                            Assert(!File.Exists(path) && Backups().Length == 1, "failed backup could not be retried after releasing the lock");
                            File.WriteAllText(path, valid);
                            Check(owner, "SystemSound").IsChecked = Check(owner, "MicrophoneSound").IsChecked = false;
                            Click(owner, "SaveSettings");
                            Assert(File.ReadAllText(path) == valid && Warning().Contains("请先重新读取"),
                                "saving a reset form overwrote a file that appeared after the backup");
                            Checks.Add("backup-lock: failed backup can be retried, and a recreated preferences file wins over the reset draft");
                        }
                        else if (scenario is "invalid-json" or "oversized")
                        {
                            Click(owner, "ConfirmPreferenceRecovery"); // Cannot run before arming the confirmation.
                            Assert(File.ReadAllBytes(path).SequenceEqual(original!) && Backups().Length == 0,
                                "recovery before confirmation mutated files");
                            Click(owner, "BeginPreferenceRecovery");
                            Click(owner, "CancelPreferenceRecovery");
                            Assert(File.ReadAllBytes(path).SequenceEqual(original!) && Backups().Length == 0,
                                "cancel failed to preserve original preferences");
                            Click(owner, "BeginPreferenceRecovery");
                            Click(owner, "ConfirmPreferenceRecovery");
                            Assert(!File.Exists(path) && Backups() is { Length: 1 } && File.ReadAllBytes(Backups()[0]).SequenceEqual(original!) &&
                                Button(owner, "SaveSettings").IsEnabled,
                                "confirmed recovery did not back up exact bytes or unlock saving");
                            Check(owner, "SystemSound").IsChecked = Check(owner, "MicrophoneSound").IsChecked = false;
                            Click(owner, "SaveSettings");
                            Assert(RecordingWindow.ReadSavedOptions(pipe) is { Display: "fixture", Microphone: false } &&
                                File.ReadAllBytes(Backups()[0]).SequenceEqual(original!), "new preferences were not saved separately from the backup");
                            Checks.Add(scenario + ": confirmed recovery preserved all original bytes and subsequent save produced a readable replacement");
                        }
                    }
                    else
                    {
                        var saved = (RecordingOptions?)typeof(RecordingWindow).GetMethod("ReadSavedOptions", BindingFlags.Static | BindingFlags.NonPublic)!
                            .Invoke(null, [pipe]);
                        var receipt = (TextBlock)owner.FindName("RecordingPreferenceFeedback");
                        Assert(saved?.Display == "fixture" && receipt.Text.Contains("已保存到本地") &&
                            receipt.Text.Contains("尚未确认") && Feedback() == "" && !Button(owner, "SaveSettings").IsVisible,
                            "detached settings save must distinguish a successful local save from the unconfirmed Host update");
                        Click(owner, "EditSettings");
                        Assert(receipt.Text == "", "the old receipt survived a new settings edit");
                    }
                    Checks.Add(scenario + ": actual recording window opens with a synthetic device; invalid file remains intact, or healthy settings load and save");
                }
                finally { window.Shutdown(); }
            });
            if (scenario == "version")
            {
                window = (RecordingWindow)constructor.Invoke([client, pipe, probe]);
                Exercise(window, owner =>
                {
                    try
                    {
                        Assert(((TextBox)owner.FindName("OutputDirectory")).Text == options.OutputDirectory,
                            "reopening did not recover after the isolated preferences file was repaired");
                    }
                    finally { window.Shutdown(); }
                });
            }
        }
        finally
        {
            held?.Dispose();
            window?.Shutdown();
            ((IAsyncDisposable)client).DisposeAsync().AsTask().GetAwaiter().GetResult();
            if (File.Exists(path)) File.Delete(path);
            foreach (string backup in Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".damaged.*.bak"))
                File.Delete(backup);
        }
    }
}
