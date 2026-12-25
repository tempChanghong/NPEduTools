using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using NPEduTools.App;

internal static partial class Program
{
    private sealed class ButtonStateProbe : Button
    {
        public void Press(bool value) => IsPressed = value;
        public bool RingVisible => ((Border)Template.FindName("FocusRing", this)).IsVisible;
    }

    private static void RunButtonStateChecks()
    {
        var body = new StackPanel { Margin = new Thickness(16) };
        var window = new Window { Width = 380, SizeToContent = SizeToContent.Height, Content = body };
        var device = new StudyDevicePicker();
        ButtonStateProbe Add(string key, string label, bool selected = false)
        {
            var action = new ButtonStateProbe
            {
                Style = (Style)(key == "DeviceAction" ? device.FindResource(key) : window.FindResource(key)),
                Content = label, Tag = selected ? "active" : null, Margin = new Thickness(0, 3, 0, 3)
            };
            body.Children.Add(action);
            return action;
        }
        var nav = Add("TeacherNavigation", "录课", true);
        var segment = Add("TeacherSegment", "自动安排", true);
        var day = Add("TeacherTab", "今天", true);
        var primary = Add("TeacherPrimary", "跳过下一节");
        var secondary = Add("TeacherButton", "停止并保存");
        var save = Add("DeviceAction", "保存麦克风");
        var link = Add("TeacherLink", "录制设置");
        Exercise(window, owner =>
        {
            owner.UpdateLayout();
            Assert(nav.Background == nav.FindResource("TeacherNavSelectedBrush") &&
                segment.Background == segment.FindResource("TeacherSegmentSurfaceBrush") &&
                primary.Background == primary.FindResource("TeacherAccentBrush") &&
                secondary.Background == secondary.FindResource("TeacherActionBrush"),
                "location, segment, primary and secondary actions lost their distinct roles");

            secondary.Focus();
            secondary.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                { RoutedEvent = Mouse.PreviewMouseDownEvent, Handled = true });
            Assert(secondary.IsKeyboardFocused && !secondary.RingVisible, "mouse focus left a ring or cleared focus");
            void KeyDown(Key key) => secondary.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,
                PresentationSource.FromVisual(owner)!, Environment.TickCount, key)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent, Handled = true });
            KeyDown(Key.LeftShift);
            Assert(!secondary.RingVisible, "modifier alone revealed the ring");
            KeyDown(Key.Tab);
            Assert(secondary.RingVisible, "keyboard navigation failed to restore the ring");
            var finger = new FixtureTouch(423, owner, new Point(10, 10));
            try
            {
                primary.RaiseEvent(new TouchEventArgs(finger, Environment.TickCount)
                    { RoutedEvent = UIElement.PreviewTouchDownEvent, Handled = true });
                primary.Focus();
                Assert(primary.IsKeyboardFocused && !primary.RingVisible, "touch showed a persistent focus ring");
                secondary.Focus();
                primary.Focus();
                Assert(primary.RingVisible && !secondary.RingVisible, "restored focus did not get its own visible ring");
            }
            finally { finger.Stop(); }
            Checks.Add("Mouse, touch, keyboard, modifier keys and restored focus use one focus outline without changing focus ownership.");

            try
            {
                foreach (bool contrast in new[] { false, true })
                {
                    App.SetTeacherContrast(Application.Current.Resources, contrast);
                    owner.UpdateLayout();
                    foreach (var button in new[] { nav, segment, day, primary, secondary, save, link })
                    {
                        var normal = button.Background;
                        button.Press(true);
                        Assert(button.Background != normal &&
                            button.Background == button.FindResource(button == primary || button == save
                                ? "TeacherAccentPressedBrush" : "TeacherActionPressedBrush"),
                            $"{button.Content}: pressing did not change the button surface");
                        button.Press(false);
                        button.IsEnabled = false;
                        Assert(button.Background == button.FindResource("TeacherPageBrush") &&
                            button.Foreground == button.FindResource("TeacherDisabledBrush"),
                            $"{button.Content}: selected or pressed style masked disabled state");
                        button.IsEnabled = true;
                        Assert(button.Background == normal, $"{button.Content}: original state was not restored");
                    }
                    if (contrast)
                    {
                        Assert(((SolidColorBrush)segment.Background).Color == SystemColors.WindowColor &&
                            ((SolidColorBrush)segment.Foreground).Color == SystemColors.WindowTextColor &&
                            ((SolidColorBrush)segment.BorderBrush).Color == SystemColors.HighlightColor,
                            "selected segment lost its system outline or copied the solid primary");
                        save.Press(true);
                        Assert(((SolidColorBrush)save.Background).Color == SystemColors.WindowTextColor &&
                            ((SolidColorBrush)save.Foreground).Color == SystemColors.WindowColor,
                            "pressed primary must use a contrasting system pair");
                        save.Press(false);
                    }
                    Snapshot(owner, contrast ? "button-roles-system.png" : "button-roles.png");
                }
            }
            finally { App.SetTeacherContrast(Application.Current.Resources, false); }
            Checks.Add("Selected navigation, segments, dates, primary, secondary, device save and link feedback follow normal and system colors.");
            owner.Close();
        });
    }
}
