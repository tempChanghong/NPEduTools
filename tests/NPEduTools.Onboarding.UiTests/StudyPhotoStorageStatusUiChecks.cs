using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using NPEduTools.App;
using NPEduTools.Contracts;

internal static partial class Program
{
    private static void RunStudyPhotoStorageStatusChecks()
    {
        var clock = new StudyUiClock();
        var surface = new StudySurface(() => Task.CompletedTask, () => { }, muted: true, time: clock);
        var owner = new Window { Content = surface, Width = 840, Height = 600, WindowStartupLocation = WindowStartupLocation.CenterScreen };
        Exercise(owner, window =>
        {
            try
            {
                var text = (TextBlock)surface.FindName("PhotoStorageStatus");
                var camera = (Border)surface.FindName("CameraIndicator");
                surface.Apply(StudyFixture(seconds: 50), null);
                surface.ApplyPhotos(new StudyPhotoState("Ready", "PHOTO_QUEUE_REVIEW", 1));
                Assert(text.IsVisible && text.Text == "有照片待核对" && AutomationProperties.GetName(camera).Contains("待上传 1 张") &&
                    !AutomationProperties.GetName(camera).Contains("待上传 3 张"), "review files were hidden or counted as upload-ready");
                var summary = (TextBlock)surface.FindName("PhotoSummary");
                window.UpdateLayout();
                Assert(summary.IsVisible && summary.Text.Contains("不连续录像") && summary.Text.Contains("待上传 1 张") &&
                    summary.ActualWidth < 620, "photo policy or pending count hidden on the board");
                Checks.Add("A partial queue stays ready and shows photo review separately from healthy uploads without identity or file details");
                Snapshot(window, "photo-queue-review-840-600.png");
                surface.ApplyPhotos(new StudyPhotoState("Faulted", "PHOTO_JOURNAL_UNAVAILABLE", 0));
                Assert(text.IsVisible && text.Text.Contains("冷却记录暂不可用") && AutomationProperties.GetName(camera).Contains("重试"),
                    "a temporarily unavailable cooldown lacked a specific recovery hint");
                surface.ApplyPhotos(new StudyPhotoState("Faulted", "PHOTO_JOURNAL_DAMAGED", 0));
                Assert(text.IsVisible && text.Text.Contains("已暂停拍照") && !AutomationProperties.GetName(camera).Contains("重试"),
                    "a damaged cooldown was presented as a transient retry");
                Checks.Add("The board distinguishes transient cooldown access from a damaged cooldown that blocks capture");
                surface.ApplyPhotos(new StudyPhotoState("Capturing", null, 0));
                Assert(summary.Text == "正在处理照片", "camera status did not distinguish capture from policy");
                surface.ApplyPhotos(null);
                Assert(summary.Text == "摄像头状态待确认", "visible camera status was stale");
                Assert(!text.IsVisible && AutomationProperties.GetName(camera) == "摄像头状态待确认",
                    "a missing or superseded photo status left the previous review hint visible");
                Checks.Add("Unknown photo status clears the previous review and cooldown feedback");
            }
            finally { surface.Stop(); window.Close(); }
        });
    }
}
