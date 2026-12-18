using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using NPEduTools.App;
using NPEduTools.Contracts;
using NPEduTools.Host;

internal static partial class Program
{
    private static void CancelInlineManagement(Window page, string overviewName)
    {
        var editor = (WorkspaceManagement)page.FindName("ManagementEditor");
        var overview = (FrameworkElement)page.FindName(overviewName);
        var source = Button(page, "ConfigureManagement");
        Assert(source.IsVisible && source.IsEnabled, "management entry not available");
        Click(page, "ConfigureManagement");
        PumpUntil(() => editor.CurrentSecret.IsVisible && !overview.IsVisible, "management did not replace the calibration form");
        editor.CurrentSecret.Password = "discard-on-back";
        editor.Back.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        PumpUntil(() => overview.IsVisible && !editor.IsVisible && source.IsEnabled, "calibration did not resume");
        Assert(editor.CurrentSecret.Password.Length == 0, "editor retained the old secret");
    }

    private static void RunManagementWorkspaceChecks()
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Application.Current.Dispatcher));
        string pipe = "NPEduTools.Test.management-workspace." + Guid.NewGuid().ToString("N");
        string directory = Path.Combine(_output, "management-" + Guid.NewGuid().ToString("N"));
        var store = new NoiseManagementStore(directory);
        var noise = new NoiseService(_ => throw new InvalidOperationException("No hardware"), () => [], directory: directory, management: store);
        const string first = "fixture-first", second = "fixture-second";
        bool Verified(string secret) => noise.ManagementHandle(new(1, Guid.NewGuid(), "noise.management.command",
            NoiseManagement: new("verify", secret))).Outcome == "Succeeded";
        int writes = 0, dropReply = 0, deferRead = 0;
        var waiting = new TaskCompletionSource<HostResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<HostResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        NoiseProtectionState? replacement = null;
        using var stop = new CancellationTokenSource();
        var server = Task.Run(() => WorkspaceProxy(pipe, request =>
        {
            if (request.Capability == "noise.management.status")
            {
                var status = noise.ManagementHandle(request);
                if (Interlocked.Exchange(ref deferRead, 0) == 1)
                {
                    waiting.TrySetResult(status);
                    return release.Task.WaitAsync(stop.Token);
                }
                return Task.FromResult(status with { NoiseProtection = Volatile.Read(ref replacement) ?? status.NoiseProtection });
            }
            if (request is { Capability: "noise.management.command", NoiseManagement.Action: "configure" })
            {
                Interlocked.Increment(ref writes);
                var reply = noise.ManagementHandle(request);
                if (Interlocked.Exchange(ref dropReply, 0) != 0) throw new IOException("Lost configure receipt");
                return Task.FromResult(reply);
            }
            return Task.FromResult(new HostResponse(1, request.RequestId, "Rejected", "UnknownCapability", "fixture"));
        }, stop.Token));
        var main = IsolatedMainWindow(pipe);
        try
        {
            Exercise(main, _ =>
            {
                SizeFixtureWindow(main, new Size(840, 600));
                WorkspaceCall(main, "ShowStudyWorkspace", "Manual");
                var page = WorkspaceField<NoiseWindow>(main, "_noiseWindow");
                var editor = page.ManagementEditor;
                var hwnd = new WindowInteropHelper(main).Handle;
                page.ManualManagementDetails.IsExpanded = true;
                void Open()
                {
                    main.UpdateLayout();
                    Click(page, "ConfigureManagement");
                    PumpUntil(() => editor.IsVisible && (editor.Save.IsVisible || !editor.Hint.Text.Contains("正在核对")), "editor did not load");
                    Assert(!page.ManualPageScroll.IsVisible && Window.GetWindow(editor) == main && new WindowInteropHelper(main).Handle == hwnd,
                        "management replaced the main window or left the manual form exposed");
                }
                void Back()
                {
                    Press(editor.Back);
                    PumpUntil(() => page.ManualPageScroll.IsVisible && !editor.IsVisible, "editor did not return");
                    Empty();
                }
                void Empty() => Assert(editor.CurrentSecret.Password.Length + editor.NewSecret.Password.Length +
                    editor.ConfirmSecret.Password.Length == 0, "password retained after dismissal or submission");
                static void Press(Button button) => button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                void Fill(string current, string next)
                {
                    editor.CurrentSecret.Password = current;
                    editor.NewSecret.Password = editor.ConfirmSecret.Password = next;
                }

                Open();
                Assert(!editor.CurrentSecret.IsVisible && editor.NewSecret.IsKeyboardFocused, "first setup asked for an old password or lost focus");
                CheckButtonCenters(main, editor.Back, editor.Save);
                Fill("", "short");
                Press(editor.Save);
                Assert(editor.Feedback.IsVisible && editor.Feedback.Text.Contains("8"), "short input accepted");
                editor.NewSecret.Password = first;
                Press(editor.Save);
                Assert(editor.Feedback.Text.Contains("不一致") && writes == 0, "mismatch sent a command");
                editor.ConfirmSecret.Password = first;
                Press(editor.Save);
                Press(editor.Save);
                PumpUntil(() => editor.Heading.Text.Contains("已保存"), "initial setup failed: " + editor.Hint.Text);
                Assert(writes == 1, "double submission configured twice");
                Back();
                Checks.Add("Inline setup validates input and sends exactly one configure command to the isolated Host.");

                Open();
                Assert(editor.CurrentSecret.IsVisible && editor.CurrentSecret.IsKeyboardFocused, "missing current password");
                CheckButtonCenters(main, editor.Back, editor.Save);
                Snapshot(main, "management-840-600.png");
                Fill("fixture-wrong", second);
                Press(editor.Save);
                PumpUntil(() => editor.Feedback.Text.Contains("不正确"), "wrong original password not reported");
                Empty();
                Fill(first, second);
                Press(editor.Save);
                PumpUntil(() => editor.Heading.Text.Contains("已保存"), "change was not confirmed");
                Assert(writes == 3 && Verified(second), "replacement not stored");
                Back();
                Open();
                Fill(second, first);
                editor.NewSecret.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(editor)!,
                    Environment.TickCount, Key.Escape) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
                PumpUntil(() => !editor.IsVisible && page.ConfigureManagement.IsKeyboardFocused, "Escape did not return focus");
                Empty();
                Checks.Add("Wrong original, successful change, Escape and focus restoration run in the original window.");

                Open();
                Fill(second, first);
                Volatile.Write(ref deferRead, 1);
                Press(editor.Save);
                PumpUntil(() => waiting.Task.IsCompleted, "preflight did not start");
                Back();
                Open();
                release.TrySetResult(waiting.Task.Result);
                Fill(second, first);
                Volatile.Write(ref replacement, new(false, true, Guid.NewGuid(), null, ManagementSource: "School"));
                Press(editor.Save);
                PumpUntil(() => editor.Hint.Text.Contains("未提交"), "source change not detected");
                Back();
                Open();
                Assert(!editor.Save.IsVisible && editor.Hint.Text.Contains("学校"), "school credentials editable locally");
                Back();
                Volatile.Write(ref replacement, new(true, false, Guid.NewGuid(), Guid.NewGuid()));
                Open();
                Assert(!editor.Save.IsVisible && editor.Hint.Text.Contains("定时监测") && writes == 3, "setup during protected monitoring");
                Back();
                Volatile.Write(ref replacement, null);
                Open();
                Fill(second, first);
                Volatile.Write(ref dropReply, 1);
                Press(editor.Save);
                PumpUntil(() => editor.Hint.Text.Contains("待确认"), "lost reply silently succeeded or permitted replay", 8);
                Press(editor.Save);
                Assert(editor.Back.IsKeyboardFocused && !editor.Save.IsVisible && writes == 4 && Verified(first), "ambiguous write replayed or missed");
                Back();
                Open();
                Fill(first, second);
                WorkspaceCall(main, "ShowStudyWorkspace", "School");
                PumpUntil(() => !editor.IsVisible && page.ManualPageScroll.Visibility == Visibility.Visible, "leaving did not close editor");
                Empty();
                Assert(writes == 4, "leaving submitted a password");
                Checks.Add("School takeover, protected first setup, lost receipts and navigation never trigger a retry or retain form secrets.");
                main.Close();
            });
        }
        finally
        {
            main.Close();
            stop.Cancel();
            try { server.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
            noise.DisposeAsync().AsTask().GetAwaiter().GetResult();
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }
}
