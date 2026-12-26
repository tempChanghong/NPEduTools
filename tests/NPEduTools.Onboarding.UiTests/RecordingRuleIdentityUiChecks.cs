using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using NPEduTools.App;
using NPEduTools.Core;

internal static partial class Program
{
    private static void CheckWeeklyRuleIdentity(AutoRecordingWindow window, string path)
    {
        var store = new RecordingPlanBookStore(path);
        var original = store.Read().Recurring;
        var list = window.RuleList;
        var name = window.RuleName;
        var confirm = window.ConfirmRuleDelete;
        window.Width = 840;
        window.Height = 580;
        window.AutoSections.SelectedIndex = 1;
        void Settle()
        {
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
            window.UpdateLayout();
        }
        void Tap(Button button)
        {
            Assert(button.IsEnabled && button.IsVisible, $"unavailable {button.Name}");
            Press(button);
            Settle();
        }
        void Select(int index)
        {
            list.SelectedIndex = index;
            Settle();
        }
        void Caption(DependencyObject row, string title, string detail)
        {
            string[] texts = Descendants<TextBlock>(row).Where(t => t.IsVisible).Select(t => t.Text).ToArray();
            Assert(texts.Contains(title) && texts.Any(t => t.Contains(detail)),
                $"expected {title} / {detail}, rendered {string.Join(" | ", texts)}");
        }
        void CheckMenu()
        {
            list.IsDropDownOpen = true;
            Settle();
            for (int i = 0; i < 4; i++)
            {
                var item = list.ItemContainerGenerator.ContainerFromIndex(i);
                Caption(item, i < 2 ? original[i].Name : i == 2 ? "高一晚自习" : "高二晚自习",
                    i < 2 ? $"第 {i + 1} 条" : "未保存");
            }
            var popup = (Popup)list.Template.FindName("PART_Popup", list);
            var pane = popup.Child;
            var size = pane.RenderSize;
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(size.Width), (int)Math.Ceiling(size.Height),
                96, 96, PixelFormats.Pbgra32);
            bitmap.Render(pane);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var output = File.Create(Path.Combine(_output, "weekly-choice-menu.png"))) encoder.Save(output);
            list.IsDropDownOpen = false;
            Settle();
        }
        Select(1);
        Caption(list, original[1].Name, "第 2 条");
        Tap(window.DeleteRule);
        Assert(confirm.IsVisible && window.RuleDeleteTitle.Text.Contains("第 2 条") &&
            Equals(confirm.Target, original[1].Id), "duplicate disabled rule had no identifiable confirmation");
        Tap(window.CancelRuleDelete);
        Tap(window.NewRule);
        Tap(window.NewRule);
        var saved = store.Read().Recurring;
        Assert(saved.Length == 4 && saved.Select(r => r.Id).Distinct().Count() == 4 &&
            saved[2] is { Name: "新规则 1", Enabled: false } && saved[3] is { Name: "新规则 2", Enabled: false },
            "successive new rules shared a name, ID or were enabled");
        var bytes = File.ReadAllBytes(path);
        Select(2);
        var selected = list.SelectedItem;
        name.Focus();
        name.Text = "高一";
        name.CaretIndex = name.Text.Length;
        name.SelectedText = "晚自习";
        Settle();
        Assert(ReferenceEquals(selected, list.SelectedItem) && name.IsKeyboardFocused, "typing rebuilt the list or moved focus");
        Caption(list, "高一晚自习", "未保存");
        Select(3);
        name.Text = "高二晚自习";
        Settle();
        Caption(list, "高二晚自习", "未保存");
        CheckMenu();
        Assert(bytes.SequenceEqual(File.ReadAllBytes(path)), "displaying drafts changed saved rules");
        Checks.Add("Weekly identity: distinct disabled defaults, old names preserved, live editor selection and four rendered menu rows");

        Tap(window.DeleteRule);
        Assert(window.RuleDeleteTitle.Text.Contains(saved[3].Name) && window.RuleDeleteDetail.Text.Contains("高二晚自习") &&
            Equals(confirm.Target, saved[3].Id) && window.CancelRuleDelete.IsKeyboardFocused,
            "delete review did not distinguish persisted and pending names");
        Snapshot(window, "weekly-draft-delete.png");
        Tap(window.CancelRuleDelete);
        Assert(name.Text == "高二晚自习" && confirm.Target is null && window.DeleteRule.IsKeyboardFocused, "cancel discarded draft or target");
        Tap(window.DeleteRule);
        var finger = new FixtureTouch(257, window, new Point(8, 8));
        try
        {
            confirm.RaiseEvent(new TouchEventArgs(finger, Environment.TickCount) { RoutedEvent = UIElement.PreviewTouchDownEvent });
            Assert(confirm.IsPressed, "confirm touch did not start");
            Select(2);
            Assert(!confirm.IsPressed && !confirm.IsVisible && confirm.Target is null, "switch did not cancel the pending deletion");
            Press(confirm);
            Tap(window.DeleteRule);
            confirm.RaiseEvent(new TouchEventArgs(finger, Environment.TickCount) { RoutedEvent = UIElement.PreviewTouchUpEvent });
        }
        finally { finger.Stop(); }
        Assert(bytes.SequenceEqual(File.ReadAllBytes(path)) && Equals(confirm.Target, saved[2].Id),
            "a stale confirmation deleted the new target");
        name.Text = "高二晚自习";
        Settle();
        Press(confirm);
        Assert(confirm.Target is null && bytes.SequenceEqual(File.ReadAllBytes(path)), "renaming did not invalidate the confirmation");
        Caption(list, "高二晚自习", "第 3 条");
        Tap(window.DeleteRule);
        Assert(window.RuleDeleteTitle.Text.Contains("第 3 条") && window.RuleDeleteTitle.Text.Contains(saved[2].Name) &&
            window.RuleDeleteDetail.Text.Contains("高二晚自习"), "duplicate drafts had different list and confirmation identities");
        Tap(window.CancelRuleDelete);
        Select(3);
        Caption(list, "高二晚自习", "第 4 条");
        Select(2);
        Tap(window.RestoreRule);
        Caption(list, saved[2].Name, "已停用");
        Select(3);
        Caption(list, "高二晚自习", "未保存");
        Assert(name.Text == "高二晚自习" && bytes.SequenceEqual(File.ReadAllBytes(path)), "restore affected another draft");
        Checks.Add("Weekly identity: both names in confirmation, cancel, edit, stale touch across targets, duplicate drafts and isolated restore");

        name.Text = saved[2].Name;
        Select(2);
        Caption(list, saved[2].Name, "第 3 条");
        Tap(window.DeleteRule);
        Assert(confirm.IsVisible && Equals(confirm.Target, saved[2].Id), "a clean rule sharing another draft's name was deleted immediately");
        Tap(window.CancelRuleDelete);
        Select(3);
        name.Text = new string('课', 80);
        Settle();
        Caption(list, name.Text, "未保存");
        var status = Descendants<TextBlock>(list).Single(t => t.IsVisible && t.Text == "未保存");
        Assert(status.ActualWidth >= status.FontSize * 2.9 &&
            status.TranslatePoint(new Point(status.ActualWidth, 0), list).X < list.ActualWidth,
            "long draft pushed the unsaved indicator outside the selector");
        name.Text = "  Morning  ";
        Select(2);
        name.Text = "morning";
        Settle();
        Caption(list, "morning", "第 3 条");
        name.Text = saved[2].Name;
        Settle();
        Assert(!window.RestoreRule.IsVisible, "typing the saved name did not clear the draft");
        Select(3);
        Caption(list, "Morning", "未保存");
        Assert(name.Text == "  Morning  " && bytes.SequenceEqual(File.ReadAllBytes(path)), "display normalization changed input or disk");
        Checks.Add("Weekly identity: saved/draft collisions, long names, case and whitespace, live return to the saved name");

        name.Text = " ";
        Select(2);
        name.Text = "";
        Settle();
        Caption(list, "未命名规则", "第 3 条");
        Select(3);
        Caption(list, "未命名规则", "第 4 条");
        name.Text = "高二晚自习";
        Select(2);
        name.Text = "新规则 3";
        Tap(window.NewRule);
        Assert(store.Read().Recurring[4] is { Name: "新规则 4", Enabled: false }, "new name collided with an unsaved draft");
        Select(3);
        Tap(window.DeleteRule);
        confirm.Focus();
        KeyPress(confirm, Key.Enter);
        Settle();
        var remaining = store.Read().Recurring;
        Assert(remaining.Length == 4 && remaining.All(r => r.Id != saved[3].Id) &&
            remaining.Take(3).Select(r => (r.Id, r.Name, r.Enabled)).SequenceEqual(saved.Take(3).Select(r => (r.Id, r.Name, r.Enabled))),
            "confirmation changed a different ID, historical name or enabled state");
        Select(2);
        Assert(name.Text == "新规则 3" && window.RestoreRule.IsVisible, "deleting another rule lost the parked draft");
        Tap(window.ApplyRules);
        Caption(list, "新规则 3", "已停用");
        Assert(store.Read().Recurring[2].Id == saved[2].Id && !window.RestoreRule.IsVisible, "saving changed the retained rule identity");
        Checks.Add("Weekly identity: blank drafts, reserved draft names, keyboard confirmation deletes only the target, surviving ID and draft save");
    }
}
