using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using NPEduTools.App;

internal static partial class Program
{
    private static void RunShortcutKeyboardChecks()
    {
        string pipe = "NPEduTools.Test.shortcut-keyboard." + Guid.NewGuid().ToString("N");
        string path = ShortcutCatalog.PathFor(pipe);
        var catalog = new ShortcutCatalog(path);
        var first = new ShortcutEntry(Guid.NewGuid(), "教学平台", "url", "https://example.com/lesson");
        var second = new ShortcutEntry(Guid.NewGuid(), "当天课件", "file", @"C:\教学资料\隔离用课件.pptx");
        catalog.Save([first, second]);
        var main = IsolatedMainWindow(pipe);
        try
        {
            typeof(MainWindow).GetMethod("InitializeShortcuts", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(main, null);
            main.Show();
            Click(main, "ShortcutNav");
            PumpUntil(() => main.IsActive, "shortcut keyboard owner could not get foreground");
            var list = (ListBox)main.FindName("ShortcutList");
            var editor = (ShortcutEditorView)main.FindName("ShortcutEditor");
            main.UpdateLayout();
            Assert(Descendants<ShortcutIcon>(list).Count() == 2, "shortcut management did not use the shared icon");
            Snapshot(main, "shortcut-list.png");
            nint hwnd = new WindowInteropHelper(main).Handle;
            list.SelectedItem = first;
            main.UpdateLayout();
            var row = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(first);
            Assert(row.Focus(), "a shortcut row could not enter the keyboard tab order");
            Assert(row.MoveFocus(new TraversalRequest(FocusNavigationDirection.Down)) && list.IsKeyboardFocusWithin,
                "the keyboard could not move between shortcut rows");
            list.SelectedItem = first;

            void Edit()
            {
                Click(main, "EditShortcutButton");
                PumpUntil(() => editor.IsVisible && editor.IsKeyboardFocusWithin, "the inline editor did not receive focus");
                Assert(Window.GetWindow(editor) == main && (PresentationSource.FromVisual(editor) as HwndSource)?.Handle == hwnd,
                    "shortcut editing opened another native window");
            }

            void Focused(Guid id)
            {
                main.UpdateLayout();
                Assert(list.SelectedItem is ShortcutEntry selected && selected.Id == id &&
                    list.ItemContainerGenerator.ContainerFromItem(selected) is ListBoxItem { IsKeyboardFocusWithin: true },
                    "selection or keyboard focus did not return to the expected shortcut");
            }

            Edit();
            Snapshot(main, "teacher-shortcut-editor.png");
            Click(main, "ShortcutCancel", true);
            Focused(first.Id);
            Assert(catalog.Read()[0] == first, "closing the editor changed the saved shortcut");
            Edit();
            ((TextBox)editor.FindName("NameBox")).Text = "教学平台 · 常用资源";
            Click(main, "ShortcutSave", true);
            Focused(first.Id);
            Assert(catalog.Read()[0].Name == "教学平台 · 常用资源", "editor save did not persist");
            Click(main, "MoveShortcutDown");
            Focused(first.Id);
            Assert(catalog.Read().Last().Id == first.Id, "reordering did not persist the selected shortcut");
            Click(main, "RemoveShortcutButton");
            Focused(second.Id);
            Click(main, "UndoShortcutDelete");
            Focused(first.Id);
            Assert(catalog.Read().Select(item => item.Id).SequenceEqual([second.Id, first.Id]), "undo did not restore the original order");
            Snapshot(main, "teacher-shortcut-list.png");
            Checks.Add("Shortcut manager keyboard focus: same-HWND edit cancel/save, native row navigation, reorder, deletion neighbour and restored row; isolated local catalog");

            var math = new ShortcutEntry(Guid.NewGuid(), "随堂练习", "file", @"C:\课程\数学\函数练习.pdf");
            var physics = math with { Id = Guid.NewGuid(), Target = @"C:\课程\物理\力学练习.pdf" };
            ShortcutEntry[] entries = [
                new(Guid.NewGuid(), "课堂白板", "app", @"C:\教学软件\Whiteboard.exe"),
                new(Guid.NewGuid(), "本周课表", "file", @"C:\班级资料\课程表.xlsx"),
                new(Guid.NewGuid(), "班级主页", "url", "https://class.example/"),
                math, second with { Name = "实验演示", Target = @"C:\课程\物理\平抛运动.pptx" }, physics,
                new(Guid.NewGuid(), "听力练习", "file", @"C:\课程\英语\Unit 3.mp3"),
                first
            ];
            catalog.Save(entries);
            Click(main, "ReloadShortcutsButton");
            main.UpdateLayout();
            Snapshot(main, "shortcut-library.png");
            Click(main, "HomeNav");
            main.UpdateLayout();
            var homePage = (ScrollViewer)main.FindName("HomePage");
            homePage.ScrollToEnd();
            main.UpdateLayout();
            Assert(Descendants<ShortcutIcon>((ItemsControl)main.FindName("HomeShortcutItems")).Count() == 6,
                "home lost its six shared shortcut icons");
            Snapshot(main, "home-shortcuts.png");
            Click(main, "ShortcutNav");
            main.UpdateLayout();
            try
            {
                App.SetTeacherContrast(Application.Current.Resources, true);
                main.UpdateLayout();
                var firstRow = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(0);
                var tile = Descendants<Border>(firstRow).Single(b => b.Name == "TypeTile");
                var glyph = Descendants<TextBlock>(firstRow).Single(t => t.Name == "TypeGlyph");
                Assert(((SolidColorBrush)tile.Background).Color == SystemColors.WindowColor &&
                    ((SolidColorBrush)glyph.Foreground).Color == SystemColors.WindowTextColor,
                    "shortcut icon ignored system colors");
            }
            finally { App.SetTeacherContrast(Application.Current.Resources, false); }
            var search = (TextBox)main.FindName("ShortcutSearch");
            var home = (ItemsControl)main.FindName("HomeShortcutItems");
            void SearchKey(Key key) => search.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,
                PresentationSource.FromVisual(search)!, Environment.TickCount, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            search.Focus();
            search.Text = "  WHITEBOARD  ";
            Assert(list.Items.Count == 1 && Equals(list.Items[0], entries[0]), "case-insensitive target search failed");
            search.Text = "网址";
            Assert(list.Items.Count == 2 && home.Items.Cast<ShortcutEntry>().SequenceEqual(entries.Take(6)),
                "type search changed the home page");
            search.Text = "随堂";
            main.UpdateLayout();
            Assert(list.Items.Cast<ShortcutEntry>().SequenceEqual([math, physics]), "same-name matches were lost or reordered");
            Snapshot(main, "shortcut-search.png");
            SearchKey(Key.Down);
            Focused(math.Id);
            Assert(!Button(main, "MoveShortcutUp").IsEnabled && !Button(main, "MoveShortcutDown").IsEnabled,
                "filtered list allowed reordering with a partial index");
            Click(main, "RemoveShortcutButton");
            Focused(physics.Id);
            Assert(catalog.Read().SequenceEqual(entries.Where(entry => entry.Id != math.Id)), "filtered removal changed unrelated shortcuts");
            Click(main, "UndoShortcutDelete");
            Focused(math.Id);
            Assert(catalog.Read().SequenceEqual(entries), "filtered undo changed full order");

            main.Width = 840; main.Height = 600;
            main.UpdateLayout();
            Reachable(main, Button(main, "EditShortcutButton"));
            Reachable(main, Button(main, "ClearShortcutSearch"));
            Snapshot(main, "shortcut-compact.png");
            search.Focus();
            search.Text = "没有对应项";
            main.UpdateLayout();
            Assert(list.Items.Count == 0 && ((FrameworkElement)main.FindName("ShortcutEmpty")).IsVisible &&
                !Button(main, "EditShortcutButton").IsEnabled, "unmatched search retained a hidden edit target");
            Snapshot(main, "shortcut-no-results.png");
            SearchKey(Key.Escape);
            Assert(search.Text == "" && list.Items.Count == entries.Length, "Escape failed to reset the search");
            search.Text = "物理";
            Click(main, "ClearShortcutSearch");
            Assert(list.Items.Count == entries.Length && search.IsKeyboardFocused, "clearing lost search focus");

            main.Width = 1040; main.Height = 760;
            main.UpdateLayout();
            search.Text = "随堂";
            list.SelectedItem = math;
            Edit();
            var draft = (TextBox)editor.FindName("NameBox");
            draft.Text = "数学 · 函数练习";
            Assert(((ContentControl)editor.FindName("DraftPreview")).Content is ShortcutEntry preview &&
                preview.Name == draft.Text && preview.Id == math.Id && catalog.Read().SequenceEqual(entries),
                "preview committed a draft or showed a different shortcut");
            Snapshot(main, "shortcut-split-preview.png");
            Click(main, "ShortcutSave", true);
            Focused(math.Id);
            Assert(search.Text == "" && list.Items.Count == entries.Length && catalog.Read()[3].Name == draft.Text,
                "renaming a search result lost the saved item or focus");
            Checks.Add("Local search preserves home and catalog order, supports Down/Escape, safely removes and restores a filtered match, and reveals a renamed draft only after save");
        }
        finally
        {
            main.Close();
            if (File.Exists(path)) File.Delete(path);
        }
    }
}
