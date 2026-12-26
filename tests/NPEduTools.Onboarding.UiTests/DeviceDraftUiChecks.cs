using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using NPEduTools.App;
using NPEduTools.Contracts;
using NPEduTools.Host;

internal static partial class Program
{
    private static void RunDeviceDraftUiChecks()
    {
        string folder = Path.Combine(_output, "device-drafts." + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string micPath = Path.Combine(folder, "noise-microphone.json"), cameraPath = Path.Combine(folder, "study-camera.json");
        File.WriteAllText(micPath, JsonSerializer.Serialize("old")); File.WriteAllText(cameraPath, JsonSerializer.Serialize("old"));
        string[] ids = ["old", "draft"];
        int captures = 0, saves = 0;
        var noise = new NoiseService(_ => { captures++; throw new InvalidOperationException("No hardware allowed"); },
            () => ids.Select(id => new NoiseDevice(id, id == "old" ? "讲台麦克风" : "后排麦克风")).ToArray(), directory: folder);
        var cameras = new StudyDeviceService(() => ids.Select(id => new StudyCameraDevice(id, id == "old" ? "讲台摄像头" : "后排摄像头")).ToArray(), folder);
        string pipe = "NPEduTools.Test.device-drafts." + Guid.NewGuid().ToString("N");
        using var stop = new CancellationTokenSource();
        var server = Task.Run(() => new PipeServer(pipe, new DeviceReader(), _ => { }, noise: noise, studyDevices: cameras).RunAsync(stop.Token));
        var picker = new StudyDevicePicker();
        picker.EnableWorkspace();
        picker.Bind(pipe);
        picker.SelectionSaved += (_, _) => saves++;
        var window = new Window { Content = picker, Width = 840, Height = 600, ShowActivated = false };
        try
        {
            Exercise(window, owner =>
            {
                void Refresh()
                {
                    var task = picker.RefreshAsync();
                    PumpUntil(() => task.IsCompleted, "draft refresh stalled");
                    task.GetAwaiter().GetResult();
                    owner.UpdateLayout();
                }
                Refresh();
                var mic = (ComboBox)picker.FindName("StudyMicrophone");
                var cam = (ComboBox)picker.FindName("StudyCamera");
                Button Action(string name) => (Button)picker.FindName(name);
                string Text(string name) => ((TextBlock)picker.FindName(name)).Text;
                mic.SelectedValue = cam.SelectedValue = "draft";
                ids = ["old", "identical-name"];
                Refresh();
                Assert(Equals(mic.SelectedValue, "draft") && Equals(cam.SelectedValue, "draft") &&
                    !Action("SaveMicrophone").IsEnabled && !Action("SaveCamera").IsEnabled &&
                    Text("PendingMicrophoneStatus").Contains("连接后刷新") && Text("PendingCameraStatus").Contains("连接后刷新") &&
                    Action("RestoreMicrophone").IsVisible && Action("RestoreCamera").IsVisible,
                    "a same-name device stole a missing selection or left it saveable");
                Snapshot(owner, "device-drafts-offline.png");
                ids = ["draft", "old"];
                Refresh();
                Assert(Equals(mic.SelectedValue, "draft") && Equals(cam.SelectedValue, "draft") &&
                    Action("SaveMicrophone").IsEnabled && Action("SaveCamera").IsEnabled &&
                    Text("PendingMicrophoneStatus").Contains("尚未保存") && Text("PendingCameraStatus").Contains("尚未保存"),
                    "returning devices did not resume as independent drafts");
                Snapshot(owner, "device-drafts-reconnected.png");
                ids = ["old"];
                Refresh();
                Action("RestoreMicrophone").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                Assert(Equals(mic.SelectedValue, "old") && mic.Items.Count == 1 && Equals(cam.SelectedValue, "draft") &&
                    !Action("RestoreMicrophone").IsVisible && Action("RestoreCamera").IsVisible, "restore crossed device lanes");
                Action("RestoreCamera").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                Assert(Equals(cam.SelectedValue, "old") && cam.Items.Count == 2 && !picker.HasDraft, "camera draft remained after restore");
                owner.Close();
            });
            Checks.Add("Two offline selections survive same-name replacements and replug by ID. Restore removes only that device's placeholder.");

            ids = ["old", "draft"];
            var history = new List<OnboardingState>();
            var wizard = PreparationWindow(pipe, new(Features: OnboardingFeatures.Noise, Step: "noise"), history.Add);
            Exercise(wizard, owner =>
            {
                var devices = (StudyDevicePicker)owner.FindName("StudyDevices");
                var mic = (ComboBox)devices.FindName("StudyMicrophone");
                var cam = (ComboBox)devices.FindName("StudyCamera");
                var error = (TextBlock)owner.FindName("ErrorText");
                var review = (ItemsControl)owner.FindName("ReviewItems");
                void Next()
                {
                    Click(owner, "NextButton");
                    PumpUntil(() => Button(owner, "NextButton").IsEnabled, "wizard readiness stalled");
                    owner.UpdateLayout();
                }
                void Restore(string name) => ((Button)devices.FindName(name)).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                PumpUntil(() => mic.IsEnabled && cam.IsEnabled && mic.Items.Count == 2, "wizard catalog failed");
                mic.SelectedValue = "draft";
                ids = ["old"];
                Next();
                Assert(!review.IsVisible && error.Text.Length > 0 && Equals(mic.SelectedValue, "draft") &&
                    !history.Any(s => s.Reviewed?.Contains("noise") == true), "missing microphone draft silently advanced setup");
                Snapshot(owner, "device-wizard-offline.png");
                ids = ["old", "draft"];
                ((Button)devices.FindName("DeviceRefresh")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                PumpUntil(() => ((Button)devices.FindName("SaveMicrophone")).IsEnabled, "reconnected microphone not saveable");
                Assert(error.Text.Length == 0 && Equals(mic.SelectedValue, "draft") && devices.HasDraft,
                    "reconnect left a stale error or discarded the draft");
                Restore("RestoreMicrophone");
                Assert(error.Text.Length == 0, "obsolete readiness error after restore");
                Next();
                Assert(review.IsVisible && history.Last().Reviewed?.Contains("noise") == true &&
                    FlowElements<TextBlock>(review).Any(t => t.Text.Contains("讲台麦克风") && t.Text.Contains("讲台摄像头") &&
                        t.Text.Contains("待实测") && !t.Text.Contains("待刷新")), "hidden picker lost checked device names");
                Snapshot(owner, "device-wizard-review.png");
                ids = ["old", "draft"];
                FlowElements<Button>(review).Single(b => Equals(b.Tag, "noise")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                PumpUntil(() => cam.IsEnabled && cam.Items.Count == 3, "wizard edit did not refresh devices");
                cam.SelectedValue = "draft";
                ids = ["old"];
                Next();
                Assert(!review.IsVisible && error.Text.Length > 0 && Equals(cam.SelectedValue, "draft"), "missing camera draft silently advanced setup");
                Click(owner, "SkipButton");
                owner.UpdateLayout();
                Assert(review.IsVisible && history.Last().Skipped?.Contains("noise") == true &&
                    !FlowElements<TextBlock>(review).Any(t => t.Text.Contains("讲台麦克风")), "skip reused a stale device review");
                owner.Close();
            });
            Assert(noise.Snapshot().SelectedDeviceId == "old" && cameras.Snapshot().CameraId == "old" && saves == 0 && captures == 0 &&
                JsonSerializer.Deserialize<string>(File.ReadAllText(micPath)) == "old" &&
                JsonSerializer.Deserialize<string>(File.ReadAllText(cameraPath)) == "old", "device review wrote preferences or captured audio");
            Checks.Add("Setup blocks missing microphone and camera edits, reviews checked names after restore, allows explicit skip without reusing names. No saves or capture.");
        }
        finally
        {
            picker.CancelPending(); window.Close(); stop.Cancel();
            try { server.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
            noise.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }
}
