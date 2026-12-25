using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using NPEduTools.Contracts;

namespace NPEduTools.App;

public partial class StudyDevicePicker
{
    private sealed record DeviceDraft(Guid Instance, string Id, string Name);
    private DeviceDraft? _micDraft, _cameraDraft;
    internal bool HasDraft => _micDraft is not null || _cameraDraft is not null;

    private bool MissingMicrophone => _micDraft is { } mic && !_microphones.Any(d => d.Id == mic.Id);
    private bool MissingCamera => _cameraDraft is { Id.Length: > 0 } cam && _camera is { Error: null } camera &&
        !camera.Cameras.Any(d => d.Id == cam.Id);
    internal string ReadinessHint => !_connected ? "请刷新设备后重试，也可以跳过此项。" :
        MissingMicrophone || MissingCamera ? "未找到所选设备。请重新连接、改选或跳过此项。" :
        HasDraft ? "请先保存或撤销设备选择，也可以跳过此项。" : "请核对设备后继续，也可以跳过此项。";

    // Only user edits create drafts. Rebuilding a catalog or following an external save must not.
    private void RenderChoices(NoiseState noise, StudyDeviceState camera)
    {
        if (_micDraft is { } m && (m.Instance != noise.InstanceId || m.Id == noise.SelectedDeviceId ||
            camera.Locked && !camera.MicrophoneChangeToken.HasValue)) _micDraft = null;
        if (_cameraDraft is { } c && (c.Instance != camera.InstanceId || c.Id == (camera.CameraId ?? "") ||
            camera.Locked)) _cameraDraft = null;

        // Unavailable items exist only in the picker. Save and authorization use the live catalogs.
        var micList = new ObservableCollection<NoiseDevice>(_microphones);
        if (noise.SelectedDeviceId is { } saved && !micList.Any(d => d.Id == saved))
            micList.Add(new(saved, "已保存的麦克风 · 当前不可用" + (_deviceWorkspace ? " · " + DeviceNumber(saved) : "")));
        if (_micDraft is { } mic && !micList.Any(d => d.Id == mic.Id))
            micList.Add(new(mic.Id, mic.Name + "（未找到）"));
        StudyMicrophone.ItemsSource = micList;
        StudyMicrophone.SelectedValue = _micDraft?.Id ?? noise.SelectedDeviceId;

        var camList = new ObservableCollection<StudyCameraDevice> { new("", "暂不使用摄像头") };
        var catalog = camera.Cameras;
        foreach (var device in catalog)
        {
            var same = catalog.Where(d => d.Name == device.Name).ToArray();
            camList.Add(device with { Name = same.Length > 1 ? $"{device.Name}（{Array.FindIndex(same, d => d.Id == device.Id) + 1}）" : device.Name });
        }
        if (camera.CameraId is { } cameraId && !camList.Any(d => d.Id == cameraId)) camList.Add(new(cameraId, "已保存的摄像头 · 当前不可用"));
        if (_cameraDraft is { } cam && !camList.Any(d => d.Id == cam.Id))
            camList.Add(new(cam.Id, cam.Name + "（未找到）"));
        StudyCamera.ItemsSource = camList;
        StudyCamera.SelectedValue = _cameraDraft?.Id ?? camera.CameraId ?? "";
    }

    private void ChoiceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_rendering || !_connected) return;
        EquipmentSecret.Clear();
        if (sender == StudyMicrophone && _noise is { } noise)
        {
            _micDraft = StudyMicrophone.SelectedItem is NoiseDevice mic && mic.Id != noise.SelectedDeviceId
                ? new(noise.InstanceId, mic.Id, mic.Name) : null;
            if (StudyMicrophone.ItemsSource is ObservableCollection<NoiseDevice> items &&
                e.RemovedItems.Count == 1 && e.RemovedItems[0] is NoiseDevice old &&
                old.Id != noise.SelectedDeviceId && !_microphones.Any(d => d.Id == old.Id)) items.Remove(old);
        }
        if (sender == StudyCamera && _camera is { } camera)
        {
            _cameraDraft = StudyCamera.SelectedItem is StudyCameraDevice cam && cam.Id != (camera.CameraId ?? "")
                ? new(camera.InstanceId, cam.Id, cam.Name) : null;
            if (StudyCamera.ItemsSource is ObservableCollection<StudyCameraDevice> items &&
                e.RemovedItems.Count == 1 && e.RemovedItems[0] is StudyCameraDevice old &&
                old.Id.Length > 0 && old.Id != camera.CameraId && !camera.Cameras.Any(d => d.Id == old.Id)) items.Remove(old);
        }
        Feedback(sender == StudyCamera).Text = "";
        UpdateButtons();
    }

    private void ShowDrafts(bool locked)
    {
        PendingMicrophoneStatus.Text = _micDraft is not { } mic ? "" :
            !_connected ? mic.Name + " · 待刷新" :
            MissingMicrophone ? "所选麦克风暂不可用，请连接后刷新。" :
            $"{(StudyMicrophone.SelectedItem as NoiseDevice)?.Name} · {(locked ? "待口令确认" : "尚未保存")}";
        PendingCameraStatus.Text = _cameraDraft is not { } cam ? "" :
            !_connected || CameraReadError is not null ? cam.Name + " · 待刷新" :
            MissingCamera ? "所选摄像头暂不可用，请连接后刷新。" :
            $"{(StudyCamera.SelectedItem as StudyCameraDevice)?.Name} · 尚未保存";
        RestoreMicrophone.Content = _noise?.SelectedDeviceId is null ? "取消选择" : "沿用原麦克风";
        RestoreCamera.Content = _camera?.CameraId is null ? "暂不使用" : "沿用原摄像头";
        RestoreMicrophone.Visibility = _micDraft is not null && _microphoneAttempt is null && _connected
            ? Visibility.Visible : Visibility.Collapsed;
        RestoreCamera.Visibility = _cameraDraft is not null && _cameraAttempt is null && _connected && _camera is { Error: null }
            ? Visibility.Visible : Visibility.Collapsed;
        RestoreMicrophone.IsEnabled = RestoreCamera.IsEnabled = !_busy && _connected;
    }

    private void RestoreClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { IsEnabled: true, IsVisible: true }) return;
        bool camera = sender == RestoreCamera;
        var choice = camera ? StudyCamera : StudyMicrophone;
        choice.SelectedValue = camera ? _camera?.CameraId ?? "" : _noise?.SelectedDeviceId;
        if (!choice.Focus()) DeviceRefresh.Focus();
    }

    // Read once before the wizard hides this picker and cancels its live status.
    internal string CheckedDeviceNames()
    {
        var mic = _microphones.First(d => d.Id == _noise?.SelectedDeviceId);
        string camera = CameraReadError ?? (_camera?.CameraId is not { } id ? "未使用摄像头" :
            _camera.CameraAvailable == true ? CameraChoiceName(id) : "已选摄像头待确认");
        return $"{mic.Name} · {camera}";
    }
}
