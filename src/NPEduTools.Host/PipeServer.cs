using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using NPEduTools.Contracts;
using NPEduTools.Core;
using NPEduTools.Integrations.Npep;

namespace NPEduTools.Host;

[SupportedOSPlatform("windows")]
public sealed partial class PipeServer(string pipeName, ILessonStatusReader reader, Action<string> log,
    StatusMonitor? monitor = null, Action? stop = null, LaunchService? launch = null, TouchAssistService? touch = null,
    SchoolClockMonitor? schoolClock = null, RecordingService? recording = null, ExamAwareService? examAware = null, ClassroomModeService? classroom = null, NpepRuntime? npep = null,
    RuntimeOperationGate? runtimeGate = null, RemoteExamExecutor? remoteExam = null, NoiseService? noise = null, SecRandomService? secRandom = null, NoiseDisplayService? noiseDisplay = null,
    Func<bool>? prepareStop = null, StudySettingsService? study = null, StudyDisplayService? studyDisplay = null, StudyDeviceService? studyDevices = null,
    SoundMeterService? soundMeter = null, StudyPhotoService? studyPhotos = null, StudyExitService? studyExit = null, StudyReportService? studyReport = null, ManualStudyService? manualStudy=null, StudyRecoveryService? studyRecovery=null, StudySeatingUploadService? seatingUploads=null,
    SchoolUpdateMaintenance? updates = null, SchoolManagementService? schoolManagement = null, ManagedUninstall? uninstall = null)
{
    private readonly SemaphoreSlim _subscriptions = new(2, 2);
    private readonly TaskCompletionSource _watchStopping = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public async Task RunAsync(CancellationToken token)
    {
        // Four fixed accept loops bound active connections, parsing buffers and stalled clients.
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        async Task RunLoopAsync()
        {
            try { await AcceptLoopAsync(lifetime.Token); }
            catch { lifetime.Cancel(); throw; }
        }
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => RunLoopAsync()));
    }

    // An elevated Host's CurrentUserOnly control pipe may reject the same user's
    // medium-integrity software center. Never grant it write access to that pipe.
    internal static async Task ServeVersionAsync(string name, CancellationToken token)
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (identity.User is null) return;
            var bytes = Encoding.ASCII.GetBytes(typeof(SchoolUpdateMaintenance).Assembly.GetName().Version!.ToString(4));
            byte[] frame = [(byte)bytes.Length, .. bytes];
            var acl = new PipeSecurity();
            acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
                PipeAccessRights.FullControl, AccessControlType.Deny));
            acl.AddAccessRule(new PipeAccessRule(identity.User, PipeAccessRights.Read, AccessControlType.Allow));
            while (!token.IsCancellationRequested)
            {
                await using var pipe = NamedPipeServerStreamAcl.Create(name + ".running-version", PipeDirection.Out,
                    1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance,
                    0, 256, acl);
                await pipe.WaitForConnectionAsync(token);
                if (!IsCurrentSession(pipe)) continue;
                try { await pipe.WriteAsync(frame, token); }
                catch (IOException) { /* Reader disconnected. */ }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
        {
            // Optional probe. Its name being occupied must not stop the control pipe.
            Console.Error.WriteLine($"Version probe unavailable: {ex.GetType().Name}");
        }
    }

    private async Task AcceptLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            await using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 4,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try
            {
                await pipe.WaitForConnectionAsync(token);
                if (!IsCurrentSession(pipe)) continue;
                using var readDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                readDeadline.CancelAfter(TimeSpan.FromSeconds(2));
                var request = await Protocol.ReadAsync<HostRequest>(pipe, readDeadline.Token);
                bool clockRequested = request.Capability == "study.status.clock";
                bool seatingEpochRequested = clockRequested || request.Capability == "study.status.seating-epoch";
                bool calibrationRequested = NoiseCalibrationStatusContract.BaseCapability(request.Capability) is not null;
                if (NoiseCalibrationStatusContract.BaseCapability(request.Capability) is { } calibrationBase)
                    request = request with { Capability = calibrationBase };
                var watch = Stopwatch.StartNew();
                HostResponse response;
                string? error = Protocol.Validate(request);
                using var shutdownReservation = error is null && request.Capability == "host.stop"
                    ? runtimeGate?.TryEnterMutation() : null;
                if (error is null && request.Capability == "classisland.watch")
                {
                    await WatchAsync(pipe, request, token);
                    continue;
                }
                if (error is not null)
                {
                    response = new(Protocol.Version, request.RequestId, "Rejected", error, "请求无效或协议不兼容。");
                    if(error=="InvalidNoiseManagementCommand")studyExit?.ObserveAuthorization(request,response);
                }
                else if (request.Capability is "software.uninstall.check" or "software.uninstall.authorize")
                {
                    if (uninstall is null || npep is null ||
                        !IsClientExecutable(pipe, SchoolUpdateWorker.ProductPath("NPDownloader.exe")))
                        response = new(1, request.RequestId, "Rejected", "UNINSTALL_UNAVAILABLE", "需要从本机已安装的 NPDownloader 核对卸载。");
                    else
                    {
                        try
                        {
                            var current = await uninstall.ExchangeAsync(npep, request.UninstallInput, token);
                            response = new(1, request.RequestId, "Succeeded", null, "本机卸载验证状态。", UninstallStatus: current);
                        }
                        catch (Exception failure) when (ManagedUninstall.CheckFailure(failure))
                        {
                            response = new(1, request.RequestId, "Rejected", failure is NpepException problem ? problem.Code :
                                failure is HttpRequestException or OperationCanceledException ? "UNINSTALL_NETWORK_UNAVAILABLE" :
                                "UNINSTALL_CHECK_UNAVAILABLE", "无法核对学校卸载策略。");
                        }
                    }
                }
                else if (request.Capability == LocalUpgradeRequest.Capability)
                {
                    string bundle = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ".."));
                    var pending = LocalUpgradeRequest.Read(bundle);
                    bool accepted = pending?.Id == request.RequestId && updates is not null && noise is not null && stop is not null &&
                        IsClientExecutable(pipe, Path.Combine(bundle, "NPEduTools.App.exe")) &&
                        await updates.HandoffLocalAsync(pending.IsCurrent, pending.IsCommitted, pending.PublishState,
                            consume => noise.AuthorizeLocalUpgrade(request with { Capability = "host.stop" }, consume), token);
                    response = accepted
                        ? new(1, request.RequestId, "Succeeded", null, "CLOSE")
                        : new(1, request.RequestId, "Rejected", "LOCAL_UPGRADE_NOT_READY", "本机升级停机尚未确认。");
                }
                else if (request.Capability is "software.update.status" or "software.update.status.recovery" or "software.update.status.details" or "software.update.consent" or "software.update.desktop-ready")
                {
                    if (npep?.UpdateStatus() is not { } status || updates is null)
                        response = new(1, request.RequestId, "Rejected", "UPDATE_UNAVAILABLE", "本机暂未支持学校软件维护。");
                    else if (request.Capability == "software.update.consent" &&
                        (!IsClientExecutable(pipe, SchoolUpdateWorker.ProductPath("NPDownloader.exe")) ||
                         !npep.AcceptUpdateInvitation(request.SoftwareUpdateConsent!.EnrollmentId)))
                        response = new(1, request.RequestId, "Rejected", "INVITATION_CHANGED", "请在已安装的 NPDownloader 中重新核对当前学校邀请。");
                    else if (request.Capability == "software.update.desktop-ready")
                    {
                        string app = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "NPEduTools.App.exe"));
                        bool close = IsClientExecutable(pipe, app) && await updates.DesktopReadyAsync(token);
                        response = new(1, request.RequestId, "Succeeded", null, close ? "CLOSE" : "CONTINUE");
                    }
                    else
                    {
                        var current = updates.CheckingDesktop ? status with { State = "WAITING_DESKTOP" } : npep.UpdateStatus();
                        response = new(1, request.RequestId, "Succeeded", null, "本机学校软件维护状态。",
                            SoftwareUpdate: current?.ForStatusReply(request.Capability));
                    }
                }
                else if (request.Capability is "website.policy.status" or "website.policy.observed" or WebsitePolicySummary.Capability)
                {
                    string app = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "NPEduTools.App.exe"));
                    if (!IsClientExecutable(pipe, app))
                        response = new(1, request.RequestId, "Rejected", "WEBSITE_OBSERVER_UNAVAILABLE", "请使用配套的教室端观察器。");
                    else if (request.Capability == WebsitePolicySummary.Capability)
                        response = new(Protocol.Version, request.RequestId, "Succeeded", null, "网站防护状态。",
                            WebsiteSummary: schoolManagement?.ReadWebsitePolicySummary());
                    else if (request.WebsitePolicyEvidence is { } evidence)
                        response = schoolManagement?.ObserveWebsitePolicyDesktop(evidence) == true
                            ? new(1, request.RequestId, "Succeeded", null, "已记录当前 Edge 前台观察。")
                            : new(1, request.RequestId, "Rejected", "WEBSITE_POLICY_CHANGED", "教室策略已变更。");
                    else
                        response = new(1, request.RequestId, "Succeeded", null, "当前教室网站规则。", WebsitePolicy: schoolManagement?.ReadWebsitePolicyDesktop());
                }
                else if (request.Capability == "host.ping")
                    response = new(Protocol.Version, request.RequestId, "Succeeded", null, "Host 已就绪。");
                else if (request.Capability == "noise.meter.command")
                {
                    using var meterDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    meterDeadline.CancelAfter(request.TimeoutMs);
                    try
                    {
                        response = soundMeter is null ? new(1, request.RequestId, "Rejected", "METER_UNSUPPORTED", "请更新后台以使用联机校准 (Beta)。")
                            : (await soundMeter.HandleAsync(request, meterDeadline.Token)) with { NoiseProtection = noise?.Protection() };
                    }
                    catch (OperationCanceledException) when (meterDeadline.IsCancellationRequested && !token.IsCancellationRequested)
                    {
                        // This request expired, but Host is still available. The service
                        // has released its selected handle before returning this failure.
                        response = new(1, request.RequestId, "Rejected", "METER_TIMEDOUT",
                            "联机请求超时，连接已释放；请核对仪表后重新刷新或读取，未使用旧读数。", NoiseProtection: noise?.Protection());
                    }
                }
                else if (request.Capability == "study.devices.microphone")
                {
                    response = noise?.IsMicrophonePresent(request.Noise!.DeviceId) == true
                        ? noise!.Handle(request with { Capability = "noise.command" })
                        : new(1, request.RequestId, "Rejected", "NoiseDeviceUnavailable", "所选麦克风已不可用，请刷新；未更换设备。", Noise: noise?.Snapshot());
                }
                else if (request.Capability.StartsWith("study.devices.", StringComparison.Ordinal))
                    response = studyDevices?.Handle(request) ?? new(1, request.RequestId, "Rejected", "STUDY_UNSUPPORTED", "请更新后台以设置自习设备。");
                else if (request.Capability is "study.seating.upload.status" or "study.seating.upload" or
                    "study.seating.upload.status.scoped" or "study.seating.upload.scoped")
                {
                    using var seatingDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    seatingDeadline.CancelAfter(request.TimeoutMs);
                    response = seatingUploads is null ? new(1, request.RequestId, "Rejected", "SEATING_UPLOAD_UNSUPPORTED", "请更新后台以上传自习座位表。")
                        : await seatingUploads.HandleAsync(request, seatingDeadline.Token);
                }
                else if (request.Capability == "study.seating")
                    response = study?.ReadSeating(request) ?? new(1, request.RequestId, "Rejected", "STUDY_UNSUPPORTED", "座位表读取尚未接入。");
                else if (request.Capability == "study.seating.presentation")
                    response = study is not null && studyDisplay is not null ? study.ReceiveSeating(request, studyDisplay.Snapshot()) : new(1, request.RequestId, "Rejected", "STUDY_UNSUPPORTED", "座位表展示尚未接入。");
                else if (request.Capability == "study.homework")
                    response = study?.ReadHomework(request) ?? new(1, request.RequestId, "Rejected", "STUDY_UNSUPPORTED", "作业读取尚未接入。");
                else if(request.Capability.StartsWith("manual.study.",StringComparison.Ordinal))
                {
                    if(manualStudy is null)response=new(1,request.RequestId,"Rejected","MANUAL_STUDY_UNSUPPORTED","请更新后台。");
                    else if(request.Capability=="manual.study.report.status")response=new(1,request.RequestId,"Succeeded",null,"手动自习报告。",StudyReport:manualStudy.Report());
                    else if(request.Capability is "manual.study.status" or "manual.study.command" or "manual.study.banjian" or "manual.study.banjian.edit")response=manualStudy.Handle(request);
                    else response=manualStudy.Display.Handle(request with {Capability=request.Capability[7..]}) with {Noise=noise?.Snapshot(),ManualStudy=manualStudy.Status()};
                }
                else if(request.Capability=="study.recovery.status")response=new(1,request.RequestId,"Succeeded",null,"定时自习异常恢复状态。",StudyExit:studyRecovery?.Snapshot());
                else if (request.Capability == "study.report.status")
                    response = studyReport is null ? new(1, request.RequestId, "Rejected", "STUDY_REPORT_UNSUPPORTED", "自习报告尚未接入。")
                        : new(1, request.RequestId, "Succeeded", null, "本机自习报告。", StudyReport: studyReport.Snapshot());
                else if(request.Capability is "study.exit.begin" or "study.exit.status")
                    response=studyExit is null?new(1,request.RequestId,"Rejected","STUDY_EXIT_UNSUPPORTED","自习退出验证尚未接入。")
                        : request.Capability=="study.exit.begin"?studyExit.Begin(request):new(1,request.RequestId,"Succeeded",null,"本次自习退出验证状态。",StudyExit:studyExit.Snapshot());
                else if (request.Capability == "study.photos.exit-intent")
                    response = studyPhotos?.ExitIntent(request) ?? new(1, request.RequestId, "Rejected", "STUDY_PHOTOS_UNSUPPORTED", "照片功能尚未接入。");
                else if (request.Capability == "study.photos.flush")
                {
                    try { if (studyPhotos is not null) await studyPhotos.FlushAsync(token); }
                    catch (TimeoutException) { }
                    response = new(1, request.RequestId, "Succeeded", null, "取图等待已结束；不等待网络上传。");
                }
                else if (request.Capability is "study.status.seating" or "study.status.photos")
                {
                    response = study is null ? new(1, request.RequestId, "Rejected", "STUDY_UNSUPPORTED", "自习展示尚未接入。")
                        : studyDisplay is not null ? studyDisplay.Handle(request with { Capability = "study.status" }) with { Noise = noise?.Snapshot() }
                        : new(1, request.RequestId, "Succeeded", null, "学校自习状态。", Study: study.Snapshot());
                    if (request.Capability == "study.status.photos") response = response with { StudyPhotos = studyPhotos?.Snapshot() };
                }
                else if (request.Capability is "study.status" or "study.hide" or "study.show" or "study.reminder" or "study.presentation" or "study.presentation.epoch" or "study.banjian" or "study.banjian.edit")
                {
                    response = study is null ? new(Protocol.Version, request.RequestId, "Rejected", "STUDY_UNSUPPORTED", "请更新后台以读取自习配置。")
                        : studyDisplay is not null ? studyDisplay.Handle(request) with { Noise = noise?.Snapshot() }
                        : request.Capability == "study.status" ? new(Protocol.Version, request.RequestId, "Succeeded", null, "学校自习状态。", Study: study.Snapshot())
                        : new(Protocol.Version, request.RequestId, "Rejected", "STUDY_UNSUPPORTED", "展示控制尚未接入。" );
                    // Old Apps deserialize strictly: optional seating metadata is opt-in only.
                    if (response.Study is { } oldState) response = response with { Study = oldState with { Seating = null } };
                }
                else if (request.Capability.StartsWith("secrandom.", StringComparison.Ordinal))
                    response = secRandom?.Handle(request) ?? new(Protocol.Version, request.RequestId, "Rejected", "SecRandomUnavailable", "请重启新版后台以使用 SecRandom。");
                else if (request.Capability.StartsWith("noise.reference.", StringComparison.Ordinal))
                    response = noise?.ReferenceHandle(request, study?.DisplaySnapshot().State) ??
                        new(1, request.RequestId, "Rejected", "REFERENCE_UNSUPPORTED", "请更新后台以使用外部参考校准。");
                else if (request.Capability.StartsWith("noise.calibration.", StringComparison.Ordinal))
                {
                    var context = study?.DisplaySnapshot();
                    response = noise?.CalibrationHandle(request, context?.Scope, context?.State) ??
                        new(1, request.RequestId, "Rejected", "CALIBRATION_UNSUPPORTED", "请更新后台以使用快速校准。");
                }
                else if (request.Capability.StartsWith("noise.management.", StringComparison.Ordinal))
                {
                    if(request.NoiseManagement is {} command && studyExit?.CanAuthorize(command)==false || request.Capability=="noise.management.prepare-exit" && studyExit?.CanComplete(request.RequestId)==false)
                        response=new(1,request.RequestId,"Rejected","EXIT_VERIFICATION_FAILED","本次退出验证已经结束；未停止后台。");
                    else {
                        response = noise?.ManagementHandle(request) ?? new(Protocol.Version, request.RequestId, "Rejected", "NoiseUnavailable", "请重启新版后台。");
                        studyExit?.ObserveAuthorization(request,response);
                        if(request.NoiseManagement?.Action=="authorize" && request.NoiseManagement.TargetRequestId is {} target && studyExit?.CanComplete(target)==false && response.Outcome=="Succeeded")
                            response=new(1,request.RequestId,"Rejected","EXIT_VERIFICATION_FAILED","本次退出验证已经超时；未停止后台。");
                    }
                }
                else if (request.Capability.StartsWith("noise.display.", StringComparison.Ordinal))
                    response = noiseDisplay?.Handle(request) ?? new(Protocol.Version, request.RequestId, "Rejected", "DISPLAY_UNSUPPORTED", "请重启新版后台。");
                else if (request.Capability is not ("noise.command" or "host.stop") && Protocol.NoiseInterruption(request) &&
                    noise?.AuthorizeInterruption(request) is { } noiseDenied)
                    response = noiseDenied;
                else if (request.Capability.StartsWith("noise.", StringComparison.Ordinal))
                    response = (noise?.Handle(request) ?? new(Protocol.Version, request.RequestId, "Rejected", "NoiseUnavailable", "请重启新版后台以使用噪音监测。"))
                        with { NoiseDisplay = noiseDisplay?.Snapshot() };
                else if (request.Capability is "remoteexam.preflight" or "remoteexam.inspect")
                    response = await RemoteExamPreflightAsync(request, token);
                else if (request.Capability is "remoteexam.status" or "remoteexam.command")
                    response = await RemoteExamLocalAsync(request, token);
                else if (request.Capability.StartsWith("npep.", StringComparison.Ordinal))
                    response = npep?.Handle(request) ?? new(Protocol.Version, request.RequestId, "Rejected", "NpepUnavailable", "请更新并重启后台以使用学校互联。");
                else if (request.Capability == "host.cached-status")
                    response = new(Protocol.Version, request.RequestId, "Succeeded", null, "已有本地缓存",
                        SchoolClock: schoolClock?.PeekSnapshot(), Recording: recording?.State,
                        Automatic: recording?.Automatic, ExamAware: examAware?.Snapshot(), ClassroomMode: classroom?.Snapshot);
                else if (request.Capability == "host.stop" && runtimeGate is not null && shutdownReservation is null)
                    response = new(Protocol.Version, request.RequestId, "Rejected", "RuntimeOperationBusy", "正在切换运行环境，后台暂不能停止。");
                else if(request.Capability=="host.stop" && studyExit?.CanComplete(request.RequestId)==false)
                    response=studyExit.Snapshot().State=="Waiting"
                        ? new(1,request.RequestId,"Rejected","EXIT_VERIFICATION_REQUIRED","请先完成本次管理验证；后台继续运行。")
                        : new(1,request.RequestId,"Rejected","EXIT_VERIFICATION_FAILED","本次退出验证未通过；后台继续运行。");
                else if (request.Capability == "host.stop" && noise?.AuthorizeInterruption(request) is { } exitDenied)
                    response = exitDenied;
                else if (request.Capability == "host.stop" && classroom is not null && !classroom.BeginShutdown())
                {
                    noise?.AbortShutdown();
                    response = new(Protocol.Version, request.RequestId, "Rejected", "ClassroomBusy", "课堂模式正在切换，请等待完成或恢复提示后再停止后台。");
                }
                else if (request.Capability.StartsWith("classroom.", StringComparison.Ordinal))
                {
                    response = classroom?.Handle(request) ?? new(Protocol.Version, request.RequestId, "Rejected", "ClassroomUnavailable", "请更新并重启后台以使用课堂模式。");
                    if (request.Capability == "classroom.status" && recording?.State is { } current)
                        response = response with { Recording = new(current.Phase, current.Message, Control: current.Control) };
                }
                else if (request.Capability == "host.stop")
                {
                    if (prepareStop is not null && !prepareStop())
                    {
                        noise?.AbortShutdown(); classroom?.AbortShutdown();
                        response = new(Protocol.Version, request.RequestId, "Rejected", "GUARD_STOP_STORE_UNAVAILABLE", "未能保存正常退出标记，后台未退出；请检查配置目录。");
                    }
                    else
                    {
                        if (stop is not null && recording is not null) await recording.StopAsync();
                        if (stop is not null && touch is not null) await touch.StopAsync();
                        if (stop is not null && launch is not null) await launch.StopAsync();
                        if (stop is not null && monitor is not null) await monitor.StopAsync();
                        if (stop is not null && schoolClock is not null) await schoolClock.StopAsync();
                        response = new(Protocol.Version, request.RequestId, stop is null ? "Rejected" : "Succeeded",
                            stop is null ? "StopUnavailable" : null, "停止后台请求已受理。");
                    }
                }
                else if (request.Capability == "classisland.school-clock")
                    response = new(Protocol.Version, request.RequestId, "Succeeded", null, "学校时间状态",
                        SchoolClock: schoolClock?.Snapshot() ?? SchoolClockFrame.Unavailable("此后台不支持学校时间，请更新后台。"));
                else if (request.Capability.StartsWith("examaware.", StringComparison.Ordinal))
                    response = examAware is not null ? await examAware.HandleAsync(request, token)
                        : new(Protocol.Version, request.RequestId, "Rejected", "ExamAwareUnavailable", "此后台不支持 ExamAware，请更新后台。");
                else if (request.Capability.StartsWith("recording.", StringComparison.Ordinal))
                    response = recording is not null ? await recording.HandleAsync(request)
                        : new(Protocol.Version, request.RequestId, "Rejected", "RecordingUnavailable", "此后台不支持录制管理。");
                else if (request.Capability.StartsWith("presentation.touch.", StringComparison.Ordinal))
                    response = touch is not null ? await touch.HandleAsync(request, token)
                        : new(Protocol.Version, request.RequestId, "Rejected", "TouchUnavailable", "此后台未启用触摸辅助。");
                else if (request.Capability is "classisland.config.get" or "classisland.config.set" or "classisland.start" or "classisland.verify" or "classisland.execution.get")
                    response = launch is not null ? await launch.HandleAsync(request, token)
                        : new(Protocol.Version, request.RequestId, "Rejected", "LaunchUnavailable", "此后台未启用启动功能。");
                else
                {
                    // Client disconnection does not cancel an accepted read-only operation.
                    var result = await reader.ReadAsync(new(TimeSpan.FromMilliseconds(request.TimeoutMs),
                        TimeSpan.FromMilliseconds(request.ObserveMs), request.Capability == "classisland.schedule", request.SchoolDate), token);
                    var status = result.Status;
                    response = new(Protocol.Version, request.RequestId, result.Outcome, result.ErrorCode, result.Message,
                        status is null ? null : new(status.SampleStartedAt, status.SampleCompletedAt, status.State,
                            status.Subject, status.IsTimerRunning, status.IsClassPlanLoaded, status.IsClassPlanEnabled,
                            status.CurrentSelectedIndex, status.ObservedEvents), Schedule: result.Schedule, Forecast: result.Forecast);
                }
                // Old Apps reject unknown fields, including nested seating metadata.
                if (!clockRequested && response.Study?.ClockSample is not null)
                    response = response with { Study = response.Study with { ClockSample = null } };
                if (!seatingEpochRequested && response.Study?.Seating is { } legacySeating)
                    response = response with { Study = response.Study with { Seating = legacySeating with { ObservationEpoch = null } } };
                response = WithStudyConnection(request, response);
                response = WithCalibrationStatus(calibrationRequested, response);
                // Structured diagnostics contain identifiers and outcomes, never lesson contents.
                log(JsonSerializer.Serialize(new
                {
                    timestamp = DateTimeOffset.UtcNow, request.RequestId, response.Outcome, response.ErrorCode,
                    elapsedMs = watch.ElapsedMilliseconds
                }, Protocol.Json));
                using var writeDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                writeDeadline.CancelAfter(TimeSpan.FromSeconds(2));
                if (error is null && request.Capability is ("host.stop" or LocalUpgradeRequest.Capability) &&
                    stop is not null && response.Outcome == "Succeeded")
                {
                    try { await Protocol.WriteAsync(pipe, response, writeDeadline.Token); }
                    finally
                    {
                        // Accepted shutdown survives client disconnection. Wake subscriptions and
                        // wait for their final frame/disconnection, rather than
                        // assuming a heartbeat will be scheduled within a fixed sleep on a busy machine.
                        await DrainSubscriptionsAsync(token);
                        stop();
                    }
                }
                else await Protocol.WriteAsync(pipe, response, writeDeadline.Token);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
            {
                log(JsonSerializer.Serialize(new { timestamp = DateTimeOffset.UtcNow, error = "ClientTransportError", type = ex.GetType().Name }));
            }
        }
    }

    private async Task<HostResponse> RemoteExamPreflightAsync(HostRequest request, CancellationToken token)
    {
        if (remoteExam is null) return new(Protocol.Version, request.RequestId, "Rejected", "RemoteExamUnavailable", "此后台不支持考试环境检查，请重启新版后台。");
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromMilliseconds(request.TimeoutMs));
            var current = request.Capability == "remoteexam.inspect"
                ? await remoteExam.InspectLocallyAsync(deadline.Token) : await remoteExam.PreflightAsync(deadline.Token, switchMode: true);
            return new(Protocol.Version, request.RequestId, "Succeeded", null,
                "本机检查通过：后台具有管理员权限，录制器空闲，程序路径有效。" +
                (current.ExamAwareReady ? "ExamAware2 桥接已就绪。" : "ExamAware2 桥接尚未就绪，实际切换时需要准备并确认。") +
                (current.ClassIslandStopped ? "ClassIsland 当前已停止。" : "ClassIsland 当前实例已核实。") +
                "本次仅检查，没有切换软件或修改自启动。实际远程执行还需要本机许可和学校服务授权。",
                ClassroomMode: classroom?.Snapshot, RemoteExam: RemoteExamSnapshot());
        }
        catch (RemoteExamException error)
        { return new(Protocol.Version, request.RequestId, "Rejected", error.Code, error.LocalMessage ?? RemoteExamPreflightMessage(error.Code)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or
            System.ComponentModel.Win32Exception or LaunchTargetException or OperationCanceledException)
        { return new(Protocol.Version, request.RequestId, "Rejected", "PREFLIGHT_UNAVAILABLE", "未能完成本机检查，请核对程序位置、桥接和后台状态。没有执行软件切换。"); }
    }

    private static string RemoteExamPreflightMessage(string code) => code switch
    {
        "HOST_NOT_ELEVATED" => "当前实际执行的后台没有管理员权限。请在结束录制后退出整个 NPEduTools，再以管理员身份启动；只提升前台不会替换已运行的普通权限后台。",
        "RECORDING_BUSY" => "录制器正在工作或状态未确认，本次不切换，也不会停止录制。",
        "OPERATION_BUSY" => "当前有通知窗口或软件管理操作，请处理完后重新检查。",
        "CLASSISLAND_TASK_REQUIRED" => "请先在 ClassIsland 设置中创建并核实当前程序的管理员自启动任务。远程操作不会新建或覆盖任务。",
        "STARTUP_NOT_READY" => "自启动设置尚未得到确认，请检查 ExamAware 桥接权限及 ClassIsland 管理员任务；如切换已开始，请在课堂模式中恢复切换前设置。",
        "MODE_CONTROL_UNAVAILABLE" => "后台尚不支持完整考试模式，请更新并重启后台。",
        "DAILY_MODE_REQUIRED" => "当前仍是本地考试模式。请先在课堂模式中返回日常，再核实并解除本次远程录课暂停。",
        "CLASSISLAND_CONFIGURATION_REQUIRED" => "请先保存 ClassIsland 程序位置并处理配置警告。",
        "EXAMAWARE_CONFIGURATION_REQUIRED" => "请先保存 ExamAware2 程序位置并处理桥接服务配置问题。",
        "CLASSISLAND_EXECUTABLE_INVALID" => "ClassIsland 程序文件无效或缺失，请在 ClassIsland 设置中重新保存位置。",
        "EXAMAWARE_EXECUTABLE_INVALID" => "ExamAware2 程序文件无效、缺失或版本不受支持，请在考试看板中重新保存位置。",
        "EXAMAWARE_EXECUTABLE_UNREADABLE" => "无法读取 ExamAware2 程序文件，请检查位置和文件访问权限。",
        "CLASSISLAND_IDENTITY_UNAVAILABLE" => "无法核实 ClassIsland 的路径、用户、会话或唯一实例，请先检查本地运行状态。",
        "EXAMAWARE_IDENTITY_UNAVAILABLE" => "无法核实 ExamAware2 的程序实例或所属用户，请检查其他位置、用户或会话中的进程。",
        "CONFIGURATION_DRIFT" => "检查期间程序配置发生变化，请重新检查。",
        "DESKTOP_UNAVAILABLE" => "当前交互桌面不可用，请解锁电脑后重新检查。",
        "RECOVERY_REQUIRED" => "存在未解决的切换记录，请先核实并处理原操作。",
        "STORAGE_UNAVAILABLE" => "远程考试状态文件不可用，原记录已保留，请先处理存储问题。",
        "STATE_CHANGED" => "本地状态已变化，请重新核实后再操作。",
        "POLICY_CHANGED" => "学校绑定或许可版本已变化，请刷新后重新确认。",
        "CONTROL_OFFLINE" => "请等待当前学校连接恢复后再开启许可；离线时仍可关闭已有许可。",
        "POLICY_STORE_UNAVAILABLE" => "本地许可文件不可用，控制已禁用，原文件已保留。",
        "RESOLUTION_NOT_REQUIRED" => "该操作没有持有 N3 暂停，无需结束。",
        "OPERATION_NOT_FOUND" => "找不到该操作记录，请刷新状态。",
        _ => "本机检查未通过：" + code
    };

    private async Task WatchAsync(Stream pipe, HostRequest request, CancellationToken token)
    {
        bool accepted = monitor is not null && !_watchStopping.Task.IsCompleted && await _subscriptions.WaitAsync(0, token);
        try
        {
            do
            {
                var snapshot = accepted || (_watchStopping.Task.IsCompleted && monitor is not null)
                    ? monitor!.Snapshot(request.RequestId) : new WatchSnapshot(
                    Protocol.Version, request.RequestId, Guid.Empty, 0, Guid.Empty, DateTimeOffset.UtcNow,
                    "Rejected", "SubscriptionLimit", "状态订阅已达上限，请关闭多余窗口后重试。", null);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(2));
                await Protocol.WriteAsync(pipe, snapshot, deadline.Token);
                if (!accepted || snapshot.Outcome == "Stopped") return;
                await Task.WhenAny(Task.Delay(TimeSpan.FromSeconds(1), token), _watchStopping.Task);
            } while (!token.IsCancellationRequested);
        }
        finally { if (accepted) _subscriptions.Release(); }
    }

    private async Task DrainSubscriptionsAsync(CancellationToken token)
    {
        _watchStopping.TrySetResult();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(4));
        int acquired = 0;
        try
        {
            // Both slots become available only after the active writers have completed.
            // Each write is independently bounded, so an unread client cannot hold shutdown forever.
            for (; acquired < 2; acquired++) await _subscriptions.WaitAsync(deadline.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            log(JsonSerializer.Serialize(new { timestamp = DateTimeOffset.UtcNow, error = "SubscriptionShutdownDeadline" }));
        }
        finally { if (acquired > 0) _subscriptions.Release(acquired); }
    }

    private static bool IsCurrentSession(NamedPipeServerStream pipe)
    {
        // Ask the connected pipe for its peer session. A legitimate client may
        // disallow opening its process. Keep executable checks separate.
        using var host = Process.GetCurrentProcess();
        return GetNamedPipeClientSessionId(pipe.SafePipeHandle, out uint session)
            && session == host.SessionId;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientSessionId(SafePipeHandle pipe, out uint clientSessionId);

    private static bool IsClientExecutable(NamedPipeServerStream pipe, string expectedPath)
    {
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint id)) return false;
        try
        {
            using var client = Process.GetProcessById(checked((int)id));
            return string.Equals(client.MainModule?.FileName, expectedPath, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or ArgumentException) { return false; }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint clientProcessId);
}
