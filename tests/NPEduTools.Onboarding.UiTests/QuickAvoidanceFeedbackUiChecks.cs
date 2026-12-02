using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using NPEduTools.App;
using NPEduTools.Contracts;

internal static partial class Program
{
    private static void RunQuickAvoidanceFeedbackChecks()
    {
        const BindingFlags members = BindingFlags.Instance | BindingFlags.NonPublic;
        string pipe = "NPEduTools.Test.quick-avoidance." + Guid.NewGuid().ToString("N");
        var main = IsolatedMainWindow(pipe);
        var quick = new QuickAccessWindow(pipe, () => { }, () => { }, () => { }, main.RestoreWindow, _ => { },
            () => { }, () => { }, canRestoreHiddenSidebar: true,
            placementPath: Path.Combine(_output, "avoidance-fixture-placement.json"));
        var quickField = typeof(MainWindow).GetField("_quick", members)!;
        quickField.SetValue(main, quick);
        var projectorTime = typeof(MainWindow).GetField("_quickProjectionAt", members)!;
        var refreshAvoidance = typeof(MainWindow).GetMethod("UpdateQuickPresentationVisibility", members)!;
        try
        {
            main.Show();
            main.Activate();
            nint hwnd = new WindowInteropHelper(main).Handle;
            Assert(hwnd != 0, "missing native main window");
            var opening = Button(main, "WorkspaceOpenQuick");
            var home = (FrameworkElement)main.FindName("HomePage");
            var settings = (FrameworkElement)main.FindName("SettingsPage");
            var classroom = (FrameworkElement)main.FindName("ClassroomModeWorkspaceHost");
            var page = (FrameworkElement)main.FindName("Pages");
            var feedback = (TextBlock)main.FindName("OpenQuickFeedbackText");
            var surface = (Border)main.FindName("OpenQuickFeedback");

            Click(main, "SettingsNav");
            PumpUntil(() => settings.IsVisible, "settings did not open in the main window");
            main.Width = Math.Min(main.Width, Math.Max(main.MinWidth, 720));
            main.Height = Math.Min(main.Height, Math.Max(main.MinHeight, 540));
            CheckBlocked(settings, "settings", viaKeyboard: true);
            Snapshot(main, "01-settings-avoidance.png");
            Checks.Add($"Settings keeps the current window and focus, and shows the reason above the page at {main.ActualWidth:F0}×{main.ActualHeight:F0} DIP, {VisualTreeHelper.GetDpi(main).PixelsPerInchX:F0} DPI.");

            Click(main, "ClassroomModeNav");
            PumpUntil(() => classroom.IsVisible, "classroom mode did not open in the main window");
            CheckBlocked(classroom, "classroom mode");
            Snapshot(main, "02-classroom-avoidance.png");
            Assert(AutomationProperties.GetLiveSetting(feedback) == AutomationLiveSetting.Polite,
                "the visible reason is not a polite live region");
            Checks.Add("Classroom mode shows the same active projection reason inside the original HWND.");

            var previewField = typeof(MainWindow).GetField("_notificationPreview", members)!;
            var studyField = typeof(MainWindow).GetField("_exitWarning", members)!;
            var preview = new SchoolNotificationWindow(SchoolNotification.Preview(SchoolNotificationPriority.Normal));
            var study = new StudyExitWarningWindow(main, new StudyExitState(Guid.NewGuid(), "Failed", null, 0, 30,
                "Skipped", "Ready"), () => Task.FromResult<StudyExitState?>(null))
            {
                ShowActivated = false, Topmost = false,
                Left = main.Left + main.ActualWidth - 240, Top = main.Top + main.ActualHeight - 110,
                Width = 240, Height = 110
            };
            try
            {
                projectorTime.SetValue(main, Stopwatch.GetTimestamp());
                studyField.SetValue(main, study);
                study.Show();
                refreshAvoidance.Invoke(main, null);
                Assert(surface.IsVisible && feedback.Text.Contains("自习", StringComparison.Ordinal) &&
                    Keyboard.FocusedElement == opening && classroom.IsVisible,
                    "visible study did not take priority over projection");
                previewField.SetValue(main, preview);
                refreshAvoidance.Invoke(main, null);
                Assert(surface.IsVisible && feedback.Text.Contains("学校通知", StringComparison.Ordinal) &&
                    Keyboard.FocusedElement == opening && classroom.IsVisible,
                    "an incoming school notice did not take priority over the visible study");
                Snapshot(main, "03-classroom-school-notice-avoidance.png");
            }
            finally
            {
                previewField.SetValue(main, null);
                studyField.SetValue(main, null);
                preview.Shutdown();
                study.Shutdown();
            }

            projectorTime.SetValue(main, null);
            refreshAvoidance.Invoke(main, null);
            PumpUntil(() => !surface.IsVisible && quick.CanShowEntry, "resolved avoidance did not clear the old reason");
            Click(main, "WorkspaceOpenQuick");
            PumpUntil(() => !main.IsVisible && quick.IsVisible && ((FrameworkElement)quick.FindName("PanelSurface")).IsVisible,
                "retry after avoidance did not open the desktop panel");
            main.RestoreWindow();
            PumpUntil(() => main.IsVisible && classroom.IsVisible, "return from the panel lost the original page");
            Assert(new WindowInteropHelper(main).Handle == hwnd && !surface.IsVisible,
                "return used a new HWND or retained stale avoidance feedback");
            Checks.Add("A live study surface takes priority over projection and a school notice takes priority over study. Once avoidance ends, the panel opens and returns to the original page.");

            void CheckBlocked(FrameworkElement workspace, string label, bool viaKeyboard = false)
            {
                projectorTime.SetValue(main, Stopwatch.GetTimestamp());
                refreshAvoidance.Invoke(main, null);
                opening.Focus();
                PumpUntil(() => Keyboard.FocusedElement == opening, $"could not focus the {label} shortcut entry");
                if (viaKeyboard)
                {
                    Assert(HasForeground(main), "keyboard input requires the fixture window in the foreground");
                    keybd_event(0x20, 0, 0, 0);
                    keybd_event(0x20, 0, 2, 0);
                    PumpUntil(() => surface.IsVisible, "a focused Space press did not show the avoidance reason");
                }
                else Click(main, "WorkspaceOpenQuick");
                main.UpdateLayout();
                Assert(main.IsVisible && workspace.IsVisible && !home.IsVisible && !quick.IsVisible &&
                    new WindowInteropHelper(main).Handle == hwnd && Keyboard.FocusedElement == opening,
                    $"an avoided attempt changed the {label} page, native window or keyboard focus");
                Assert(surface is { IsVisible: true } && feedback.Text.Contains("投屏", StringComparison.Ordinal),
                    $"the {label} workspace did not show why the panel stayed hidden");
                Rect notice = RelativeBounds(surface, main);
                Rect body = RelativeBounds(page, main);
                Assert(notice.Top >= 0 && notice.Left >= 0 && notice.Bottom <= body.Top &&
                    notice.Right <= main.ActualWidth && notice.Height > 0,
                    $"the {label} status was outside the visible window or covered page content");
            }
        }
        finally
        {
            quickField.SetValue(main, null);
            quick.Shutdown();
            main.Close();
        }
    }
}
