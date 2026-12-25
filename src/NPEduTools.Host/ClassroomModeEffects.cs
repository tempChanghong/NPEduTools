using System.Diagnostics;
using System.Runtime.Versioning;
using NPEduTools.ClassIsland.Admin;
using NPEduTools.Contracts;
using NPEduTools.Core;

namespace NPEduTools.Host;

[SupportedOSPlatform("windows")]
public sealed partial class ClassroomModeEffects(LaunchService launch, ExamAwareService examAware, RecordingService recording, ILessonStatusReader? reader = null) : IClassroomModeEffects, IRemoteClassroomModeEffects
{
    private readonly string _helper = AdminHelperPath.FromHostDirectory(AppContext.BaseDirectory);
    private async Task<LaunchSettings> ClassIslandSettingsAsync()
    {
        var response = await launch.HandleAsync(new(Protocol.Version, Guid.NewGuid(), "classisland.config.get"), CancellationToken.None);
        if (response.Outcome != "Succeeded" || response.Launch is not { StorageWarning: null, Settings.ExecutablePath: not null } data)
            throw new InvalidOperationException("请先在 ClassIsland 页面保存程序位置，并处理配置警告。");
        return data.Settings;
    }
    private async Task<AdminStatus> ClassIslandStatusAsync(string path)
    {
        var response = await AdminClient.RunAsync(_helper, "status", path);
        if (response.Outcome != "Succeeded" || response.Status is not { TaskState: "Enabled" or "Disabled" or "Missing" } status)
            throw new InvalidOperationException("无法核对 ClassIsland 管理员自启动任务；同名冲突任务不会被覆盖。 " + response.Message);
        return status;
    }
    private static bool Ready(ExamAwareStatus state) => state.BridgeState == "Connected" &&
        state.CanSetAutoStart && state.AutoStartRegistered is not null &&
        state.PlanOperation?.State != "Sending" && state.AutoStartChange?.State != "Sending" && state.Quit?.State is not ("Sending" or "AwaitingExit");
    public async Task<ClassroomStartupSnapshot> ObserveAsync(bool connect)
    {
        var ci = await ClassIslandSettingsAsync();
        var task = await ClassIslandStatusAsync(ci.ExecutablePath!);
        var ea = examAware.Snapshot();
        if (string.IsNullOrWhiteSpace(ea.ExecutablePath)) throw new InvalidOperationException("请先在考试看板页面保存 ExamAware2 程序位置。");
        if (!Ready(ea) && connect && ea.BridgeState != "Connected")
        {
            var result = await examAware.HandleAsync(new(Protocol.Version, Guid.NewGuid(), "examaware.start"), CancellationToken.None);
            if (result.Outcome != "Accepted") throw new InvalidOperationException(result.Message);
            var watch = Stopwatch.StartNew();
            while (watch.Elapsed < TimeSpan.FromSeconds(18))
            {
                await Task.Delay(250);
                ea = examAware.Snapshot();
                if (Ready(ea)) break;
            }
        }
        if (!Ready(ea)) throw new InvalidOperationException("ExamAware 桥接未就绪。请检查配对、桥接 0.3.0 或兼容版本及自启动设置权限，再重试。");
        var currentCi = await ClassIslandSettingsAsync();
        if (ci != currentCi) throw new InvalidOperationException("ClassIsland 位置已改变，请重新检查。");
        return new(ci.ExecutablePath!, ci.Revision, task.TaskState == "Enabled",
            ea.ExecutablePath!, ea.Revision, ea.AutoStartRegistered!.Value);
    }
    public async Task SetClassIslandAsync(ClassroomStartupSnapshot expected, bool enabled)
    {
        ClassroomModeService.RequireSamePrograms(expected, await ObserveAsync(false));
        var status = await ClassIslandStatusAsync(expected.ClassIslandPath);
        if ((status.TaskState == "Enabled") == enabled) return;
        var result = await AdminClient.RunAsync(_helper, enabled ? "enable" : "disable", expected.ClassIslandPath, status.Fingerprint);
        if (result.Outcome != "Succeeded" || result.Status?.TaskState != (enabled ? "Enabled" : "Disabled"))
            throw new InvalidOperationException(result.Message);
    }
    public async Task SetExamAwareAsync(ClassroomStartupSnapshot expected, bool enabled)
    {
        ClassroomModeService.RequireSamePrograms(expected, await ObserveAsync(false));
        var id = Guid.NewGuid();
        var response = await examAware.HandleAsync(new(Protocol.Version, id, "examaware.autostart.set",
            ExpectedRevision: expected.ExamAwareRevision, AutoStartEnabled: enabled), CancellationToken.None);
        if (response.Outcome != "Accepted") throw new InvalidOperationException(response.Message);
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(15))
        {
            await Task.Delay(200);
            var state = examAware.Snapshot();
            if (state.AutoStartChange is not { } change || change.RequestId != id)
                throw new InvalidOperationException("ExamAware 自启动操作状态被替换，请核实实际设置。");
            if (change.State == "Sending") continue;
            if (change.State != "Succeeded" || change.Registered != enabled)
                throw new InvalidOperationException(change.Message);
            return;
        }
        throw new InvalidOperationException("ExamAware 自启动设置未得到确认。");
    }
    public Task PauseRecordingAsync(Guid? expectedSession, Action commitPause) =>
        recording.PauseForClassroomModeAsync(expectedSession, commitPause);

    public async Task ValidateRemoteAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var ci = await ClassIslandSettingsAsync();
        try { await ClassIslandStatusAsync(ci.ExecutablePath!); }
        catch (InvalidOperationException) { throw new RemoteExamException("CLASSISLAND_TASK_REQUIRED"); }
        var ea = examAware.Snapshot();
        if (ea.BridgeState == "Connected" && (!ea.CanSetAutoStart || ea.AutoStartRegistered is null))
            throw new RemoteExamException("STARTUP_NOT_READY");
        token.ThrowIfCancellationRequested();
    }

    public async Task SetClassIslandRemoteAsync(ClassroomStartupSnapshot expected, bool enabled, Func<Task> beforeDispatch)
    {
        ClassroomModeService.RequireSamePrograms(expected, await ObserveAsync(false));
        var status = await ClassIslandStatusAsync(expected.ClassIslandPath);
        await beforeDispatch();
        if ((status.TaskState == "Enabled") == enabled) return;
        var response = await AdminClient.SetStartupUnderRuntimeLeaseAsync(_helper, expected.ClassIslandPath,
            enabled, status.Fingerprint!, beforeDispatch);
        if (response.Outcome != "Succeeded" || response.Status?.TaskState != (enabled ? "Enabled" : "Disabled"))
            throw new RemoteExamException("STARTUP_NOT_READY", "ClassIsland 管理员自启动设置未完成：" + response.Message +
                (response.ErrorCode is { } code ? $"（{code}）" : ""));
    }

    public async Task SetExamAwareRemoteAsync(ClassroomStartupSnapshot expected, bool enabled, Func<Task> beforeDispatch)
    {
        ClassroomModeService.RequireSamePrograms(expected, await ObserveAsync(false));
        await examAware.SetStartupUnderRuntimeLeaseAsync(expected.ExamAwareRevision, enabled, beforeDispatch);
    }
}
