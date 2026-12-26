using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

internal static partial class Program
{
    private static void RunInputControlChecks()
    {
        CheckHomeContrast();
        CheckFieldContrast();
        // Real application resources and native WPF controls; no App startup,
        // device enumeration, production configuration or sensor acquisition.
        var date = new DatePicker { Width = 290, Margin = new Thickness(0, 8, 0, 8) };
        var until = new DatePicker { Width = 290, Margin = new Thickness(0, 0, 0, 20) };
        var password = new PasswordBox { Width = 290, MaxLength = 128 };
        var body = new StackPanel { Margin = new Thickness(30), HorizontalAlignment = HorizontalAlignment.Left };
        body.Children.Add(new TextBlock { Text = "生效日期 / 结束日期（留空不限）", Foreground = Brushes.Teal });
        body.Children.Add(date); body.Children.Add(until);
        body.Children.Add(new TextBlock { Text = "本机管理口令", Margin = new Thickness(0, 0, 0, 8) });
        body.Children.Add(password);
        var window = new Window { Title = "输入控件隔离验证", Width = 430, Height = 340, Content = body,
            FontFamily = new FontFamily("Microsoft YaHei UI"), Background = Brushes.White };
        Exercise(window, owner =>
        {
            date.ApplyTemplate(); password.ApplyTemplate(); owner.UpdateLayout();
            var editor = (DatePickerTextBox)date.Template.FindName("PART_TextBox", date);
            editor.ApplyTemplate();
            var watermark = (ContentControl)editor.Template.FindName("PART_Watermark", editor);
            Assert(date.ActualHeight <= 46 && editor.MinHeight == 0, "date editor inherited oversized TextBox chrome");
            Assert(watermark.Visibility == Visibility.Visible, "empty date lost its watermark");
            Assert(((Border)date.Template.FindName("InputSurface", date)).CornerRadius.TopLeft == 8 &&
                   ((Border)password.Template.FindName("InputSurface", password)).CornerRadius.TopLeft == 8, "input chrome not applied");
            int changes = 0; date.SelectedDateChanged += (_, _) => changes++;
            editor.Focus(); editor.Text = new DateTime(2026, 10, 12).ToString("d");
            editor.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(owner), 0, Key.Return)
                { RoutedEvent = Keyboard.KeyDownEvent });
            owner.UpdateLayout();
            Assert(date.SelectedDate == new DateTime(2026, 10, 12) && changes > 0, "typed date/Enter no longer commits");
            Assert(watermark.Visibility == Visibility.Collapsed, "watermark covers a selected date");
            var pickerButton = (Button)date.Template.FindName("PART_Button", date);
            Assert(pickerButton.ActualWidth >= 44 && pickerButton.ActualHeight >= 44 &&
                ((Border)date.Template.FindName("InputSurface", date)).BorderThickness.Left == 2 &&
                date.FocusVisualStyle is null && editor.FocusVisualStyle is null, "calendar target or focus ring missing");
            pickerButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            PumpUntil(() => date.IsDropDownOpen, "calendar button no longer opens the popup");
            var popup = (Popup)date.Template.FindName("PART_Popup", date);
            Assert(popup.IsOpen && popup.Child is not null, "native Calendar is missing");
            Snapshot(owner, "input-controls-calendar.png");
            var calendar = popup.Child as Calendar ?? Descendants<Calendar>(popup.Child!).Single();
            CheckCalendarNavigation(calendar);
            calendar.SelectedDate = new DateTime(2026, 10, 14);
            owner.UpdateLayout();
            Assert(date.SelectedDate == new DateTime(2026, 10, 14), "calendar selection no longer updates date");
            date.IsDropDownOpen = false;
            editor.Text = "";
            editor.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(owner), 0, Key.Return)
                { RoutedEvent = Keyboard.KeyDownEvent });
            owner.UpdateLayout();
            Assert(date.SelectedDate is null, "cleared date/Enter no longer commits null");
            Assert(date.Text.Length == 0 && watermark.Visibility == Visibility.Visible, "clearing the date lost the unlimited/empty state");
            password.Password = "fixture-only"; password.Focus(); owner.UpdateLayout();
            Assert(password.Password == "fixture-only" && password.PasswordChar == '●', "password value or native masking changed");
            Snapshot(owner, "input-controls-empty-password.png");
            date.SelectedDate = new DateTime(2026, 10, 12); until.SelectedDate = new DateTime(2026, 10, 30);
            Assert(password.FocusVisualStyle is null && ((Border)password.Template.FindName("InputSurface", password)).BorderThickness.Left == 2,
                "masked input has no keyboard focus ring");
            password.Clear(); owner.UpdateLayout();
            Assert(password.Password.Length == 0, "password clear no longer works");
            Snapshot(owner, "input-controls-dates.png");
            Checks.Add("Real WPF styles: compact dates, empty watermark, typed Enter commit, native calendar selection, clear to null; rounded password keeps masked content/focus/clear; no devices");
            var combo = new ComboBox { Width = 290, ItemsSource = new[] { "课堂模式", "考试模式" }, SelectedIndex = 0 };
            body.Children.Add(combo);
            owner.Height = 420;
            owner.UpdateLayout();
            var check = new CheckBox { Content = "未选中", Style = (Style)owner.FindResource("RecordingCheck") };
            body.Children.Add(check);
            owner.Height = 480;
            owner.UpdateLayout();
            var box = (Border)check.Template.FindName("Box", check);
            var surface = (Border)combo.Template.FindName("Surface", combo);
            static double Luminance(Brush brush)
            {
                var color = ((SolidColorBrush)brush).Color;
                return .2126 * color.ScR + .7152 * color.ScG + .0722 * color.ScB;
            }
            foreach (var border in new[] { box, surface })
            {
                double line = Luminance(border.BorderBrush);
                foreach (var fill in new[] { border.Background, (Brush)owner.FindResource("TeacherHoverBrush") })
                {
                    double background = Luminance(fill);
                    Assert((Math.Max(line, background) + .05) / (Math.Min(line, background) + .05) >= 3,
                        "default choice boundary blends into its surface");
                }
            }
            Checks.Add("Rendered empty checkbox and closed combo borders meet 3:1 against their surface and the pale hover fill.");
            combo.Focus();
            combo.IsDropDownOpen = true;
            PumpUntil(() => combo.ItemContainerGenerator.ContainerFromIndex(0) is ComboBoxItem { IsVisible: true }, "choice menu did not open");
            var item = (ComboBoxItem)combo.ItemContainerGenerator.ContainerFromIndex(0);
            Assert(combo.ActualHeight >= 44 && item.ActualHeight >= 44 && combo.FocusVisualStyle is null &&
                ((Border)combo.Template.FindName("Surface", combo)).BorderThickness.Left == 2, "choice menu lost its focus or touch target");
            combo.IsDropDownOpen = false;
            Assert(combo.SelectedIndex == 0, "opening the menu changed the selection");
            Checks.Add("Date button and drop-down rows have 44 DIP targets, password, date and menu render one keyboard focus ring");
            owner.Close();
        });
        CheckSharedControls();
    }

    private static void CheckCalendarNavigation(Calendar calendar)
    {
        calendar.UpdateLayout();
        var panel = Descendants<CalendarItem>(calendar).Single();
        var start = calendar.DisplayDate;
        void Navigate(string name)
        {
            var button = (Button)panel.Template.FindName(name, panel);
            Assert(button.IsVisible && button.ActualHeight >= 44, "calendar navigation target missing: " + name);
            button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            calendar.UpdateLayout();
        }
        Navigate("PART_NextButton");
        Assert(calendar.DisplayDate.Month == start.AddMonths(1).Month, "calendar did not advance");
        Navigate("PART_PreviousButton");
        Navigate("PART_HeaderButton");
        Assert(calendar.DisplayMode == CalendarMode.Year && Descendants<CalendarButton>(panel).Count(b => b.IsVisible) == 12,
            "calendar month choices missing");
        Navigate("PART_HeaderButton");
        Assert(calendar.DisplayMode == CalendarMode.Decade && Descendants<CalendarButton>(panel).Any(b => b.IsVisible),
            "calendar year choices missing");
        calendar.DisplayMode = CalendarMode.Month;
        calendar.DisplayDate = start;
        calendar.UpdateLayout();
        Assert(Descendants<CalendarDayButton>(panel).Count(b => b.IsVisible && b.ActualWidth >= 44 && b.ActualHeight >= 44) == 42,
            "month view lost a touch target");
        Checks.Add("Date popup advances and returns, shows month/year choices and restores all 42 day targets.");
    }

    private static void CheckSharedControls()
    {
        var start = new DateTime(2026, 10, 12);
        var calendar = new Calendar { DisplayDate = start, SelectedDate = start, VerticalAlignment = VerticalAlignment.Top };
        calendar.SetResourceReference(FrameworkElement.StyleProperty, "TeacherCalendar");
        calendar.BlackoutDates.Add(new CalendarDateRange(start.AddDays(2)));
        var content = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(20) };
        content.Children.Add(calendar);
        var body = new StackPanel { Width = 310, Margin = new Thickness(20, 0, 0, 0) };
        content.Children.Add(body);
        var list = new ListBox { SelectionMode = SelectionMode.Multiple, Height = 150,
            ItemsSource = new[] { "语文", "数学", "英语", "物理", "化学", "体育", "地理", "政治", "美术", "历史", "音乐", "生物" } };
        var check = new CheckBox { Content = "使用默认排除名单", IsChecked = true };
        var password = new RadioButton { Content = "使用本班管理口令", IsChecked = true };
        var usb = new RadioButton { Content = "使用教师 U 盘" };
        var progress = new ProgressBar { Minimum = -100, Maximum = 0, Value = -35, Height = 7, Margin = new Thickness(0, 10, 0, 14) };
        var busy = new ProgressBar { IsIndeterminate = true, Height = 6 };
        foreach (var control in new Control[] { list, check, password, usb, progress, busy }) body.Children.Add(control);
        var window = new Window { Content = content, Width = 716, Height = 403, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, UseLayoutRounding = true };
        window.SetResourceReference(Control.BackgroundProperty, "TeacherPageBrush");
        window.SetResourceReference(Control.FontFamilyProperty, "TeacherFont");
        Exercise(window, owner =>
        {
            list.SelectedItems.Add("语文");
            list.SelectedItems.Add("英语");
            owner.UpdateLayout();
            var row = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(0);
            var scroll = (ScrollViewer)list.Template.FindName("PART_ScrollViewer", list);
            var bar = Descendants<ScrollBar>(scroll).Single(b => b.IsVisible && b.Orientation == Orientation.Vertical);
            Assert(scroll.CanContentScroll && scroll.ScrollableHeight > 0 && bar.Template.FindName("Handle", bar) is Thumb &&
                   row.ActualHeight >= 44 && row.Template.FindName("SelectedMark", row) is FrameworkElement { IsVisible: true },
                "multi-select lost custom scroll thumb, selected mark, logical scrolling or touch height");
            row.Focus();
            Assert(row.IsKeyboardFocusWithin && ((Border)row.Template.FindName("Row", row)).BorderBrush != Brushes.Transparent,
                "list focus missing");
            Assert(check.Template.FindName("Mark", check) is FrameworkElement { IsVisible: true } && check.ActualHeight >= 44,
                "implicit checkbox is missing the rounded template");
            usb.IsChecked = true;
            Assert(password.IsChecked == false && usb.Template.FindName("Mark", usb) is FrameworkElement { IsVisible: true },
                "dynamic radio buttons lost mutual exclusion or selection indicator");
            var fill = (Border)progress.Template.FindName("PART_Indicator", progress);
            Assert(Math.Abs(fill.ActualWidth - progress.ActualWidth * .65) < 1 &&
                   busy.Template.FindName("Busy", busy) is FrameworkElement { IsVisible: true },
                "progress with negative minimum or indeterminate state lost its indicator");
            Assert(Descendants<CalendarDayButton>(calendar).Single(b => b.IsBlackedOut).ContentTemplate != null,
                "blackout date lost its strike-through");
            Snapshot(owner, "shared-controls.png");
            Checks.Add("Calendar blackout, dynamic radios, implicit checkbox, determinate and indeterminate progress, multi-select and focus.");
            check.Focus();
            list.ScrollIntoView("生物");
            owner.UpdateLayout();
            PumpUntil(() => scroll.VerticalOffset > 0, "ScrollIntoView did not advance the list");
            Assert(list.SelectedItems.Count == 2, "scrolling changed selection");
            list.ScrollIntoView("语文");
            owner.UpdateLayout();
            PumpUntil(() => scroll.VerticalOffset == 0, "list did not return to the first row");
            var contrast = new ResourceDictionary { Source = new Uri("/NPEduTools.App;component/Resources/TeacherControls.HighContrast.xaml", UriKind.Relative) };
            owner.Resources.MergedDictionaries.Add(contrast);
            owner.UpdateLayout();
            var selected = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(0);
            Assert(((SolidColorBrush)selected.Foreground).Color == SystemColors.HighlightTextColor &&
                   ((SolidColorBrush)check.FindResource("TeacherAccentBrush")).Color == SystemColors.HighlightColor,
                "contrast overlay did not reach selection and checkbox resources");
            Assert(((SolidColorBrush)progress.Background).Color == SystemColors.WindowColor &&
                   ((SolidColorBrush)fill.Background).Color == SystemColors.WindowTextColor,
                "system-color track must remain distinct from progress");
            Snapshot(owner, "shared-controls-system-colors.png");
            owner.Resources.MergedDictionaries.Remove(contrast);
            var tip = new ToolTip { PlacementTarget = check, Content = string.Concat(Enumerable.Repeat("打开日历，选择日期。", 8)), IsOpen = true };
            PumpUntil(() => tip.IsVisible, "tooltip did not open");
            tip.UpdateLayout();
            Assert(tip.Template.FindName("TipSurface", tip) is Border, "tooltip fell back to the system template");
            Assert(tip.ActualWidth <= 361 && tip.ActualHeight > 50, $"long tooltip did not wrap ({tip.ActualWidth} x {tip.ActualHeight})");
            tip.IsOpen = false;
            Checks.Add("Selection survives scrolling, system-color resource swap and tooltip template verified.");
            owner.Close();
        });
    }
}
