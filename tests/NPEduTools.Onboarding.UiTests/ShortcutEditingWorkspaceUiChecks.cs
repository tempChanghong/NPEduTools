using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Input;
using System.Windows.Threading;
using NPEduTools.App;

internal static partial class Program
{
    private static void RunShortcutRepairWorkspaceChecks()
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        string pipe = "NPEduTools.Test.shortcut-inline." + Guid.NewGuid().ToString("N");
        string catalogPath = ShortcutCatalog.PathFor(pipe);
        var catalog = new ShortcutCatalog(catalogPath);
        var first = new ShortcutEntry(Guid.NewGuid(), "课堂课件", "file", Path.Combine(_output, pipe + ".missing-a.pptx"));
        var second = new ShortcutEntry(Guid.NewGuid(), first.Name, "file", Path.Combine(_output, pipe + ".missing-b.pptx"));
        catalog.Save([first, second]);
        var main = IsolatedMainWindow(pipe);
        var rail = new QuickAccessWindow(pipe, () => { }, () => { }, () => { }, main.RestoreWindow, _ => { }, () => { }, () => { });
        typeof(MainWindow).GetField("_quick", flags)!.SetValue(main, rail);
        var previousContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(main.Dispatcher));
        try
        {
            typeof(MainWindow).GetMethod("InitializeShortcuts", flags)!.Invoke(main, null);
            main.Show();
            Click(main, "ShortcutNav");
            PumpUntil(() => main.IsActive, "shortcut workspace could not get foreground");
            nint hwnd = new WindowInteropHelper(main).Handle;
            var homeItems = (ItemsControl)main.FindName("HomeShortcutItems");
            var railItems = (ItemsControl)rail.FindName("ShortcutItems");
            var list = (ListBox)main.FindName("ShortcutList");
            var pane = (FrameworkElement)main.FindName("ShortcutListPane");
            var editor = (ShortcutEditorView)main.FindName("ShortcutEditor");
            var name = (TextBox)editor.FindName("NameBox");
            var target = (TextBox)editor.FindName("TargetBox");
            var error = (TextBlock)editor.FindName("ErrorText");
            var save = (Button)editor.FindName("SaveButton");
            var current = new[] { first, second };

            for (int i = 0; i < current.Length; i++)
            {
                var original = current[i];
                bool wide = i == 0;
                int width = wide ? 1040 : 840, height = wide ? FixtureWideHeight : 600;
                Resize(width, height);
                list.SelectedItem = current[1 - i];
                main.UpdateLayout();
                var failedRow = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(original);
                var open = (Button)Find(failedRow, original.OpenId);
                Assert(open.IsVisible && open.IsEnabled && Equals(open.DataContext, original), "the fixture did not find the exact visible shortcut row");
                open.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                var repair = Button(main, "RepairShortcutButton");
                PumpUntil(() => repair.IsVisible && repair.IsEnabled, "opening a missing fixture did not offer repair");
                Assert(Button(main, "RetryShortcutButton").IsVisible && Equals(repair.Content, "重新选择文件"),
                    "a missing file did not offer retry and reselect");
                Assert(Equals(list.SelectedItem, original), "the failed row did not match the active selection");
                main.UpdateLayout();
                Snapshot(main, $"shortcut-missing-{width}-{height}.png");
                list.SelectedItem = current[1 - i];
                Click(main, "RepairShortcutButton");
                PumpUntil(() => editor.IsVisible && target.IsKeyboardFocused, "repair did not focus the file location");
                Assert(Window.GetWindow(editor) == main && (PresentationSource.FromVisual(editor) as HwndSource)?.Handle == hwnd && pane.IsVisible == wide,
                    "repair did not share the main HWND or use the expected responsive layout");
                Assert(target.Text == original.Target && (list.SelectedItem as ShortcutEntry)?.Id == original.Id,
                    "repair used a previously selected or same-named shortcut instead of the failed one");
                var repaired = original with { Name = "已修正课件 " + (i + 1), Target = Path.Combine(_output, $"课堂资料-{i + 1}.txt") };
                File.WriteAllText(repaired.Target, "isolated shortcut fixture");
                name.Text = repaired.Name;
                target.Text = repaired.Target;
                if (wide)
                {
                    list.SelectedItem = current[1 - i];
                    Assert((list.SelectedItem as ShortcutEntry)?.Id == original.Id && target.Text == repaired.Target,
                        "selecting another row retargeted the active draft");
                }
                byte[] before = File.ReadAllBytes(catalogPath);
                using (File.Open(catalogPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    Click(main, "ShortcutSave", true);
                    Assert(editor.IsVisible && error.Text.Contains("未能保存") && name.Text == repaired.Name && target.Text == repaired.Target,
                        "a real atomic write failure dropped the draft or hid the inline error");
                    Assert(File.ReadAllBytes(catalogPath).SequenceEqual(before), "a rejected replacement changed the original catalog bytes");
                    VerifyPublished(current);
                    main.UpdateLayout();
                    Reachable(main, save);
                    Reachable(main, error);
                    CheckCaptionHitTargets(main, hwnd);
                    Snapshot(main, $"shortcut-edit-save-failed-{main.ActualWidth}-{height}.png");
                    string failure = error.Text;
                    target.Text = "还没填完";
                    Click(main, "ShortcutSave", true);
                    Assert(target.IsKeyboardFocused && editor.TargetError.IsVisible && error.Text == failure,
                        "field feedback replaced the write error or failed to focus the target");
                    editor.ApplyPickedFile(repaired.Target);
                    Assert(editor.TargetError.Text == "" && error.Text == failure && name.Text == repaired.Name,
                        "picking a replacement cleared the write error or changed the custom name");
                }

                Resize(wide ? 840 : 1040, wide ? 600 : FixtureWideHeight);
                Assert(name.Text == repaired.Name && target.Text == repaired.Target && pane.IsVisible != wide,
                    "resizing replaced the locked-file draft or used the wrong layout");
                Click(main, "HomeTab", true);
                Click(main, "ShortcutNav");
                PumpUntil(() => editor.IsVisible && name.IsKeyboardFocused, "returning to shortcuts lost the edit in progress");
                Assert(name.Text == repaired.Name && target.Text == repaired.Target, "leaving the page replaced the draft");
                Click(main, "ShortcutEditorBack", true);
                main.UpdateLayout();
                var keep = Button(main, "ShortcutKeep", true);
                var discard = Button(main, "ShortcutDiscard", true);
                Assert(keep.IsKeyboardFocused && !save.IsVisible && new WindowInteropHelper(main).Handle == hwnd &&
                    Window.GetWindow(keep) == main, "discard review did not default to keeping the draft in the same window");
                Reachable(main, keep);
                Reachable(main, discard);
                Snapshot(main, $"shortcut-review-{(int)main.Width}-{(int)main.Height}.png");
                if (wide) Click(main, "ShortcutKeep", true);
                else keep.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(keep)!,
                    Environment.TickCount, Key.Escape) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
                Assert(name.IsKeyboardFocused && save.IsVisible && target.Text == repaired.Target,
                    "declining to discard closed the editor or cleared the draft");
                Resize(width, height);
                Click(main, "ShortcutSave", true);
                current[i] = repaired;
                Assert(!editor.IsVisible && catalog.Read().SequenceEqual(current), "retry did not save the original entry once in place");
                VerifyPublished(current);
                Assert(list.SelectedItem is ShortcutEntry selected && selected.Id == original.Id &&
                    list.ItemContainerGenerator.ContainerFromItem(selected) is ListBoxItem { IsKeyboardFocusWithin: true },
                    "successful retry did not restore focus to the original shortcut");
                var row = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(repaired);
                var reopen = (Button)Find(row, repaired.OpenId);
                Assert(reopen.IsVisible && Equals(reopen.Content, "打开") && Equals(reopen.DataContext, repaired) &&
                    ((TextBlock)main.FindName("ShortcutMessage")).Text.Contains("打开") && !repair.IsVisible,
                    "save did not offer the updated file for an explicit open");
                Snapshot(main, $"shortcut-edit-saved-{width}-{height}.png");
            }

            var editShortcut = typeof(MainWindow).GetMethod("EditShortcut", flags)!;
            editShortcut.Invoke(main, [current[0], false]);
            editShortcut.Invoke(main, [current[1], false]);
            name.Text += " · 草稿";
            Assert(error.Text.Contains("另一项") && target.Text == current[0].Target,
                "typing dismissed the competing edit or switched the draft");
            var shortcuts = typeof(MainWindow).GetField("_shortcuts", flags)!;
            shortcuts.SetValue(main, current[1..]);
            Click(main, "ShortcutSave", true);
            target.Text = current[1].Target;
            Assert(error.Text.Contains("已不存在") && catalog.Read().SequenceEqual(current),
                "editing a removed item hid the conflict or changed the stored list");
            shortcuts.SetValue(main, current);
            Click(main, "ShortcutCancel", true);
            Click(main, "ShortcutDiscard", true);
            Checks.Add("A competing edit and a removed original keep their own message during edits without changing the catalog.");

            Click(main, "AddShortcut", true);
            Assert(editor.IsVisible && Window.GetWindow(editor) == main, "adding a shortcut did not use the same editor");
            var kind = editor.KindBox;
            int requests = 0;
            editor.SaveRequested += _ => requests++;
            const string lesson = @"C:\课堂资料\本周课件.pptx";
            target.Text = lesson;
            Assert(!editor.NameError.IsVisible && !editor.TargetError.IsVisible && !error.IsVisible,
                "new draft inherited a save error or reported input before save");
            Click(main, "ShortcutSave", true);
            Assert(name.IsKeyboardFocused && editor.NameError.IsVisible && !editor.TargetError.IsVisible,
                "first error did not focus the empty name or exposed an unreported target error");
            kind.SelectedIndex = 1;
            target.Text = "本周课件.pptx";
            Assert(editor.NameError.IsVisible, "changing the target cleared an unresolved name error");
            kind.SelectedIndex = 0;
            editor.ApplyPickedFile(@"C:\课堂资料\本周课件.exe");
            main.UpdateLayout();
            Assert(name.Text == "本周课件" && !editor.NameError.IsVisible &&
                (bool)Descendants<ShortcutIcon>(editor.DraftPreview).Single().GetValue(ShortcutIcon.TypeTileOnlyProperty),
                "file selection did not clear the auto-filled name error or enabled native icon reads");
            target.Text = lesson;
            Assert(!editor.TargetError.IsVisible, "target validation fired before an attempted save");
            Click(main, "ShortcutSave", true);
            Assert(target.IsKeyboardFocused && editor.TargetError.Text.Contains(".exe") && !editor.Hint.IsVisible,
                "wrong app extension did not focus the path and replace the hint");
            Snapshot(main, "shortcut-app-error.png");
            name.Text += " · 第一节";
            Assert(editor.TargetError.IsVisible, "renaming cleared an unresolved target error");
            name.Text = "本周课件";
            kind.SelectedIndex = 1;
            main.UpdateLayout();
            Assert(!editor.TargetError.IsVisible && editor.Hint.IsVisible && requests == 0 &&
                editor.DraftPreview.Content is ShortcutEntry { IconKind: "PPT" }, "app error outlived the switch to file");
            Snapshot(main, "shortcut-file-corrected.png");
            target.Text = "课件.pptx";
            Assert(!editor.TargetError.IsVisible, "new error appeared after correction without another save");
            Click(main, "ShortcutSave", true);
            target.Text = @"C:\课件\?.pptx";
            Assert(editor.TargetError.IsVisible && target.IsKeyboardFocused, "another malformed path cleared feedback");
            Checks.Add("Empty name, browsed name, type switch, unrelated edits and malformed paths recheck only reported fields. Draft icon lookups stay disabled.");
            name.Text = "未保存的快捷项";
            Click(main, "ShortcutCancel", true);
            target.Text = "changed target";
            ((Button)editor.FindName("DiscardButton")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Assert(save.IsVisible && editor.IsVisible, "editing did not invalidate the old discard action");
            Click(main, "ShortcutCancel", true);
            Click(main, "HomeTab", true);
            Click(main, "ShortcutNav");
            Assert(save.IsVisible && name.Text == "未保存的快捷项", "returning lost the draft or kept a stale discard review");
            Click(main, "ShortcutCancel", true);
            Click(main, "ShortcutDiscard", true);
            Assert(!editor.IsVisible && catalog.Read().SequenceEqual(current), "discard unexpectedly changed the saved shortcuts");
            VerifyPublished(current);
            Click(main, "AddShortcut", true);
            kind.SelectedIndex = 2;
            name.Text = "新增教学平台";
            target.Text = "example.com";
            Assert(!editor.TargetError.IsVisible, "discard leaked a target issue into the next draft");
            Click(main, "ShortcutSave", true);
            Assert(target.IsKeyboardFocused && editor.TargetError.Text.Contains("https://"), "missing URL scheme did not focus the URL");
            target.Text = "https://";
            Assert(editor.TargetError.IsVisible, "incomplete URL hid the reported issue");
            target.Text = "https://example.com/course";
            Assert(!editor.TargetError.IsVisible && requests == 0, "correcting the URL did not clear the error or submitted early");
            Snapshot(main, "shortcut-url-corrected.png");
            target.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(target)!,
                Environment.TickCount, Key.Enter) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            Assert(requests == 1, "Enter must submit the corrected URL exactly once");
            Checks.Add("A corrected URL clears feedback before one Enter submission. File lock feedback survives path correction and cancel still offers discard.");
            var added = catalog.Read();
            Assert(added.Length == 3 && added.Take(2).SequenceEqual(current) && added[2].Name == "新增教学平台", "add did not append a saved entry");
            VerifyPublished(added);
            CheckCaptionStateChanges(main, hwnd);
            Click(main, "CloseWindow", true);
            PumpUntil(() => !main.IsVisible, "the original close command did not act on the main window");
            Checks.Add("Wide and narrow same-HWND shortcut repair uses the failed item's ID; a real file lock preserves draft/list, retry updates disk, home and rail in original order");
            Checks.Add("Shortcut draft survives resize and leaving the page; cancel defaults to keeping the draft, add uses the same workspace, title-bar actions belong to the main HWND");

            void VerifyPublished(ShortcutEntry[] expected)
            {
                Assert(list.Items.Cast<ShortcutEntry>().SequenceEqual(expected) && homeItems.Items.Cast<ShortcutEntry>().SequenceEqual(expected) &&
                    railItems.Items.Cast<ShortcutEntry>().SequenceEqual(expected), "saved or unsaved changes were published inconsistently");
            }

            void Resize(double width, double height)
            {
                main.MinWidth = Math.Min(main.MinWidth, width);
                main.MinHeight = Math.Min(main.MinHeight, height);
                main.Width = width;
                main.Height = height;
                main.UpdateLayout();
                // The split follows the content width after the app's density transform.
                if (width == 840 && main.ShortcutPage.ActualWidth >= 840)
                {
                    main.MinWidth = 0;
                    main.Width -= Math.Ceiling(main.ShortcutPage.ActualWidth - 820);
                    main.UpdateLayout();
                }
            }
        }
        finally
        {
            if (main.IsVisible) main.Close();
            SynchronizationContext.SetSynchronizationContext(previousContext);
            File.Delete(catalogPath);
        }
    }

    private static void RunInlineShortcutBoundsCheck()
    {
        string pipe = "NPEduTools.Test.shortcut-bounds." + Guid.NewGuid().ToString("N");
        var main = IsolatedMainWindow(pipe);
        try
        {
            typeof(MainWindow).GetMethod("InitializeShortcuts", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(main, null);
            main.Show();
            Click(main, "ShortcutNav");
            main.Width = 840;
            main.Height = 600;
            main.UpdateLayout();
            Click(main, "AddShortcut", true);
            main.UpdateLayout();
            var editor = (ShortcutEditorView)main.FindName("ShortcutEditor");
            var scroll = (ScrollViewer)editor.FindName("EditorFormScroll");
            var save = (Button)editor.FindName("SaveButton");
            PumpUntil(() => save.IsVisible && save.ActualHeight > 0, "the inline editor footer did not reach the main window");
            Rect before = save.TransformToAncestor(main).TransformBounds(new Rect(save.RenderSize));
            editor.ShowError(string.Join("\n", Enumerable.Repeat("隔离测试：长错误消息", 80)));
            PumpUntil(() => scroll.ScrollableHeight > 0, "long validation text does not produce a reachable scroll viewport");
            scroll.ScrollToBottom();
            main.UpdateLayout();
            Rect after = save.TransformToAncestor(main).TransformBounds(new Rect(save.RenderSize));
            Assert(before == after && Window.GetWindow(editor) == main, "long validation text shifted the editor footer or created a new window");
            Reachable(main, save);
            Snapshot(main, "shortcut-long-error-scroll.png");
            Checks.Add("Inline shortcut editor scrolls long validation text and keeps the save footer fixed in the compact main window");
        }
        finally { main.Close(); }
    }
}
