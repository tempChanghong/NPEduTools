using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using NPEduTools.App;

internal static partial class Program
{
    private static void RunQuickShapeSaveChecks(bool visible = false)
    {
        string pipe = "NPEduTools.Test.quick-shape." + Guid.NewGuid().ToString("N");
        string path = Path.Combine(_output, pipe + ".placement.json");
        const string fullPlacement = """{"LeftSide":true,"RelativeY":0.67,"Display":null,"Compact":false,"ManuallyHidden":false}""";
        File.WriteAllText(path, fullPlacement);
        QuickAccessWindow MakeRail() => new(pipe, () => { }, () => { }, () => { }, () => { }, _ => { },
            () => { }, () => { }, canRestoreHiddenSidebar: true, placementPath: path);
        var rail = MakeRail();
        try
        {
            void ClickRail(string name) => ((Button)rail.FindName(name)).RaiseEvent(
                new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            FrameworkElement Control(string name) => (FrameworkElement)rail.FindName(name);
            void OpenPanel()
            {
                if (visible) rail.OpenPanel();
                else
                {
                    // Exercise the real layout and shape handlers without creating a desktop HWND.
                    typeof(QuickAccessWindow).GetField("_expanded", WorkspaceFlags)!.SetValue(rail, true);
                    typeof(QuickAccessWindow).GetMethod("RefreshCompact", WorkspaceFlags)!.Invoke(rail, []);
                    Control("PanelSurface").Visibility = Visibility.Visible;
                }
            }
            void OpenLayout()
            {
                OpenPanel();
                ClickRail("LayoutButton");
                Assert(Control("LayoutOptions").Visibility == Visibility.Visible, "side rail layout did not open");
            }
            void Capture(string name)
            {
                if (!visible) return;
                rail.UpdateLayout();
                Snapshot(rail, name);
            }
            void AssertShape(bool compact, bool panelOpen = false)
            {
                Assert(Control("RailTools").Visibility == (compact && !panelOpen ? Visibility.Collapsed : Visibility.Visible) &&
                    Control("RailFold").Visibility == (compact ? Visibility.Collapsed : Visibility.Visible) &&
                    Equals(((Button)Control("LayoutShape")).Content, compact ? "常驻完整栏" : "缩成把手"),
                    "rail buttons and shape action did not agree with the saved shape");
            }
            void AssertPlacement(bool compact)
            {
                using var document = JsonDocument.Parse(File.ReadAllText(path));
                var placement = document.RootElement;
                Assert(placement.GetProperty("Compact").GetBoolean() == compact &&
                    placement.GetProperty("LeftSide").GetBoolean() &&
                    placement.GetProperty("RelativeY").GetDouble() == .67 &&
                    placement.GetProperty("Display").ValueKind == JsonValueKind.Null &&
                    !placement.GetProperty("ManuallyHidden").GetBoolean(),
                    "shape change modified unrelated sidebar placement or did not persist");
            }
            void AssertInlineError(string reason) =>
                Assert(Control("LayoutOptions").Visibility == Visibility.Visible &&
                    rail.FindName("LayoutShapeError") is TextBlock { Visibility: Visibility.Visible } error &&
                    error.Text.Contains("侧边栏样式未保存，仍使用原样式"), reason);

            OpenLayout();
            using (File.Open(path + ".tmp", FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                ClickRail("LayoutShape");
                AssertShape(compact: false);
                AssertInlineError("an occupied temporary file closed the layout or hid the shape save error");
                Assert(File.ReadAllText(path) == fullPlacement, "a failed fold changed the saved full rail");
                Capture("quick-shape-layout-write-failed.png");
            }
            Checks.Add("A locked temporary file keeps the full rail, leaves Layout open and reports the error by the shape button.");

            ClickRail("LayoutShape");
            AssertShape(compact: true);
            AssertPlacement(compact: true);
            Assert(Control("LayoutOptions").Visibility == Visibility.Collapsed, "successful fold did not dismiss the layout");
            Capture("quick-shape-compact-saved.png");
            rail.Shutdown();
            rail = MakeRail();
            AssertShape(compact: true);
            Checks.Add("Retry after unlocking saves the compact shape. A new rail reads that shape with the same side and anchor.");

            OpenLayout();
            string previous = File.ReadAllText(path);
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                ClickRail("LayoutShape");
                AssertShape(compact: true, panelOpen: true);
                AssertInlineError("the blocked compact-to-full change was not reported");
                Assert(File.ReadAllText(path) == previous, "failed unfolding replaced the saved compact rail");
            }
            ClickRail("LayoutShape");
            AssertShape(compact: false);
            AssertPlacement(compact: false);
            Checks.Add("A locked destination keeps the compact shape, then a fresh click restores the full shape after unlocking.");

            previous = File.ReadAllText(path);
            OpenPanel();
            if (visible) ClickRail("RailShortcuts");
            else typeof(QuickAccessWindow).GetMethod("SelectShortcutPage", WorkspaceFlags)!.Invoke(rail, [true]);
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Assert(Control("RailFold").Visibility == Visibility.Visible && (!visible || Control("RailFold").IsVisible),
                    "the expanded shortcuts panel did not expose the direct fold button");
                ClickRail("RailFold");
                AssertShape(compact: false);
                Assert(Control("PanelSurface").Visibility == Visibility.Visible &&
                    Control("ShortcutsPage").Visibility == Visibility.Visible &&
                    Control("MoveHint").Visibility == Visibility.Collapsed &&
                    Control("SidebarHeaderError") is TextBlock { Visibility: Visibility.Visible } header &&
                    header.Text.Contains("侧边栏样式未保存，仍使用原样式") && File.ReadAllText(path) == previous,
                    "expanded fold failure did not keep the current page and report beneath its header");
                if (visible)
                {
                    rail.UpdateLayout();
                    var feedback = Control("SidebarHeaderError");
                    var feedbackBounds = RelativeBounds(feedback, rail);
                    var shortcutsBounds = RelativeBounds(Control("ShortcutsPage"), rail);
                    Assert(feedback.IsVisible && feedbackBounds.Height > 0 && feedbackBounds.Bottom <= shortcutsBounds.Top,
                        "shape save feedback overlapped the visible shortcuts viewport");
                }
                Capture("quick-shape-expanded-write-failed.png");
            }
            rail.Collapse();
            Checks.Add("Expanded fold failure reports in the panel header while preserving the selected tab and original shape.");

            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                ClickRail("RailFold");
                AssertShape(compact: false);
                Assert(Control("MoveHint").Visibility == Visibility.Visible &&
                    ((TextBlock)Control("MoveHintTitle")).Text == "侧边栏样式未保存" &&
                    File.ReadAllText(path) == previous, "the rail fold button falsely indicated success or hid the failure");
                Capture("quick-shape-direct-write-failed.png");
            }
            ClickRail("RailFold");
            AssertShape(compact: true);
            AssertPlacement(compact: true);
            Assert(Control("MoveHint").Visibility == Visibility.Collapsed, "successful retry left the old failure hint visible");
            Checks.Add("The rail's direct fold reports failure beside the rail and clears that message on a successful retry.");

            if (visible)
            {
                OpenLayout();
                rail.UpdateLayout();
                var hide = (Button)Control("HideSidebarLayout");
                Assert(hide.IsVisible && hide.IsEnabled && !Control("HideUnavailable").IsVisible,
                    "layout did not offer Hide when the entry can be restored");
                using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    ClickRail("HideSidebarLayout");
                    rail.UpdateLayout();
                    Assert(rail.IsVisible && !rail.ManuallyHidden && Control("HideSidebarLayoutError").IsVisible,
                        "a failed Hide must keep the rail accessible and report the issue on the layout page");
                    Capture("quick-hide-write-failed.png");
                }
                ClickRail("HideSidebarLayout");
                Assert(!rail.IsVisible && rail.ManuallyHidden && rail.SetManuallyHidden(false),
                    "an unlocked retry failed to hide the rail or could not be reversed");
                AssertShape(compact: true);
                AssertPlacement(compact: true);
                Checks.Add("Layout reports a failed Hide in place. Retrying and restoring preserve the compact placement.");
            }

            previous = File.ReadAllText(path);
            var origin = typeof(QuickAccessWindow).GetField("_moveOrigin", WorkspaceFlags)!;
            origin.SetValue(rail, typeof(QuickAccessWindow).GetField("_placement", WorkspaceFlags)!.GetValue(rail));
            try { rail.SetCompact(false); }
            finally { origin.SetValue(rail, null); }
            rail.SetAutoHidden(true);
            rail.SetCompact(false);
            AssertShape(compact: true);
            Assert(!rail.IsVisible && Control("MoveHint").Visibility == Visibility.Collapsed &&
                File.ReadAllText(path) == previous, "a concurrent move or avoidance allowed a stale shape change");
            Checks.Add("Shape changes during an existing drag or automatic avoidance do not write placement or reopen the rail.");
        }
        finally
        {
            rail.Shutdown();
            File.Delete(path + ".tmp");
            File.Delete(path);
        }
    }
}
