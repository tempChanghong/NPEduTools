using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using NPEduTools.App;
using NPEduTools.Contracts;
using NPEduTools.Core;
using NPEduTools.Host;

internal static partial class Program
{
    private static void RunStudyWorkspaceChecks()
    {
        RunSchoolStudyOverviewChecks();
        RunWorkspaceReportThresholdChecks();
        RunStudyReturnChecks();
        CheckClassroomScale();
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Application.Current.Dispatcher));
        string folder = Path.Combine(_output, "workspace-private-fixture");
        const string secret = "fixture-workspace-admin";
        var management = new NoiseManagementStore(folder);
        Assert(management.Configure(null, secret, false) is null, "fixture credential setup failed");
        var backend = new MeterUiBackend { Value = 60 };
        var meter = new SoundMeterService(() => backend, value => value == secret ? null : "MANAGEMENT_SECRET_INVALID");
        int formalCapture = 0;
        UsbUiCapture? referenceCapture = null;
        var noise = new NoiseService(_ => { formalCapture++; throw new InvalidOperationException("No physical/formal capture"); },
            () => [new("synthetic-mic", "隔离模拟麦克风")], directory: folder, management: management,
            referenceCreate: _ => referenceCapture = new(-30), referenceMeterOpen: meter.OpenReferenceAsync);
        var snapshot = noise.Snapshot();
        noise.Handle(new(1, Guid.NewGuid(), "noise.command", Noise: new("select", snapshot.InstanceId, snapshot.Revision, "synthetic-mic")));
        var manual = new ManualStudyService(noise, () => (null, false, StudyFixture()), () => false, folder, background: false);
        var devices = new StudyDeviceService(() => [], folder);
        string pipe = "NPEduTools.Test.workspace." + Guid.NewGuid().ToString("N");
        string hostPipe = pipe + ".host";
        using var stop = new CancellationTokenSource();
        var server = Task.Run(() => new PipeServer(hostPipe, new DeviceReader(), _ => { }, noise: noise,
            studyDevices: devices, soundMeter: meter, manualStudy: manual).RunAsync(stop.Token));
        int dropReservationReply = 0, offline = 0, offlineReads = 0, startRequests = 0;
        int verifyReservation = 0, accessChecks = 0, grantRequests = 0;
        var stopProbe = new ManualStopProbe();
        var grantReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var verificationState = new NoiseProtectionState(false, true, snapshot.InstanceId, null, ManagementSource: "School",
            ClassroomPolicy: new(new string('a', 64), "deny", "deny", StartManualStudy: "both"));
        var transport = Task.Run(() => WorkspaceProxy(pipe, async request =>
        {
            if (stopProbe.Reply(request, snapshot) is { } responseForStop) return responseForStop;
            if (request.Capability == ClassroomActionAccess.ManualStudyStatusCapability)
                Interlocked.Increment(ref accessChecks);
            if (Volatile.Read(ref verifyReservation) != 0)
            {
                if (request.Capability == ClassroomActionAccess.ManualStudyStatusCapability)
                    return new(1, request.RequestId, "Succeeded", null, "", NoiseProtection: verificationState);
                if (request is { Capability: "noise.management.command", NoiseManagement.Purpose: "start-manual-study" })
                {
                    Interlocked.Increment(ref grantRequests);
                    await grantReady.Task.WaitAsync(stop.Token);
                    return new(1, request.RequestId, "Succeeded", null, "", NoiseProtection: verificationState with { Ticket = Guid.NewGuid() });
                }
            }
            if (Volatile.Read(ref offline) != 0 &&
                (NoiseCalibrationStatusContract.BaseCapability(request.Capability) ?? request.Capability) is "noise.status" or "manual.study.status")
            {
                Interlocked.Increment(ref offlineReads);
                throw new IOException("Fixture transport disconnected.");
            }
            bool starts = request.Capability == "manual.study.command" && request.ManualStudy?.Action == "start";
            if (starts) Interlocked.Increment(ref startRequests);
            var response = await HostClient.RequestAsync(hostPipe, request, stop.Token);
            if (starts && response.Outcome == "Succeeded" && Interlocked.Exchange(ref dropReservationReply, 0) != 0)
            {
                Volatile.Write(ref offline, 1);
                throw new IOException("Fixture lost the original successful reply.");
            }
            return response;
        }, stop.Token, supportsCalibrationStatus: true, supportsSchoolMicrophonePolicy: true));
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var main = (MainWindow)typeof(MainWindow).GetConstructors(flags).Single().Invoke([pipe, null, false]);
        void Invoke(string method, params object[] values) => typeof(MainWindow).GetMethod(method, flags)!.Invoke(main, values);
        T Field<T>(string name) where T : class => (T)typeof(MainWindow).GetField(name, flags)!.GetValue(main)!;
        T Element<T>(string name) where T : FrameworkElement => (T)main.FindName(name);
        try
        {
            Exercise(main, owner =>
            {
                Assert(Find(owner, "StudyTab") is Button && Find(owner, "HomeStudyPrimary") is Button, "unified entry missing");
                var fold = (Button)Find(owner, "FoldWorkspaceSidebar");
                var nav = (ColumnDefinition)main.FindName("WorkspaceNavColumn");
                bool compact = main.ActualWidth < 900;
                Assert(nav.Width.Value == (compact ? 64 : 164), "initial navigation did not match the native window width");
                for (int i = 0; i < 2; i++)
                {
                    fold.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                    main.UpdateLayout();
                    compact = !compact;
                    Assert(nav.Width.Value == (compact ? 64 : 164) &&
                        ((Button)Find(owner, "StudyTab")).ToolTip?.ToString() == "自习",
                        $"single click did not toggle navigation or retain the study label at {main.ActualWidth:0.#} DIP");
                }
                typeof(MainWindow).GetField("_workspaceSidebarChoice", flags)!.SetValue(main, null);
                Snapshot(owner, "workspace-home.png");
                Invoke("ShowStudyWorkspace", "Manual");
                var panel = Field<NoiseWindow>("_noiseWindow");
                PumpUntil(() => ((Button)panel.FindName("StartButton")).IsEnabled, "embedded manual panel did not receive real Host state");
                Assert(((TextBlock)panel.FindName("CalibrationStatus")).Text == "未校准", "real Host calibration summary did not reach the manual settings panel");
                Assert(!panel.IsVisible && Element<FrameworkElement>("StudyWorkspace").IsVisible, "manual opened another native window");
                Assert(((FrameworkElement)panel.FindName("StartFields")).Visibility == Visibility.Collapsed &&
                    ((FrameworkElement)panel.FindName("EndFields")).Visibility == Visibility.Collapsed, "optional dates crowd immediate workflow");
                Assert(!Element<FrameworkElement>("WorkspaceReportTools").IsVisible, "manual workspace has a second action bar");
                var microphone = (ComboBox)panel.FindName("Microphone");
                var devicesGroup = (Expander)panel.FindName("ManualDeviceSettings");
                microphone.SelectedIndex = -1;
                Assert(Button(panel, "ManualChooseDevice").IsVisible && !Button(panel, "StartButton").IsEnabled, "missing microphone has no inline action");
                Click(panel, "ManualChooseDevice");
                Assert(devicesGroup.IsExpanded && microphone.IsKeyboardFocusWithin, "choose microphone did not open and focus the picker");
                microphone.SelectedIndex = 0;
                devicesGroup.IsExpanded = false;
                CheckReservationDraft(panel, owner);
                RunManualDateBoundaryChecks(panel, manual);
                Assert(formalCapture == 0, "rejected date started capture");
                SelectManualTimeOptions(panel, reserve: false, timedEnd: false);
                Assert(((TextBlock)panel.FindName("MessageText")).Text == "", "immediate start retained the previous draft's invalid date error");
                ((ScrollViewer)panel.FindName("ManualPageScroll")).ScrollToTop();
                Snapshot(owner, "workspace-manual-immediate.png");
                var preview = (TextBlock)panel.FindName("ManualDraftSummary");
                Assert(!preview.IsVisible, "immediate start displayed a scheduled duration");
                var accessBefore = Volatile.Read(ref accessChecks);
                CheckManualDateEntry(panel, main);
                Assert(Volatile.Read(ref accessChecks) == accessBefore && grantRequests == 0 && startRequests == 0 &&
                    !panel.ManualVerification.IsVisible && formalCapture == 0, "invalid date reached verification or scheduling");
                Checks.Add("Manual date entry: rejected drafts send no verification, grant or reservation requests");
                SelectManualTimeOptions(panel, reserve: true, timedEnd: true);
                Assert(((FrameworkElement)panel.FindName("StartFields")).IsVisible && ((Button)panel.FindName("StartButton")).Content.ToString() == "保存预约", "future start did not unfold or change primary action");
                var future = DateTime.Now.AddDays(1);
                ((DatePicker)panel.FindName("ManualStartDate")).SelectedDate = future.Date;
                ((TextBox)panel.FindName("ManualStartTime")).Text = "23:45";
                ((DatePicker)panel.FindName("ManualEndDate")).SelectedDate = future.AddDays(1).Date;
                ((TextBox)panel.FindName("ManualEndTime")).Text = "00:15";
                var endTime = (TextBox)panel.FindName("ManualEndTime");
                Assert(preview.Text.Contains("次日 00:15") && preview.Text.Contains("30 分钟"),
                    "cross-midnight preview did not use both dates");
                var endDay = (DatePicker)panel.FindName("ManualEndDate");
                panel.ChooseToday.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                Assert(panel.ManualStartDate.SelectedDate == DateTime.Today && endDay.SelectedDate == future.Date, "shortcut split an overnight interval");
                panel.ChooseTomorrow.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                endTime.Text = "00:00";
                Click(panel, "EndEarlier");
                Assert(endDay.SelectedDate == future.Date && endTime.Text == "23:55" && preview.Text.Contains("10 分钟"),
                    "touch adjustment across midnight lost the end date");
                Click(panel, "EndLater");
                Assert(endDay.SelectedDate == future.AddDays(1).Date && endTime.Text == "00:00" && preview.Text.Contains("次日"),
                    "forward touch adjustment did not restore the next day");
                endTime.Text = "00:";
                Click(panel, "EndLater");
                Assert(endTime.Text == "00:" && panel.MessageText.IsVisible && panel.MessageText.Text.Contains("HH:mm") &&
                    !panel.ManualDraftProblem.IsVisible && !preview.IsVisible,
                    "incomplete time silently changed after touch adjustment");
                Assert(preview.Text.Length == 0, "incomplete time retained an old duration");
                endTime.Text = "03:15";
                Assert(preview.Text.Length == 0, "over-limit draft displayed a valid duration");
                endTime.Text = "00:15";
                var idleReturn = panel.ManualReturnSettings;
                var scroll = (ScrollViewer)panel.FindName("ManualPageScroll");
                void Resize(int width, int height)
                {
                    main.MinWidth = main.MinHeight = 0;
                    main.Width = width;
                    main.Height = height;
                    scroll.ScrollToTop();
                    main.UpdateLayout();
                    PumpUntil(() => Math.Abs(main.ActualWidth - width) < 1 && Math.Abs(main.ActualHeight - height) < 1,
                        "manual workspace window did not resize");
                }
                void InViewport(FrameworkElement control)
                {
                    Rect bounds = control.TransformToAncestor(scroll).TransformBounds(new Rect(control.RenderSize));
                    Assert(control.IsVisible && bounds.Width > 0 && bounds.Height > 0 && bounds.Left >= -1 && bounds.Top >= -1 &&
                        bounds.Right <= scroll.ViewportWidth + 1 && bounds.Bottom <= scroll.ViewportHeight + 1,
                        $"{control.Name} is clipped in the manual workspace at {main.Width}x{main.Height}: {bounds.Bottom:0}/{scroll.ViewportHeight:0}");
                }
                foreach (var (width, height) in new[] { (760, 520), (1040, FixtureWideHeight), (840, 600) })
                {
                    Resize(width, height);
                    Snapshot(owner, $"manual-reservation-draft-{width}-{height}.png");
                    if (width == 760)
                    {
                        CheckManualReturnTime(panel, main, InViewport);
                        Assert(accessChecks == accessBefore && grantRequests == 0 && startRequests == 0 && formalCapture == 0,
                            "invalid return time reached verification or started a session");
                    }
                    foreach (var step in new[] { panel.StartEarlier, panel.StartLater, panel.EndEarlier, panel.EndLater,
                        panel.PickStartTime, panel.PickEndTime }) CheckClassroomHits(main, step);
                    foreach (var date in new[] { panel.ManualStartDate, panel.ManualEndDate })
                        CheckClassroomHits(main, CheckCalendarTarget(main, date));
                    if (width == 760) continue;
                    var side = (FrameworkElement)panel.FindName("ManualSidePanel");
                    Assert(Grid.GetColumn(side) == (width == 1040 ? 1 : 0),
                        $"manual workspace layout did not reflow at {width} with a {scroll.ActualWidth:0}-DIP content viewport");
                    foreach (string name in new[] { "ManualStartDate", "ManualStartTime", "ManualEndDate", "ManualEndTime", "StartEarlier", "StartLater", "EndEarlier", "EndLater", "LevelText" })
                        InViewport((FrameworkElement)panel.FindName(name));
                    InViewport(idleReturn);
                    Assert(Window.GetWindow(scroll) == main && !panel.IsVisible &&
                        new[] { "MinimizeWindow", "MaximizeRestoreWindow", "CloseWindow" }.All(id => Find(main, id) is Button { IsVisible: true }),
                        "handling a manual reservation changed the native window or lost a main-window caption action");
                    Reachable(main, preview);
                    foreach (string name in new[] { "ManualWorkspaceTab", "SchoolWorkspaceTab", "ReportWorkspaceTab" })
                    {
                        var tab = Element<Button>(name);
                        Reachable(main, tab);
                        Assert(RelativeBounds(tab, main).Height >= 43.5, $"{name} is too small after scaling");
                    }
                    var primary = Button(panel, "StartButton");
                    var primaryBounds = primary.TransformToAncestor(main).TransformBounds(new Rect(primary.RenderSize));
                    Assert(primary.IsVisible && primary.IsEnabled && primaryBounds.Height >= 43.5 && primaryBounds.Left >= 0 &&
                        primaryBounds.Right <= main.ActualWidth && primaryBounds.Bottom < main.ActualHeight - 4,
                        "reservation cannot be saved from the first screen");
                }

                int previousStarts = Volatile.Read(ref startRequests);
                CheckCorrectedOvernightDates(panel, main, future.Date);
                Assert(Volatile.Read(ref accessChecks) == accessBefore && startRequests == previousStarts,
                    "correcting dates submitted a reservation before save");
                Volatile.Write(ref verifyReservation, 1);
                CheckManualDraftFeedback(panel, main, future.Date);
                Assert(grantRequests == 0 && startRequests == previousStarts && manual.Status().State == "Idle" && formalCapture == 0,
                    "cancelling or editing sent a grant or reservation");
                var verify = panel.ManualVerification;
                Click(panel, "StartButton");
                PumpUntil(() => verify.IsVisible, "manual verification did not appear in the main workspace");
                main.UpdateLayout();
                Assert(Window.GetWindow(verify) == main && !panel.IsVisible && !scroll.IsVisible && !panel.StartButton.IsVisible &&
                    verify.ManagementTarget.Text.Contains($"{future:yyyy-MM-dd} 23:45") && verify.ManagementTarget.Text.Contains("次日 00:15") &&
                    verify.ManagementTarget.Text.Contains("30 分钟") && verify.TargetDetail.IsVisible &&
                    verify.TargetDetail.Text.Contains("隔离模拟麦克风"), "verification lost the embedded overnight reservation");
                Reachable(main, verify.SubmitManagement);
                Reachable(main, verify.CancelManagement);
                CheckButtonCenters(main, verify.SubmitManagement, verify.CancelManagement);
                Snapshot(owner, "manual-reservation-verify-840-600.png");
                verify.ManagementPassword.Password = "discard-on-leave";
                Click(main, "SchoolWorkspaceTab");
                Assert(!verify.IsVisible && verify.ManagementPassword.Password.Length == 0, "leaving retained a password");
                Click(main, "ManualWorkspaceTab");
                PumpUntil(() => panel.StartButton.IsEnabled && scroll.IsVisible, "manual page did not recover after leaving verification");
                Assert(!verify.IsVisible && grantRequests == 0 && preview.Text.Contains("次日 00:15"), "leaving lost the draft or requested a ticket");

                Click(panel, "StartButton");
                PumpUntil(() => verify.IsVisible, "manual grant race did not open verification");
                verify.ManagementPassword.Password = secret;
                verify.SubmitManagement.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                PumpUntil(() => Volatile.Read(ref grantRequests) == 1, "manual authorization was not requested");
                Click(main, "HomeNav");
                grantReady.SetResult();
                Invoke("ShowStudyWorkspace", "Manual");
                PumpUntil(() => panel.StartButton.IsEnabled && scroll.IsVisible, "manual page remained locked after late grant");
                Assert(verify.ManagementPassword.Password.Length == 0 && !verify.IsVisible && startRequests == previousStarts &&
                    preview.IsVisible && grantRequests == 1, "late grant submitted or changed the original reservation");
                Checks.Add("Overnight start verification stays in the main window. Leaving clears the password and prevents delayed grants from saving a reservation.");
                CheckButtonCenters(main, panel.StartButton);
                var clock = panel.ReservationNow;
                Click(panel, "StartButton");
                PumpUntil(() => verify.IsVisible, "expiry verification did not open");
                panel.ReservationNow = () => clock().AddDays(3);
                verify.ManagementPassword.Password = secret;
                verify.SubmitManagement.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                PumpUntil(() => grantRequests == 2 && !verify.IsVisible && panel.ManualDraftProblem.Text.Contains("开始时间已过"),
                    "a reservation that expired during verification did not return to the draft");
                Assert(startRequests == previousStarts && !panel.StartButton.IsEnabled, "expired reservation sent a start command");
                panel.ReservationNow = clock;
                panel.RefreshManualLead();
                Checks.Add("Expiry during authorization preserves the original draft without submitting a start command.");
                Volatile.Write(ref verifyReservation, 0);
                Volatile.Write(ref dropReservationReply, 1);
                Click(panel, "StartButton");
                PumpUntil(() => Volatile.Read(ref offlineReads) >= 2 && !Button(panel, "StartButton").IsEnabled,
                    "manual panel did not encounter repeated transport loss after the Host committed the reservation");
                string uncertain = ((TextBlock)panel.FindName("MessageText")).Text;
                Assert(!preview.IsVisible && uncertain.Contains("待确认") && manual.Status().State == "Waiting",
                    "a failed status poll erased the unconfirmed original reservation result");
                var original = manual.Status();
                Assert(original.StartUtc?.LocalDateTime == future.Date.AddHours(23).AddMinutes(45) &&
                    original.EndUtc?.LocalDateTime == future.Date.AddDays(1).AddMinutes(15),
                    "Host accepted dates different from the corrected preview or verification");
                Snapshot(owner, "manual-reservation-unconfirmed-840-600.png");
                panel.ManualDeviceSettings.IsExpanded = true;
                Click(panel, "RefreshButton");
                PumpUntil(() => panel.RefreshButton.IsEnabled && panel.ManualDeviceFeedback.Text.Contains("已更新"),
                    "could not refresh devices while awaiting the reservation result");
                Click(panel, "StartButton");
                Assert(!panel.ManualConfiguration.IsEnabled && !panel.StartButton.IsEnabled && !preview.IsVisible &&
                    panel.MessageText.IsVisible && panel.MessageText.Text == uncertain && startRequests == previousStarts + 1,
                    "a device refresh replaced the pending result or unlocked duplicate submission");
                panel.ManualDeviceSettings.IsExpanded = false;
                Checks.Add("A device refresh during lost acknowledgement preserves the pending result and blocks a second request");
                Invoke("ShowStudyWorkspace", "School");
                Invoke("ShowStudyWorkspace", "Manual");
                Assert(((TextBox)panel.FindName("ManualStartTime")).Text == "23:45" &&
                    ((TextBox)panel.FindName("ManualEndTime")).Text == "00:15" && !Button(panel, "StartButton").IsEnabled &&
                    ((TextBlock)panel.FindName("MessageText")).Text.Contains("待确认"),
                    "returning while disconnected lost the cross-midnight draft or original unconfirmed state");
                Volatile.Write(ref offline, 0);
                PumpUntil(() => manual.Status().State == "Waiting" && ((Button)panel.FindName("StopButton")).IsEnabled, "future manual reservation not accepted");
                Assert(Volatile.Read(ref startRequests) == previousStarts + 1 && manual.Status() == original &&
                    ((TextBlock)panel.FindName("MessageText")).Text == "",
                    "recovery replayed the same reservation or left it unconfirmed after reading its original status");
                Assert(((FrameworkElement)panel.FindName("ManualConfiguration")).Visibility == Visibility.Collapsed &&
                    ((Button)panel.FindName("StopButton")).Content.ToString() == "取消预约", "waiting session still shows a duplicate start form");
                string booking = ((TextBlock)panel.FindName("ManualStatus")).Text;
                Assert(!preview.IsVisible && booking.Contains($"{future:yyyy-MM-dd} 23:45") && booking.Contains($"{future.AddDays(1):yyyy-MM-dd} 00:15") &&
                    booking.Contains("计划结束") && booking.Contains("尚未开始采集"), "cross-day reservation mislabels the scheduled period or capture status");
                Assert(((TextBlock)panel.FindName("ManualPeriodValue")).Text == "30 分钟", "confirmed duration lost the overnight range");
                Snapshot(owner, "workspace-manual-reservation.png");
                Snapshot(owner, "manual-reservation-confirmed-840-600.png");
                Resize(1040, FixtureWideHeight);
                Assert(Grid.GetColumn((FrameworkElement)panel.FindName("ManualSidePanel")) == 0,
                    "the confirmed reservation left an empty form column in the wide window");
                InViewport((TextBlock)panel.FindName("ManualStatus"));
                InViewport((TextBlock)panel.FindName("LevelText"));
                Snapshot(owner, $"manual-reservation-confirmed-1040-{FixtureWideHeight}.png");
                Resize(840, 600);
                Checks.Add("Draft preview distinguishes the following day and hides during incomplete edits, pending confirmation and confirmed reservations. Tabs and save target remain at least 44 DIP.");
                Checks.Add($"Manual study at 1040x{FixtureWideHeight}/840x600: time fields, signal and temporary-use entry fit the first viewport inside the main window. A real cross-midnight reservation survives a dropped reply, repeated failed reads and navigation, with exactly one start write.");
                panel.ManualManagementDetails.IsExpanded = true;
                panel.ManualGuardLink.BringIntoView();
                main.UpdateLayout();
                Assert(panel.ManualGuardLink.IsVisible, "manual guard entry unavailable");
                Click(panel, "ManualGuardLink");
                main.UpdateLayout();
                Assert(main.GuardSettingsPanel.IsVisible && main.GuardBack.IsVisible, "manual guard link left the workspace");
                Click(main, "GuardBack");
                main.UpdateLayout();
                Assert(panel.ManualGuardLink.IsVisible && ReferenceEquals(panel, Field<NoiseWindow>("_noiseWindow")) &&
                    manual.Status().State == "Waiting" && formalCapture == 0, "guard return lost the reservation");
                Checks.Add("Guard details return to the same manual study controller with the reservation intact");
                panel.ManualManagementDetails.IsExpanded = false;
                devicesGroup.IsExpanded = true;
                Click(panel, "ManualDeviceLink");
                var schoolPanel = Field<StudyMonitoringWindow>("_studyMonitoringWindow");
                main.UpdateLayout();
                Assert(Element<FrameworkElement>("WorkspaceDevices").IsVisible &&
                    ReferenceEquals(Element<ContentControl>("WorkspaceDevicesHost").Content, schoolPanel.FindName("Devices")),
                    "device link did not open the shared picker in the main workspace");
                Click(main, "WorkspaceDevicesBack");
                Assert(Element<FrameworkElement>("ManualWorkspaceHost").IsVisible,
                    "device page did not return to the manual reservation view");
                Invoke("ShowStudyWorkspace", "School");
                PumpUntil(() => Button(schoolPanel, "SchoolSeatingButton").IsVisible, "school seating action is missing");
                Assert(!Button(schoolPanel, "SchoolManualLink").IsVisible && !Element<FrameworkElement>("WorkspaceReportTools").IsVisible,
                    "school workspace still has duplicate navigation");
                Assert(manual.Status().State == "Waiting" && formalCapture == 0, "switching tabs stopped/resumed capture");
                Invoke("HomeNavClicked", main, new RoutedEventArgs());
                Assert(!Element<FrameworkElement>("StudyWorkspace").IsVisible && Element<FrameworkElement>("HomePage").IsVisible, "home left a workspace overlay");
                Invoke("ShowStudyWorkspace", "Manual");
                Assert(ReferenceEquals(panel, Field<NoiseWindow>("_noiseWindow")), "tab switch duplicated the manual controller");
                PumpUntil(() => ((Button)panel.FindName("StopButton")).IsEnabled,"returned manual state was not freshly confirmed");
                ((Button)panel.FindName("StopButton")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                PumpUntil(() => manual.Status().State == "Cancelled" && ((Button)panel.FindName("StartButton")).IsEnabled, "bound manual cancel did not restore idle form");
                Assert(((TextBlock)panel.FindName("ManualHeading")).Text == "预约手动自习" &&
                    ((TextBlock)panel.FindName("ManualStatus")).Text.Contains("上次预约已取消") &&
                    preview.IsVisible && preview.Text.Contains("待保存") &&
                    !((TextBlock)panel.FindName("ManualStatus")).Text.Contains("CancelledBeforeStart") && !Button(panel, "ManualReportButton").IsVisible,
                    "cancelled reservation exposed an internal reason or suggested it generated a report");
                Checks.Add("Actual WPF/private Host: one study entry, progressive manual form, real future reservation/cancel, tab switching preserves session and controller; zero formal capture");
                CheckManualStopPresses(main, panel, stopProbe, page => Invoke("ShowStudyWorkspace", page));
                Assert(manual.Status().State == "Cancelled" && formalCapture == 0, "stop probe affected real Host state");

                foreach (var size in new[] { new Size(1040, FixtureWideHeight), new Size(840, 580), new Size(760, 520) })
                {
                    main.MinWidth = main.MinHeight = 0; main.Width = size.Width; main.Height = size.Height; main.UpdateLayout();
                    var action = (Button)panel.FindName("StartButton");
                    var point = action.TranslatePoint(new Point(), main);
                    Assert(action.IsVisible && point.X >= 0 && point.X + action.ActualWidth <= main.ActualWidth &&
                        point.Y + action.ActualHeight < main.ActualHeight - 4, "manual primary action clipped in compact layout");
                    Snapshot(owner, $"workspace-manual-{size.Width}-{size.Height}.png");
                }
                devicesGroup.IsExpanded = true;
                Click(panel, "ManualCalibrationLink");
                var connected = Field<SoundMeterWindow>("_workspaceCalibrationController");
                PumpUntil(() => ((TextBlock)connected.FindName("ManagementLabel")).Text.Contains("本机"), "embedded access status not loaded");
                CancelInlineManagement(connected, "MeterScroll");
                Assert(backend.Opens == 0 && backend.Enumerations == 0, "entering or cancelling credential setup touched hardware");
                ((PasswordBox)connected.FindName("ManagementSecret")).Password = "wrong-password";
                ((Button)connected.FindName("ListDevices")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                PumpUntil(() => ((TextBlock)connected.FindName("Message")).Text.Contains("验证未通过"), "bad password not reported");
                Assert(backend.Enumerations == 0, "rejected password enumerated devices");
                ((PasswordBox)connected.FindName("ManagementSecret")).Password = secret;
                ((Button)connected.FindName("ListDevices")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                PumpUntil(() => ((ComboBox)connected.FindName("Devices")).Items.Count == 1, "verified catalog did not arrive");
                ((ComboBox)connected.FindName("Devices")).SelectedIndex = 0;
                Assert(((FrameworkElement)connected.FindName("CredentialsPanel")).Visibility == Visibility.Collapsed &&
                    ((Button)connected.FindName("ResetVerification")).IsVisible, "verified credentials crowd the connection step");
                Snapshot(owner, "workspace-calibration-connected.png");
                ((Button)connected.FindName("OpenReference")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                var reference = Field<NoiseReferenceWindow>("_workspaceCalibrationController");
                PumpUntil(() => ((Button)reference.FindName("BeginDraft")).IsEnabled, "reference did not receive live Host state");
                Assert(!reference.IsVisible && ((PasswordBox)reference.FindName("ManagementSecret")).Password == secret &&
                    ((PasswordBox)connected.FindName("ManagementSecret")).Password.Length == 0, "same-page transition lost credentials or retained closed-panel secret");
                Assert(((FrameworkElement)reference.FindName("ReferenceCredentials")).Visibility == Visibility.Collapsed,
                    "same-page verified reference repeated the password form");
                Assert(Equals(reference.RefreshStatus.Content, "刷新状态"), "hidden credentials offered verification");
                typeof(NoiseReferenceWindow).GetMethod("ShowAccess", flags)!.Invoke(reference, [noise.Protection() with { CredentialRevision = 99 }]);
                Assert(((FrameworkElement)reference.FindName("ReferenceCredentials")).IsVisible &&
                    ((PasswordBox)reference.FindName("ManagementSecret")).Password.Length == 0, "changed credential revision retained a verified password");
                Assert(Equals(reference.RefreshStatus.Content, "刷新状态"), "expired credentials offered verification");
                reference.ManagementSecret.Password = secret;
                Assert(Equals(reference.RefreshStatus.Content, "验证口令并刷新"), "typed password did not switch the action");
                main.UpdateLayout();
                Snapshot(owner, "workspace-calibration-verify.png");
                reference.ManagementSecret.Clear();
                Assert(Equals(reference.RefreshStatus.Content, "刷新状态"), "cleared password still offered verification");
                reference.ManagementSecret.Password = secret;
                ((ComboBox)reference.FindName("WorkflowChoice")).SelectedValue = "Stable";
                ((TextBox)reference.FindName("Stability")).Text = "1";
                ((TextBox)reference.FindName("CheckTolerance")).Text = "1";
                main.UpdateLayout();
                CheckClassroomTarget(main, reference.RefreshStatus);
                CheckClassroomHits(main, reference.BeginDraft);
                ((Button)reference.FindName("BeginDraft")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                PumpUntil(() => ((Button)reference.FindName("StartSample")).IsEnabled, "reference draft did not advance");
                Assert(Equals(reference.RefreshStatus.Content, "刷新状态") && reference.ManagementSecret.Password.Length > 0 &&
                    reference.SamplingInstructions.Text.Contains("6 dB") && !reference.SamplingInstructions.Text.Contains("预热") &&
                    reference.SamplingDetailsText.Text.Contains("预热 5 秒") && !reference.SampleDetails.IsExpanded,
                    "sampling step offered password verification or lost the strict-mode instructions");
                main.UpdateLayout(); Snapshot(owner, "workspace-calibration-ready.png");
                reference.SampleDetails.IsExpanded = true;
                main.UpdateLayout();
                Assert(reference.SamplingDetailsText.IsVisible, "sampling details cannot be expanded");
                Snapshot(owner, "workspace-calibration-details.png");
                reference.SampleDetails.IsExpanded = false;
                main.UpdateLayout();
                Checks.Add("Calibration action follows hidden, expired, entered and cleared credentials. Strict sampling keeps 6 dB visible.");
                var start = (Button)reference.FindName("StartSample"); var location = start.TranslatePoint(new Point(), main);
                Assert(start.IsVisible && location.Y + start.ActualHeight < main.ActualHeight - 4, "sampling primary action not pinned in compact layout");
                CheckClassroomHits(main, start);
                start.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                PumpUntil(() => backend.Opens == 1 && ((Button)reference.FindName("CancelSample")).IsEnabled, "embedded owned sample not confirmed");
                Invoke("HomeNavClicked", main, new RoutedEventArgs());
                PumpUntil(() => backend.Disposals == 1 && referenceCapture?.Disposed == true, "leaving calibration did not release owned synthetic sensors");
                Assert(formalCapture == 0 && manual.Status().State == "Cancelled", "calibration navigation mutated formal monitoring");
                Checks.Add("Actual embedded USB flow: denied/verified credentials, same-page reference transition, compact pinned actions, owned sample cancellation and secret cleanup; synthetic HID/microphone only");
                Invoke("ShowStudyWorkspace", "Reports");
                var schoolReport = Element<ContentControl>("WorkspaceSchoolReport");
                var manualReport = Element<ContentControl>("WorkspaceManualReport");
                PumpUntil(() => schoolReport.Content is StudyWorkspaceReport { State: WorkspaceReportState.Failed } &&
                    manualReport.Content is StudyWorkspaceReport { State: WorkspaceReportState.Empty }, "unsupported and empty reports were not distinguished");
                main.UpdateLayout();
                Assert(!Descendants<Expander>(schoolReport).Any(e => e.IsVisible) && !Descendants<Expander>(manualReport).Any(e => e.IsVisible),
                    "an unavailable report shows sampling details");
                Invoke("SettingsNavClicked", main, new RoutedEventArgs());
                Assert(!Element<FrameworkElement>("StudyWorkspace").IsVisible && !Element<FrameworkElement>("WorkspaceCalibration").IsVisible, "settings leaves an overlapping workspace");
                Checks.Add("Reports/settings navigation: unknown/unsupported report stays explicit, no upload claim and no overlapping page");
                main.Close();
            });
        }
        finally
        {
            main.Close(); stop.Cancel(); try { Task.WhenAll(server, transport).GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
            manual.DisposeAsync().AsTask().GetAwaiter().GetResult(); noise.DisposeAsync().AsTask().GetAwaiter().GetResult();
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }
}
