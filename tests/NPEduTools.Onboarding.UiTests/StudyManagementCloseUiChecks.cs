using System.IO.Pipes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using NPEduTools.App;
using NPEduTools.Contracts;
using NPEduTools.Host;

internal static partial class Program
{
    private static void RunStudyManagementCloseChecks()
    {
        var errors = new List<Exception>();
        foreach (bool manual in new[] { false, true })
        foreach (bool shutdown in new[] { false, true })
        foreach (bool disconnect in new[] { false, true })
            try { StudyManagementCloseCheck(manual, shutdown, disconnect); }
            catch (Exception error) { errors.Add(new InvalidOperationException($"manual={manual}, shutdown={shutdown}, disconnect={disconnect}: {error.Message}", error)); }
        foreach (var scenario in new[] { "manage", "disconnect", "shutdown", "hidden", "invalidated", "hold" })
            try { StudyManagementCloseCheck(true, scenario == "shutdown", scenario == "disconnect", scenario); }
            catch (Exception error) { errors.Add(new InvalidOperationException($"manual preparation/{scenario}: {error.Message}", error)); }
        if (errors.Count > 0) throw new AggregateException(errors);
        CheckSchoolPreparationControls();
    }
    private static void CheckSchoolPreparationControls()
    {
        var source = StudyFixture("Preparing", -60) with { Execution = null };
        var display = new StudyDisplayService(() => ("school-preparation", true, source));
        var state = display.Snapshot();
        var window = new StudyWindow("NPEduTools.Test.school-preparation." + Guid.NewGuid().ToString("N"),
            () => throw new InvalidOperationException("school preparation opened management"), muted: true);
        try
        {
            Exercise(window, _ =>
            {
                window.Apply(state, null);
                var surface = (StudySurface)window.Content;
                Assert(window.IsVisible && ((Button)surface.FindName("HoldButton")).IsEnabled &&
                    ((TextBlock)surface.FindName("HoldHint")).Text.Contains("开始时返回"),
                    "school preparation must offer temporary computer use until the scheduled start");
                Assert(!((Button)surface.FindName("ManageButton")).IsEnabled && !((Button)surface.FindName("EndButton")).IsVisible,
                    "manual management controls leaked into a school presentation");
                var target = new StudyHideCommand(state.Display!.InstanceId, state.Version!, state.Window!);
                var reply = display.Handle(new(1, Guid.NewGuid(), "study.hide",
                    StudyHide: target));
                Assert(reply.Outcome == "Rejected" && display.Snapshot().Display?.Available == true,
                    "school preparation accepted a hide without the scheduled-start boundary");
                var hidden = display.Handle(new(1, Guid.NewGuid(), "study.hide",
                    StudyHide: target with { UntilScheduledStart = true }));
                Assert(hidden.Outcome == "Succeeded" && hidden.Study?.Display is { Available: false, HiddenRemainingSeconds: 60 },
                    "school preparation did not limit the hide to the scheduled start");
                source = source with { Phase = "Active", SchoolNow = state.Window!.Start };
                Assert(display.Snapshot().Display?.Available == true, "school presentation did not return at start");
                Checks.Add("School preparation permits a bounded hide, returns at start and keeps manual management unavailable");
                window.Shutdown();
            });
        }
        finally { window.Shutdown(); }
    }
    private static void StudyManagementCloseCheck(bool manual, bool shutdown, bool disconnect, string? preparation = null)
    {
        string pipe = "NPEduTools.Test.manage-close." + Guid.NewGuid().ToString("N");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var server = new NamedPipeServerStream(pipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var source = manual ? ManualOperationState() : StudyFixture();
        if (preparation is not null)
        {
            var period = source.Window!;
            source = source with
            {
                Phase = "Preparing", SchoolNow = period.Start.AddMinutes(-15), CaptureState = "WAITING_FRESH_SIGNAL",
                Execution = source.Execution! with { State = "Idle", SignalFresh = false },
                Manual = source.Manual! with { State = "Preparing", StartUtc = period.Start, EndUtc = period.End, DisplayLeadSeconds = 1800 }
            };
        }
        var clock = new StudyUiClock();
        var display = new StudyDisplayService(() => ("isolated-management-close", true, source), inactivity: () => TimeSpan.Zero);
        int opened = 0;
        // Formal navigation eventually restores MainWindow. Retain a closed owner
        // to exercise that same WPF boundary without starting its device pages.
        var closedMain = shutdown ? PrivateWorkspace(pipe) : null;
        var window = new StudyWindow(pipe, () => { opened++; closedMain?.RestoreWindow(); }, muted: true, time: clock, manual: manual) { Width = 760, Height = 520 };
        var surface = (StudySurface)window.Content;
        var received = new TaskCompletionSource(); var release = new TaskCompletionSource();
        var unhandled = new List<Exception>();
        void OnError(object sender, DispatcherUnhandledExceptionEventArgs args) { unhandled.Add(args.Exception); args.Handled = true; }
        Application.Current.DispatcherUnhandledException += OnError;
        async Task Reply()
        {
            await server.WaitForConnectionAsync(timeout.Token);
            var request = await Protocol.ReadAsync<HostRequest>(server, timeout.Token);
            Assert(Protocol.Validate(request) is null && request.Capability == (manual ? "manual.study.hide" : "study.hide") && request.Noise is null && request.ManualStudy is null,
                "management navigation changed collection/session ownership");
            var reply = display.Handle(request with { Capability = "study.hide" });
            Assert(reply.Outcome == "Succeeded", "Host fixture did not accept hide");
            received.SetResult(); await release.Task.WaitAsync(timeout.Token);
            if (disconnect) server.Disconnect(); else await Protocol.WriteAsync(server, reply, timeout.Token);
        }
        Task? response = null;
        try
        {
            Exercise(window, _ =>
            {
                var state = display.Snapshot();
                window.Apply(state, null);
                var manage = (Button)surface.FindName("ManageButton");
                if (preparation is not null)
                {
                    var hold = (Button)surface.FindName("HoldButton");
                    Assert(hold.IsEnabled && manage.IsEnabled && !((Button)surface.FindName("EndButton")).IsEnabled &&
                        ((TextBlock)surface.FindName("NoiseStatus")).Text == "尚未开始采集",
                        "early display must offer temporary use and management without suggesting capture or allowing an end");
                    CheckButtonCenters(window, hold, manage);
                }
                response = Reply();
                if (preparation == "hold")
                {
                    surface.BeginHold();
                    clock.Ms += 2000;
                    window.Apply(state, null);
                }
                else manage.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                PumpUntil(() => received.Task.IsCompleted || response.IsCompleted, "management hide did not reach the Host");
                if (response.IsCompleted) response.GetAwaiter().GetResult();
                Assert(opened == 0 && window.IsVisible, "management navigated before receiving hide confirmation");
                if (shutdown) { closedMain?.Close(); window.Shutdown(); }
                if (preparation == "hidden") window.HideDisplay();
                if (preparation == "invalidated") window.Apply(state with { ProjectionPriority = true }, null);
                release.SetResult();
                PumpUntil(() => response.IsCompleted && !(bool)typeof(StudySurface).GetField("_busy", WorkspaceFlags)!.GetValue(surface)!, "management hide did not settle");
                response.GetAwaiter().GetResult();
                Application.Current.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert(unhandled.Count == 0, "late management callback raised an unhandled UI exception: " + string.Join("; ", unhandled.Select(e => e.Message)));
                bool navigate = !shutdown && !disconnect && preparation is null or "manage";
                Assert(opened == (navigate ? 1 : 0), "closed, superseded or unconfirmed presentation opened management");
                if (!shutdown) Assert(window.IsVisible == disconnect, "ordinary management hide changed its confirmation behavior");
                Checks.Add($"Management close/manual={manual}, shutdown={shutdown}, disconnect={disconnect}, preparation={preparation ?? "none"}: actual StudyWindow/private Host hide, management opened {opened} time(s), no capture commands");
                window.Shutdown();
            });
        }
        finally
        {
            release.TrySetResult(); window.Shutdown(); closedMain?.Close();
            Application.Current.DispatcherUnhandledException -= OnError;
        }
    }
}
