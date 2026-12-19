using System.Windows;
using System.Windows.Controls;

namespace NPEduTools.App;

public partial class MainWindow
{
    private const string OpeningNotificationMessage = "正在打开学校通知，请稍候。";
    private SchoolNotificationWindow? _notificationPreview;

    private void ShowNotificationWindow(SchoolNotificationWindow window)
    {
        try
        {
            window.CapturePresentationTarget();
            UpdateQuickPresentationVisibility();
            HideStudyPresentations();
            window.Show();
        }
        catch
        {
            window.Shutdown();
            throw;
        }
    }

    private void NotificationPreviewExpanded(object sender, RoutedEventArgs e) => UpdateNotificationExample();
    private void NotificationPreviewPriorityChanged(object sender, SelectionChangedEventArgs e) => UpdateNotificationExample();

    private void UpdateNotificationExample()
    {
        if (NotificationPreviewButton is null || NotificationPreviewPriority is not ComboBox { SelectedItem: ComboBoxItem { Tag: string tag } } ||
            !Enum.TryParse<SchoolNotificationPriority>(tag, out var priority)) return;
        bool coversScreens = SchoolNotificationWindow.CoversScreens(priority);
        var style = SchoolNotificationStyle.For(priority);
        NotificationSample.DataContext = style;
        NotificationSampleTitle.Text = "预览 · " + style.Label;
        NotificationSampleBody.Text = SchoolNotification.Preview(priority).Body;
        NotificationPreviewButton.Content = coversScreens ? "在所有屏幕演示" : "演示通知窗口";
        NotificationPreviewHint.Text = coversScreens
            ? "演示会暂时遮住所有屏幕，收起自习展示和报告。"
            : "演示会弹出通知窗口，暂时收起自习展示和报告。";
    }

    private void NotificationPreviewClicked(object sender, RoutedEventArgs e)
    {
        if (_notificationOpening)
        {
            NotificationPreviewMessage.Text = OpeningNotificationMessage;
            return;
        }
        if (_lifetime.IsCancellationRequested) return;
        if (_schoolNotification is not null) { _schoolNotification.Activate(); return; }
        if (_notificationPreview is not null) { _notificationPreview.Activate(); return; }
        if (NotificationPreviewPriority.SelectedItem is not ComboBoxItem { Tag: string tag } ||
            !Enum.TryParse<SchoolNotificationPriority>(tag, out var priority)) return;
        IDisposable? reservation = null;
        try
        {
            reservation = NPEduTools.Core.RuntimeOperationFile.TryAcquire(false);
            if (reservation is null)
            { NotificationPreviewMessage.Text = "正在切换运行环境，请稍后再演示。"; return; }
            var preview = new SchoolNotificationWindow(SchoolNotification.Preview(priority));
            _notificationPreview = preview;
            var visibleReservation = reservation;
            preview.Closed += (_, _) =>
            {
                _notificationPreview = null;
                visibleReservation.Dispose();
                if (!_lifetime.IsCancellationRequested) UpdateQuickPresentationVisibility();
                Dispatcher.InvokeAsync(() =>
                {
                    if (!_lifetime.IsCancellationRequested && IsActive && NotificationPreviewButton.IsVisible && !NotificationPresentationActive)
                        NotificationPreviewButton.Focus();
                }, System.Windows.Threading.DispatcherPriority.Input);
            };
            NotificationPreviewMessage.Text = "";
            ShowNotificationWindow(preview);
            reservation = null;
        }
        catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException)
        { NotificationPreviewMessage.Text = "无法演示通知。请检查本机配置目录的访问权限。"; }
        finally { reservation?.Dispose(); }
    }
}
