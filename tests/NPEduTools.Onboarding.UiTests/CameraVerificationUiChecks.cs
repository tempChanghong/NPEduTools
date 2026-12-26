using System.IO;
using System.Windows;
using System.Windows.Controls;
using NPEduTools.App;
using NPEduTools.Contracts;
using NPEduTools.Host;

internal static partial class Program
{
    private static void RunCameraVerificationChecks()
    {
        string pipe = "NPEduTools.Test.camera-verify." + Guid.NewGuid().ToString("N");
        using var stop = new CancellationTokenSource();
        var noise = new NoiseState(Guid.NewGuid(), 1, "Idle", "", null, null, null, null, "NoData", null, [], SelectedDeviceId: "mic");
        var cameras = new StudyDeviceService(() => [new("a", "讲台摄像头"), new("b", "后排摄像头")], Path.Combine(_output, pipe));
        var initial = cameras.Snapshot();
        var before = cameras.Handle(new(1, Guid.NewGuid(), "study.devices.select",
            StudyCamera: new("select", initial.InstanceId, initial.Revision, "a"))).StudyDevices!;
        Assert(before.CameraId == "a" && before.Revision > 0, "camera fixture did not seed the original choice");
        int writes = 0;
        string mode = "normal";
        var restarted = Guid.NewGuid();
        var server = Task.Run(() => WorkspaceProxy(pipe, request =>
        {
            if (request.Capability == "noise.devices")
                return Task.FromResult(new HostResponse(1, request.RequestId, "Succeeded", null, "",
                    Noise: noise, NoiseDevices: [new("mic", "讲台麦克风"), new("mic2", "后排麦克风")]));
            if (request.Capability == "study.devices.select")
            {
                if (Interlocked.Increment(ref writes) == 1)
                    Assert(cameras.Handle(request).Outcome == "Succeeded", "first camera change was not committed");
                throw new IOException("drop the write receipt");
            }
            if (request.Capability is "study.devices.refresh-microphone-policy" or "study.devices.refresh")
            {
                var current = Volatile.Read(ref mode);
                if (current == "offline") throw new IOException("camera verification disconnected");
                if (current == "legacy" && request.Capability == "study.devices.refresh-microphone-policy")
                    return Task.FromResult(new HostResponse(1, request.RequestId, "Rejected", "UnknownCapability", ""));
                var state = cameras.Handle(request).StudyDevices!;
                state = current switch
                {
                    "catalog" or "legacy" => state with { Error = "CameraDevicesUnavailable", Cameras = [] },
                    "config" => state with { Error = "CameraConfigurationUnavailable", CameraId = null },
                    "stale" => state with { Revision = before.Revision - 1 },
                    "malformed" => state with { Cameras = [new("b", "")] },
                    "locked" => state with { Error = "CameraDevicesUnavailable", Locked = true, MicrophoneChangeToken = Guid.NewGuid() },
                    "restart-error" => state with { InstanceId = restarted, Revision = 0, Error = "CameraConfigurationUnavailable" },
                    "restart" => state with { InstanceId = restarted, Revision = 0 },
                    _ => state
                };
                return Task.FromResult(new HostResponse(1, request.RequestId, state.Error is null ? "Succeeded" : "Rejected",
                    state.Error, "", StudyDevices: state));
            }
            Assert(request.Noise is null && request.NoiseManagement is null && request.StudyCamera is null,
                "camera verification issued an unexpected device command");
            return Task.FromResult(new HostResponse(1, request.RequestId, "Succeeded", null, "", Study: StudyFixture("Outside")));
        }, stop.Token, supportsSchoolMicrophonePolicy: true));
        var main = PrivateWorkspace(pipe);
        try
        {
            Exercise(main, _ =>
            {
                Click(main, "SettingsNav");
                Click(main, "TeachingSettingsTab");
                Click(main, "SettingsDevicesButton");
                var picker = (StudyDevicePicker)main.WorkspaceDevicesHost.Content;
                var message = picker.CameraMessage;
                var verify = picker.VerifyCamera;
                var camera = picker.StudyCamera;
                PumpUntil(() => camera.IsEnabled && Equals(camera.SelectedValue, "a"), "camera workspace did not load");

                void Submit(string id, int expected)
                {
                    camera.SelectedValue = id;
                    Assert(picker.SaveCamera.IsEnabled, "camera selection cannot be submitted");
                    picker.SaveCamera.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                    PumpUntil(() => verify.IsVisible && verify.IsEnabled && writes == expected, "lost receipt did not offer verification");
                }
                void Check(string scenario, string reason)
                {
                    int count = writes;
                    Volatile.Write(ref mode, scenario);
                    Assert(verify.IsVisible && verify.IsEnabled, "verification was not available");
                    verify.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                    PumpUntil(() => verify.IsEnabled && message.Text.Contains(reason), scenario + " failed to explain verification");
                    Assert(writes == count, "verification replayed a camera change");
                    if (scenario is "normal" or "restart") return;
                    Assert(verify.IsVisible, "an inconclusive read retired the pending change");
                    Assert(message.Text.Contains("更换结果待确认") && !picker.DeviceRefresh.IsVisible &&
                        !camera.IsVisible && !picker.SaveCamera.IsEnabled && !picker.RestoreCamera.IsVisible &&
                        picker.DeviceMessage.Text.Length == 0 && picker.CameraStatus.Text.StartsWith("上次保存：") &&
                        picker.PendingCameraStatus.Text.StartsWith("本次选择："), "verification lost choices or crossed device panels");
                }
                void Capture(int width, int height, string name)
                {
                    main.Width = width;
                    main.Height = height;
                    main.UpdateLayout();
                    picker.CameraPane.BringIntoView();
                    main.UpdateLayout();
                    Reachable(main, picker.CameraStatus);
                    Reachable(main, picker.PendingCameraStatus);
                    Reachable(main, message);
                    Reachable(main, verify);
                    Snapshot(main, name + ".png");
                }

                Submit("b", 1);
                Check("catalog", "摄像头列表");
                Assert(!picker.StudyMicrophone.IsEnabled && !picker.EquipmentSecret.IsEnabled, "rejected read allowed an edit");
                Capture(840, 600, "camera-list-narrow");
                Check("config", "已保存的摄像头设置");
                Assert(!message.Text.Contains("断开") && !message.Text.Contains("列表"), "configuration failure looked like a disconnect");
                Capture(1040, 760, "camera-settings-wide");
                Check("legacy", "摄像头列表");
                Check("offline", "连接后台");
                Check("malformed", "设备状态");
                Check("stale", "最新");
                Assert(picker.CameraStatus.Text.Contains("讲台") && picker.PendingCameraStatus.Text.Contains("后排"),
                    "old snapshot consumed the submitted draft or original choice");
                Check("locked", "摄像头列表");
                Assert(picker.StudyMicrophone.IsEnabled && !camera.IsEnabled, "a scoped microphone grant unlocked the wrong device");
                Check("normal", "已保存本次选择");
                Assert(!verify.IsVisible && Equals(camera.SelectedValue, "b") && cameras.Snapshot().CameraId == "b" && writes == 1,
                    "lost camera receipt did not reconcile to exactly one Host save");
                Snapshot(main, "camera-confirmed.png");
                Checks.Add("Camera catalog, configuration, legacy, offline, stale and school-granted reads preserve one unresolved choice. A healthy read confirms the single committed write.");

                Submit("a", 2);
                Check("normal", "更换未生效");
                Assert(!verify.IsVisible && picker.CameraStatus.Text.Contains("后排") && picker.RestoreCamera.IsVisible,
                    "the unchanged camera was mistaken for a successful replacement");
                Snapshot(main, "camera-unchanged.png");
                Submit("a", 3);
                Check("restart-error", "后台已变化");
                Assert(verify.IsVisible && message.Text.Contains("摄像头设置"), "restart plus read failure retired the attempt early");
                Capture(840, 600, "camera-restart");
                Check("restart", "原操作结果未确认");
                Assert(!verify.IsVisible && Equals(camera.SelectedValue, "b") && !picker.SaveCamera.IsEnabled && writes == 3,
                    "restarted Host inherited a stale draft or claimed the former result");
                Checks.Add("Unchanged and restarted camera states are distinct. An unreadable replacement Host cannot certify a prior save.");
                main.Close();
            });
        }
        finally
        {
            stop.Cancel();
            try { server.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
        }
    }
}
