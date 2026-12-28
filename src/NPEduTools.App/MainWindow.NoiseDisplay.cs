using System.Diagnostics;
using System.Windows;
using NPEduTools.Contracts;
using NPEduTools.Core;

namespace NPEduTools.App;

public partial class MainWindow
{
    private ScheduledNoiseWindow? _scheduledNoiseWindow;
    private StudyWindow? _studyWindow;
    private StudyWindow? _manualStudyWindow;
    private long? _seatingUnsupportedAt;
    private long? _photosUnsupportedAt;
    private long? _reportUnsupportedAt;
    private StudyReportWindow? _studyReportWindow;
    private long? _quickProjectionAt;
    private bool NotificationPresentationActive => _notificationOpening || _schoolNotification is not null || _notificationPreview is not null;
    private bool CommonStudyPresentationBlocked => _exitBusy || _exitWarning is { IsVisible: true } || NotificationPresentationActive ||
        OnboardingHost.IsVisible || AgreementReaderHost.IsVisible || RuntimeOperationFile.PriorityRequested || !NotificationDesktopAvailable();
    private bool SchoolStudyPresentationBlocked => IsStudyPresentationBlocked();
    private bool HasBlockingNoiseManagementDialog(StudyWindow? targetStudy) =>
        Application.Current.Windows.OfType<NoiseManagementDialog>()
            .Any(w => w.IsVisible && !w.IsStudyBanjianAuthorizationFor(targetStudy));
    private bool IsStudyPresentationBlocked(StudyWindow? targetStudy = null) =>
        ShouldBlockStudyPresentation(
            CommonStudyPresentationBlocked,
            Application.Current.Windows.OfType<NoiseManagementDialog>()
                .Select(w => (w.IsVisible, w.IsStudyBanjianAuthorizationFor(targetStudy))));
    internal static bool ShouldBlockStudyPresentation(
        bool commonBlocked,
        IEnumerable<(bool IsVisible, bool IsOwnStudyBanjianAuthorization)> dialogs) =>
        commonBlocked || dialogs.Any(dialog => dialog.IsVisible && !dialog.IsOwnStudyBanjianAuthorization);
    // The Host attaches its connection snapshot after reading the lesson. A pause or
    // withdrawal can therefore arrive alongside the previous binding's active lesson.
    private static bool SchoolLinkWithdrawn(HostResponse response) => response.Npep is
        { ReportingPaused: true } or { Connection: "PAUSED" } or { State: "SUSPENDED" or "UNPAIRING" or "UNPAIRED" };
    private static bool SchoolStudyTakesPriority(HostResponse response) =>
        response.Outcome == "Succeeded" && !SchoolLinkWithdrawn(response) &&
        response.Study is { PolicyState: "APPLIED", ClockReady: true, Phase: "Preparing" or "Active" };
    private void RetainConfirmedSchoolDisplay()
    {
        if (IsStudyPresentationBlocked(_studyWindow)) _studyWindow?.HideDisplay();
        else _studyWindow?.RetainAfterHostFailure();
    }
    private void RetainConfirmedManualDisplay()
    {
        if (IsStudyPresentationBlocked(_manualStudyWindow) || _manualStudyWindow?.CanKeepAfterReadFailure != true) _manualStudyWindow?.HideDisplay();
    }
    private void ReconcileExistingManualDisplay(HostResponse response, TimeSpan age, StudyPhotoState? photos)
    {
        if (IsStudyPresentationBlocked(_manualStudyWindow)) { _manualStudyWindow?.HideDisplay(); return; }
        if (response.Outcome != "Succeeded" || age < TimeSpan.Zero || age >= TimeSpan.FromSeconds(1.5)) return;
        if (response.Study is not { Display: { Selected: true, Available: true }, PolicyState: "APPLIED", ClockReady: true, ProjectionPriority: false })
        { _manualStudyWindow?.HideDisplay(); return; }
        // Confirm withdrawal or the current session before a report query can fail.
        // This updates an existing display only; stale reads cannot reopen one.
        if (_manualStudyWindow?.IsVisible == true)
            _manualStudyWindow.Apply(response.Study, response.Noise, age, photos, response.Npep, response.NoiseCalibrationStatus);
    }
    private void ReconcileExistingSchoolDisplay(HostResponse response, TimeSpan age)
    {
        if (IsStudyPresentationBlocked(_studyWindow) || SchoolLinkWithdrawn(response) || response.Study?.ProjectionPriority == true)
        { _studyWindow?.HideDisplay(); return; }
        if (response.Outcome != "Succeeded" || age < TimeSpan.Zero || age >= TimeSpan.FromSeconds(1.5)) return;
        if (response.Study is not { Display: { Selected: true, Available: true }, PolicyState: "APPLIED", ClockReady: true, ProjectionPriority: false })
        {
            if (_studyWindow?.TryWaitForSchoolSync(response, age) != true) _studyWindow?.HideDisplay();
            return;
        }
        // Apply authoritative withdrawal/priority before any auxiliary await can fail.
        // Positive observations refresh an existing window only; normal presentation still requires a fresh read.
        if (_studyWindow?.IsVisible == true)
            _studyWindow.Apply(response.Study, response.Noise, age, response.StudyPhotos, response.Npep, response.NoiseCalibrationStatus);
    }
    private void HideStudyPresentations()
    {
        _scheduledNoiseWindow?.Hide();
        _studyWindow?.HideDisplay();
        _manualStudyWindow?.HideDisplay();
        _studyReportWindow?.HideDisplay();
    }
    private void HideBlockedStudyPresentations()
    {
        _scheduledNoiseWindow?.Hide();
        if (_lifetime.IsCancellationRequested || IsStudyPresentationBlocked(_studyWindow)) _studyWindow?.HideDisplay();
        if (_lifetime.IsCancellationRequested || IsStudyPresentationBlocked(_manualStudyWindow)) _manualStudyWindow?.HideDisplay();
        if (_lifetime.IsCancellationRequested || SchoolStudyPresentationBlocked) _studyReportWindow?.HideDisplay();
    }
    private void UpdateQuickPresentationVisibility()
    {
        bool projector = _quickProjectionAt is { } at && Stopwatch.GetElapsedTime(at) < TimeSpan.FromSeconds(1.5);
        static bool Visible(Window? window) => window is { IsVisible: true } && window.WindowState != WindowState.Minimized;
        bool study = Visible(_studyWindow) || Visible(_manualStudyWindow) || Visible(_studyReportWindow) || Visible(_exitWarning);
        bool noticeNeedsResponse = _schoolNotification?.RequiresResponse == true || _notificationPreview?.RequiresResponse == true;
        string? reason = noticeNeedsResponse ? "请先处理学校通知，处理后可打开快捷面板。"
            : study ? "自习界面正在显示，结束后可打开快捷面板。"
            : projector ? "正在投屏，结束后可打开快捷面板。"
            : null;
        bool reasonChanged = _quickAvoidanceReason != reason;
        _quickAvoidanceReason = reason;
        _quick?.SetAutoHidden(reason is not null);
        if (_openQuickFeedbackTracksAvoidance && (reasonChanged || reason is null))
            SetOpenQuickFeedback(reason, tracksAvoidance: reason is not null);
    }
    private T TrackStudyPresentationWindow<T>(T window) where T : Window
    {
        window.IsVisibleChanged += (_, _) => Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, UpdateQuickPresentationVisibility);
        window.StateChanged += (_, _) => Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, UpdateQuickPresentationVisibility);
        return window;
    }
    internal static QuickStudyReturn? QuickStudyTarget(HostResponse school, HostResponse? manual)
    {
        if (school.Outcome != "Succeeded" || school.Study is null || school.Study.ProjectionPriority) return null;
        bool scheduled = SchoolStudyTakesPriority(school);
        var state = scheduled ? school.Study : manual?.Study;
        if (!StudyDisplayReturn.CanReturn(state)) return null;
        Guid? session = null;
        if (!scheduled)
        {
            if (manual is not { Outcome: "Succeeded", ManualStudy: { SessionId: { } id, State: "Active" or "Preparing" } }
                || id == Guid.Empty || state!.Manual?.SessionId != id) return null;
            session = id;
        }
        return new(new(state!.Display!.InstanceId, state.Version!, state.Window!), session,
            scheduled && StudyPresentationTiming.ScheduledPreparation(state));
    }

    internal async Task<string?> ReturnQuickStudyAsync(QuickStudyReturn target)
    {
        const string changed = "自习状态已变化，请重新查看。";
        if (IsStudyPresentationBlocked()) return changed;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            // Recheck both ownership and the hidden display. A scheduled lesson can take
            // over while the teacher is using the desktop, even before the next UI poll.
            long started = Stopwatch.GetTimestamp();
            var manual = target.ManualSession is null ? null :
                await HostClient.RequestAsync(_pipe, "manual.study.status", deadline.Token);
            var school = await HostClient.RequestAsync(_pipe, "study.status", deadline.Token);
            if (QuickStudyTarget(school, manual) != target || IsStudyPresentationBlocked() ||
                Stopwatch.GetElapsedTime(started) >= TimeSpan.FromSeconds(1.5) ||
                _quick?.CanReturnToStudy(target) != true) return changed;
            var request = new HostRequest(Protocol.Version, Guid.NewGuid(),
                manual is null ? "study.show" : "manual.study.show", StudyHide: target.Display);
            var reply = await HostClient.RequestAsync(_pipe, request, deadline.Token);
            return reply.Outcome == "Succeeded" ? null : reply.Message;
        }
        catch (Exception e) when (IsManagementError(e)) { return "暂时无法确认展示状态，请稍后重试。"; }
    }

    private async Task NoiseDisplayPollAsync()
    {
        var calibrationRead = new NoiseCalibrationRead();
        while (!_lifetime.IsCancellationRequested)
        {
            try
            {
                var studyRequestAt = Stopwatch.GetTimestamp();
                bool probeSeating = _seatingUnsupportedAt is null || Stopwatch.GetElapsedTime(_seatingUnsupportedAt.Value).TotalSeconds >= 60;
                bool probePhotos = _photosUnsupportedAt is null || Stopwatch.GetElapsedTime(_photosUnsupportedAt.Value).TotalSeconds >= 60;
                string studyCapability = probePhotos ? "study.status.photos" : probeSeating ? "study.status.seating" : "study.status";
                var studyResponse = await calibrationRead.RequestAsync(new(1, Guid.NewGuid(), studyCapability), ManagementRequestAsync);
                if (probePhotos && studyResponse is { Outcome: "Rejected", ErrorCode: "UnknownCapability" }) {
                    _photosUnsupportedAt = Stopwatch.GetTimestamp();
                    studyCapability = probeSeating ? "study.status.seating" : "study.status";
                    studyResponse = await ManagementRequestAsync(new(1, Guid.NewGuid(), studyCapability));
                } else if (probePhotos && studyResponse.Outcome == "Succeeded") _photosUnsupportedAt = null;
                if (probeSeating && studyResponse is { Outcome: "Rejected", ErrorCode: "UnknownCapability" }) {
                    _seatingUnsupportedAt = Stopwatch.GetTimestamp();
                    studyCapability = "study.status";
                    studyResponse = await ManagementRequestAsync(new(1, Guid.NewGuid(), studyCapability));
                } else if (probeSeating && studyResponse.Outcome == "Succeeded") _seatingUnsupportedAt = null;
                var studyRoundTrip = Stopwatch.GetElapsedTime(studyRequestAt);
                if (_lifetime.IsCancellationRequested) break;
                bool workspaceFresh = studyResponse.Outcome == "Succeeded" && studyRoundTrip < TimeSpan.FromSeconds(3.5);
                UpdateStudyHome(workspaceFresh ? studyResponse.Study : null);
                ObserveHomeSchool(workspaceFresh ? studyResponse : null);
                UpdateWorkspaceReadiness(workspaceFresh ? studyResponse.Noise : null, workspaceFresh ? studyResponse.Study?.Settings : null,
                    workspaceFresh ? studyResponse.NoiseCalibrationStatus : null);
                _quickProjectionAt = studyResponse.Outcome == "Succeeded" && studyResponse.Study?.ProjectionPriority == true && studyRoundTrip < TimeSpan.FromSeconds(1.5) ? Stopwatch.GetTimestamp() : null;
                if (_quickProjectionAt is not null) UpdateQuickPresentationVisibility();
                ReconcileExistingSchoolDisplay(studyResponse, studyRoundTrip);
                if (studyResponse.Outcome == "Succeeded" && studyRoundTrip < TimeSpan.FromSeconds(1.5) &&
                    (studyResponse.Study?.ProjectionPriority == true || SchoolStudyTakesPriority(studyResponse)))
                    _manualStudyWindow?.HideDisplay();
                await PollStudyExitAsync(studyResponse.Study?.ProjectionPriority == true);
                long manualAt=Stopwatch.GetTimestamp();
                var manual=await ReadDisplayAuxiliaryAsync(new(1,Guid.NewGuid(),"manual.study.status"), calibrationRead);
                var manualAge=Stopwatch.GetElapsedTime(manualAt);
                bool manualFresh = manual.Outcome == "Succeeded" && manualAge < TimeSpan.FromSeconds(3.5);
                UpdateWorkspaceManual(manualFresh ? manual.ManualStudy : null);
                if (manualFresh && manual.StudyReport is { } identity) ObserveManualReport(identity);
                _quick?.UpdateStudyReturn(QuickStudyTarget(studyResponse, manual), studyRequestAt);
                ObserveHomeHomework(_homeManualDisplay, manualFresh ? manual : null);
                ReconcileExistingManualDisplay(manual, manualAge, studyResponse.StudyPhotos);
                if (SchoolStudyTakesPriority(studyResponse)) _manualStudyWindow?.HideDisplay();
                else if(studyResponse.Study?.ProjectionPriority != true && !_exitBusy && _exitWarning is not {IsVisible:true} && !NotificationPresentationActive && !RuntimeOperationFile.PriorityRequested && NotificationDesktopAvailable() && manual.Outcome=="Succeeded")
                {
                    using var manualProbe=RuntimeOperationFile.TryAcquire(false);if(manualProbe is null){_manualStudyWindow?.HideDisplay();continue;}
                    long reportAt=Stopwatch.GetTimestamp();var report=await ReadDisplayAuxiliaryAsync(new(1,Guid.NewGuid(),"manual.study.report.status"));
                    // Exit verification, notices or another priority operation may
                    // have begun while the report request was pending.
                    if (_lifetime.IsCancellationRequested || IsStudyPresentationBlocked(_manualStudyWindow)) { HideBlockedStudyPresentations(); continue; }
                    if (report.Outcome == "Succeeded" && report.StudyReport is { Available: true, Data: not null } mr)
                    {
                        _manualStudyWindow?.HideDisplay(); _studyWindow?.HideDisplay(); _scheduledNoiseWindow?.Hide();
                        _studyReportWindow ??= TrackStudyPresentationWindow(new StudyReportWindow());
                        _studyReportWindow.Apply(mr, Stopwatch.GetElapsedTime(reportAt));
                        continue;
                    }
                    // A later report/exit read may have consumed the status's freshness budget.
                    // Re-evaluate age at presentation, including every intervening await.
                    manualAge = Stopwatch.GetElapsedTime(manualAt);
                    if (manualAge >= TimeSpan.FromSeconds(1.5))
                    {
                        manualAt = Stopwatch.GetTimestamp();
                        manual = await ReadDisplayAuxiliaryAsync(new(1, Guid.NewGuid(), "manual.study.status"), calibrationRead);
                        manualAge = Stopwatch.GetElapsedTime(manualAt);
                        ReconcileExistingManualDisplay(manual, manualAge, studyResponse.StudyPhotos);
                    }
                    if (_lifetime.IsCancellationRequested || IsStudyPresentationBlocked(_manualStudyWindow)) { HideBlockedStudyPresentations(); continue; }
                    if (manual.Outcome == "Succeeded" && manualAge < TimeSpan.FromSeconds(1.5) &&
                        manual.Study is { Display: { Selected: true, Available: true }, PolicyState: "APPLIED", ClockReady: true, ProjectionPriority: false } ms)
                    {
                        _studyReportWindow?.HideDisplay();
                        _studyWindow?.HideDisplay(); _scheduledNoiseWindow?.Hide();
                        _manualStudyWindow ??= TrackStudyPresentationWindow(new StudyWindow(_pipe, () => OpenNoiseClicked(this, new RoutedEventArgs()), manual: true));
                        _manualStudyWindow.Apply(ms, manual.Noise, manualAge, studyResponse.StudyPhotos, manual.Npep, manual.NoiseCalibrationStatus);
                        _manualStudyWindow.ShowDisplay();
                        continue;
                    }
                    if (manual.Outcome != "Succeeded" || manualAge >= TimeSpan.FromSeconds(1.5)) RetainConfirmedManualDisplay();
                    else _manualStudyWindow?.HideDisplay();
                }
                else if (manual.Outcome != "Succeeded" && studyResponse.Study?.ProjectionPriority != true) RetainConfirmedManualDisplay();
                else _manualStudyWindow?.HideDisplay();
                if (studyResponse.Study is not { Display.Selected: true, PolicyState: "APPLIED", Seating.State: "READY" }) _studyWindow?.InvalidateSeating();
                bool blocked = _exitBusy || NotificationPresentationActive ||
                    IsActive || _noiseWindow?.IsVisible == true || OnboardingHost.IsVisible || AgreementReaderHost.IsVisible ||
                    Application.Current.Windows.OfType<Window>().Any(w => w is not ScheduledNoiseWindow && w is not StudyWindow && w is not StudyReportWindow && w.IsVisible && w.IsActive);
                if (studyResponse.Outcome == "Succeeded" && studyResponse.Study?.Display?.Selected == true)
                {
                    _scheduledNoiseWindow?.Hide();
                    // Ordinary App/settings windows use the same bounded hide lease. Only real
                    // priority operations may defer display after its expiry; an open noise page cannot renew it.
                    bool studyBlocked = SchoolLinkWithdrawn(studyResponse) || studyResponse.Study.ProjectionPriority || _exitBusy || _exitWarning is {IsVisible:true} || NotificationPresentationActive ||
                        OnboardingHost.IsVisible || AgreementReaderHost.IsVisible || HasBlockingNoiseManagementDialog(_studyWindow);
                    await UpdateStudyReportAsync(studyBlocked);
                    if (_studyReportWindow?.IsVisible == true) { _studyWindow?.HideDisplay(); continue; }
                    studyRoundTrip = Stopwatch.GetElapsedTime(studyRequestAt);
                    if (!studyBlocked && studyRoundTrip >= TimeSpan.FromSeconds(1.5))
                    {
                        // Unrelated exit/manual/report reads must not repeatedly withdraw a healthy school display.
                        // Re-read authoritative state rather than extending its freshness allowance.
                        studyRequestAt = Stopwatch.GetTimestamp();
                        studyResponse = await calibrationRead.RequestAsync(new(1, Guid.NewGuid(), studyCapability), ManagementRequestAsync);
                        studyRoundTrip = Stopwatch.GetElapsedTime(studyRequestAt);
                        _quickProjectionAt = studyResponse.Outcome == "Succeeded" && studyResponse.Study?.ProjectionPriority == true &&
                            studyRoundTrip < TimeSpan.FromSeconds(1.5) ? Stopwatch.GetTimestamp() : null;
                        ReconcileExistingSchoolDisplay(studyResponse, studyRoundTrip);
                    }
                    if (!studyBlocked && !IsStudyPresentationBlocked(_studyWindow) &&
                        studyResponse.Outcome == "Succeeded" && !SchoolLinkWithdrawn(studyResponse) && studyRoundTrip < TimeSpan.FromSeconds(1.5) &&
                        studyResponse.Study is { Display: { Selected: true, Available: true }, PolicyState: "APPLIED", ClockReady: true, ProjectionPriority: false })
                    {
                        using var studyProbe = RuntimeOperationFile.TryAcquire(false);
                        if (studyProbe is null) _studyWindow?.HideDisplay();
                        else
                        {
                            _studyWindow ??= TrackStudyPresentationWindow(new StudyWindow(_pipe, () => OpenStudyMonitoringClicked(this, new RoutedEventArgs())));
                            _studyWindow.Apply(studyResponse.Study, studyResponse.Noise, studyRoundTrip, studyResponse.StudyPhotos, studyResponse.Npep, studyResponse.NoiseCalibrationStatus);
                            _studyWindow.ShowDisplay();
                        }
                    }
                    else if (!studyBlocked && studyResponse.Outcome == "Succeeded")
                    {
                        if (studyRoundTrip >= TimeSpan.FromSeconds(1.5)) RetainConfirmedSchoolDisplay();
                        // The current sample was already reconciled immediately after the read.
                        else if (IsStudyPresentationBlocked(_studyWindow)) _studyWindow?.HideDisplay();
                    }
                    else if (!studyBlocked && studyResponse.Outcome == "Failed") RetainConfirmedSchoolDisplay();
                    else _studyWindow?.HideDisplay();
                    continue;
                }
                if (studyResponse.Outcome == "Failed") RetainConfirmedSchoolDisplay();
                else _studyWindow?.HideDisplay();
                _studyReportWindow?.HideDisplay();
                // Only a successfully understood absent policy, or an older Host, allows legacy display.
                bool legacy = studyResponse.Outcome == "Succeeded" && studyResponse.Study?.Display?.Selected == false ||
                    studyResponse.Outcome == "Rejected" && studyResponse.ErrorCode is "STUDY_UNSUPPORTED" or "UnknownCapability";
                if (!legacy)
                { _scheduledNoiseWindow?.Hide(); continue; }
                var response = await ManagementRequestAsync(new(1, Guid.NewGuid(), "noise.display.status"));
                if (_lifetime.IsCancellationRequested) break;
                if (response.NoiseDisplay is not { Fallback: true } display || response.Noise is not { State: "Starting" or "Active" } noise ||
                    display.InstanceId != noise.InstanceId || display.SessionId != noise.SessionId ||
                    blocked || RuntimeOperationFile.PriorityRequested || !NotificationDesktopAvailable())
                { _scheduledNoiseWindow?.Hide(); }
                else
                {
                    // Do not hold a reservation while visible: examination and notifications win.
                    using var probe = RuntimeOperationFile.TryAcquire(false);
                    if (probe is null) _scheduledNoiseWindow?.Hide();
                    else
                    {
                        _scheduledNoiseWindow ??= new(_pipe, () => OpenStudyMonitoringClicked(this, new RoutedEventArgs()));
                        _scheduledNoiseWindow.Apply(display, noise);
                        if (!_scheduledNoiseWindow.IsVisible) _scheduledNoiseWindow.Show();
                    }
                }
            }
            catch (Exception e) when (IsManagementError(e))
            {
                _quick?.UpdateStudyReturn(null, 0);
                UpdateStudyHome(null); UpdateWorkspaceManual(null); UpdateWorkspaceReadiness(null, null);
                ObserveHomeHomework(_homeManualDisplay, null); ObserveHomeSchool(null);
                _scheduledNoiseWindow?.Hide(); RetainConfirmedSchoolDisplay();
                _studyReportWindow?.HideDisplay(); RetainConfirmedManualDisplay();
            }
            finally
            {
                UpdateQuickPresentationVisibility();
                if (!_lifetime.IsCancellationRequested && _studyWindow is not null) await _studyWindow.ReportPresentationAsync();
                if (!_lifetime.IsCancellationRequested && _manualStudyWindow is not null) await _manualStudyWindow.ReportPresentationAsync();
                try { await Task.Delay(500, _lifetime.Token); } catch (OperationCanceledException) { }
            }
        }
        _scheduledNoiseWindow?.Hide();
        _studyWindow?.HideDisplay();
        _studyReportWindow?.HideDisplay();
        _manualStudyWindow?.HideDisplay();
    }
    private async Task<HostResponse> ReadDisplayAuxiliaryAsync(HostRequest request, NoiseCalibrationRead? calibrationRead = null)
    {
        try
        {
            return calibrationRead is null ? await ManagementRequestAsync(request) :
                await calibrationRead.RequestAsync(request, ManagementRequestAsync);
        }
        catch (Exception e) when (IsManagementError(e) && !_lifetime.IsCancellationRequested)
        {
            // Reject only the auxiliary observation. A school display still requires fresh primary state.
            return new(Protocol.Version, request.RequestId, "Rejected", "STUDY_AUXILIARY_UNAVAILABLE", "辅助状态待确认。");
        }
    }
    private async Task UpdateStudyReportAsync(bool blocked)
    {
        if (_reportUnsupportedAt is { } unsupported && Stopwatch.GetElapsedTime(unsupported).TotalSeconds < 60) return;
        long sent = Stopwatch.GetTimestamp();
        var reply = await ReadDisplayAuxiliaryAsync(new HostRequest(1, Guid.NewGuid(), "study.report.status"));
        if (reply.ErrorCode is "UnknownCapability" or "STUDY_REPORT_UNSUPPORTED") { _reportUnsupportedAt = Stopwatch.GetTimestamp(); _studyReportWindow?.HideDisplay(); return; }
        _reportUnsupportedAt = null;
        if (_lifetime.IsCancellationRequested || blocked || SchoolStudyPresentationBlocked ||
            reply.Outcome != "Succeeded" || reply.StudyReport is not { Available: true, Data: not null } report)
        { _studyReportWindow?.HideDisplay(); return; }
        using var probe = RuntimeOperationFile.TryAcquire(false);
        if (probe is null) { _studyReportWindow?.HideDisplay(); return; }
        _studyReportWindow ??= TrackStudyPresentationWindow(new StudyReportWindow());
        _studyReportWindow.Apply(report, Stopwatch.GetElapsedTime(sent));
    }
}
