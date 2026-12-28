using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;

namespace NPEduTools.App;

public partial class MainWindow
{
    private bool? _workspaceSidebarChoice;
    private bool _workspaceSidebarCompact;
    private double _workspaceTouchSize = 44;
    private int _workspaceOverflowCount;
    private Button? _workspaceOverflowFocus;
    private bool _navigationRevealPending;
    private readonly List<(Button Button, TextBlock Label, TextBlock Icon)> _workspaceNavigation = [];
    private Button[] _workspaceOverflowCandidates = [];

    private void InitializeWorkspaceSidebar()
    {
        // In the compact rail the specialist tools move first. The classroom essentials
        // and explicit background action stay reachable at every height.
        _workspaceOverflowCandidates = [AboutNav, ClassroomModeNav, ExamAwareNav, SecRandomNav];
        var activeTag = DependencyPropertyDescriptor.FromProperty(TagProperty, typeof(Button));
        // More mirrors the displaced selection. Only observe the actual destinations.
        var destinations = WorkspaceNavigationItems.Children.OfType<Button>()
            .Where(button => button != WorkspaceNavigationMore).ToArray();
        foreach (var button in destinations)
            activeTag.AddValueChanged(button, WorkspaceSelectionChanged);
        Closed += (_, _) =>
        {
            foreach (var button in destinations)
                activeTag.RemoveValueChanged(button, WorkspaceSelectionChanged);
        };
        Loaded += (_, _) =>
        {
            if (_workspaceNavigation.Count == 0)
            {
                foreach (var button in WorkspaceNavigationItems.Children.OfType<Button>()
                    .Concat(WorkspaceNavigationFooter.Children.OfType<Button>()))
                {
                    if (button.Content is StackPanel { Children.Count: 2 } content &&
                        content.Children[0] is TextBlock icon && content.Children[1] is TextBlock label)
                    {
                        string accessibleName = ReferenceEquals(button, WorkspaceOpenQuick) ? "打开屏边快捷面板" :
                            ReferenceEquals(button, ExitButton) ? "退出后台" : label.Text;
                        button.ToolTip ??= accessibleName;
                        AutomationProperties.SetName(button, accessibleName);
                        _workspaceNavigation.Add((button, label, icon));
                    }
                }
            }
            ApplyWorkspaceSidebar();
        };
        SizeChanged += (_, _) =>
        {
            if (WorkspaceOverflow.IsVisible) CloseOverflow(true);
            ApplyWorkspaceSidebar();
        };
        // A delayed focus request from a covered page must not capture Enter from the visible decision.
        Pages.PreviewGotKeyboardFocus += (_, e) =>
        {
            if (WorkspaceDecision.IsVisible || WorkspaceOverflow.IsVisible) e.Handled = true;
        };
        WorkspaceCaption.SizeChanged += (_, _) => FitWorkspaceCaption();
        ResumeCalibration.IsVisibleChanged += (_, _) => FitWorkspaceCaption();
        ResumeOnboarding.IsVisibleChanged += (_, _) => FitWorkspaceCaption();
        Deactivated += (_, _) => CloseOverflow(false);
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) DismissWorkspaceActions();
        };
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized) DismissWorkspaceActions();
        };
        WorkspaceNavigationScroll.SizeChanged += (_, e) =>
        {
            ApplyWorkspaceOverflow();
            if (e.HeightChanged) QueueNavigationReveal();
        };
        WorkspaceNavigationItems.SizeChanged += (_, e) =>
        {
            if (e.HeightChanged) QueueNavigationReveal();
        };
    }

    private void WorkspaceSelectionChanged(object? sender, EventArgs e)
    {
        if (sender is not Button destination) return;
        if (_workspaceOverflowCandidates.Contains(destination)) UpdateOverflowSelection();
        if (Equals(destination.Tag, "active")) QueueNavigationReveal();
    }

    private void QueueNavigationReveal()
    {
        // Page changes can briefly select Home. Resolve the final visible button after layout,
        // including More when it represents a compact destination. Never take content focus.
        if (_navigationRevealPending) return;
        _navigationRevealPending = true;
        Dispatcher.InvokeAsync(() =>
        {
            _navigationRevealPending = false;
            var scroll = WorkspaceNavigationScroll;
            if (!scroll.IsVisible || scroll.ViewportHeight <= 0 || scroll.ScrollableHeight <= 0) return;
            var selected = WorkspaceNavigationItems.Children.OfType<Button>()
                .FirstOrDefault(button => button.IsVisible && Equals(button.Tag, "active"));
            if (selected is null || selected.ActualHeight <= 0) return;

            double top = selected.TranslatePoint(new Point(), WorkspaceNavigationItems).Y;
            double bottom = top + selected.ActualHeight;
            double offset = scroll.VerticalOffset;
            if (top < offset) scroll.ScrollToVerticalOffset(top);
            else if (bottom > offset + scroll.ViewportHeight)
                scroll.ScrollToVerticalOffset(bottom - scroll.ViewportHeight);
        }, DispatcherPriority.Loaded);
    }

    private void FitWorkspaceCaption()
    {
        bool twoReturns = ResumeCalibration.IsVisible && ResumeOnboarding.IsVisible;
        CollapseToEdgeLabel.Visibility = twoReturns && WorkspaceCaption.ActualWidth < 700
            ? Visibility.Collapsed : Visibility.Visible;
    }

    private void FoldWorkspaceSidebarClicked(object sender, RoutedEventArgs e)
    { _workspaceSidebarChoice = WorkspaceNavColumn.Width.Value > 100; ApplyWorkspaceSidebar(); }

    private void SizeWorkspaceSidebar()
    {
        // Reclaim the side gutters before widening the icon column on very small displays.
        const double column = 64;
        double divider = WorkspaceSidebarSurface.BorderThickness.Right;
        double gutter = Math.Clamp(Math.Floor((column - divider - _workspaceTouchSize) / 2), 4, 6);
        WorkspaceNavColumn.Width = new GridLength(_workspaceSidebarCompact
            ? Math.Max(column, _workspaceTouchSize + 2 * gutter + divider) : 164);
        // Keep all destinations at 600 DIP without shrinking touch targets.
        bool tight = _workspaceSidebarCompact && ActualHeight < 650;
        WorkspaceSidebar.Margin = _workspaceSidebarCompact
            ? new Thickness(gutter, tight ? 2 : 8, gutter, tight ? 0 : 8) : new Thickness(10, 13, 10, 12);
        WorkspaceBrandLogo.Width = WorkspaceBrandLogo.Height = tight ? 16 : 24;
        WorkspaceNavigationFooter.Margin = new Thickness(0, tight ? 0 : 2, 0, 0);
        double inset = _workspaceSidebarCompact ? Math.Min(4, gutter) : 8;
        WorkspaceNavigationScroll.Padding = new Thickness(0, 0, inset, 0);
        WorkspaceNavigationScroll.Margin = tight ? new Thickness(0, 0, -inset, 0) :
            _workspaceSidebarCompact ? new Thickness(0, 6, -inset, 2) : new Thickness(0, 14, -inset, 6);
        WorkspaceNavDivider1.Margin = WorkspaceNavDivider2.Margin = tight ? new Thickness(8, 0, 8, 0) :
            _workspaceSidebarCompact ? new Thickness(8, 2, 8, 2) : new Thickness(10, 6, 10, 6);
        WorkspaceFooterDivider.Margin = tight ? new Thickness(8, 0, 8, 0) :
            _workspaceSidebarCompact ? new Thickness(8, 2, 8, 2) : new Thickness(9, 6, 9, 6);
    }

    private void ApplyWorkspaceSidebar()
    {
        bool compact = _workspaceSidebarChoice ?? ActualWidth < 900;
        if (compact != _workspaceSidebarCompact) QueueNavigationReveal();
        _workspaceSidebarCompact = compact;
        SizeWorkspaceSidebar();
        WorkspaceBrand.HorizontalAlignment = compact ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        WorkspaceBrand.Margin = compact ? new Thickness(0) : new Thickness(8, 0, 0, 0);
        WorkspaceCommonGroupLabel.Visibility = WorkspaceClassroomGroupLabel.Visibility = WorkspaceConfigurationGroupLabel.Visibility =
            compact ? Visibility.Collapsed : Visibility.Visible;
        string action = compact ? "展开左侧导航" : "折叠左侧导航";
        WorkspaceFoldNavigation.ToolTip = action;
        AutomationProperties.SetName(WorkspaceFoldNavigation, action);
        foreach (var (button, label, icon) in _workspaceNavigation)
        {
            label.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
            icon.Margin = compact ? new Thickness(0) : new Thickness(0, 0, 9, 0);
            button.Padding = compact ? new Thickness(0) : new Thickness(9, 6, 9, 6);
            button.Margin = compact ? new Thickness(0) : new Thickness(0, 0, 0, 2);
            button.HorizontalContentAlignment = compact ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        }
        foreach (var label in WorkspaceBrand.Children.OfType<TextBlock>()) label.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        ApplyWorkspaceOverflow();
    }

    private void ApplyWorkspaceOverflow()
    {
        if (_workspaceNavigation.Count == 0) return;

        int count = 0;
        double available = WorkspaceNavigationScroll.ActualHeight;
        bool needsScroll = false;
        if (_workspaceSidebarCompact && available > 0)
        {
            double required = WorkspaceNavigationItems.Children.OfType<Button>()
                .Where(button => !ReferenceEquals(button, WorkspaceNavigationMore)).Sum(SidebarHeight) +
                SidebarHeight(WorkspaceNavDivider1) + SidebarHeight(WorkspaceNavDivider2);
            if (required > available + 1)
            {
                required += SidebarHeight(WorkspaceNavigationMore);
                while (count < _workspaceOverflowCandidates.Length && required > available + 1)
                    required -= SidebarHeight(_workspaceOverflowCandidates[count++]);
                if (count == _workspaceOverflowCandidates.Length)
                    required -= SidebarHeight(WorkspaceNavDivider2);
                needsScroll = required > available + 1;
            }
        }

        // Only an undersized rail needs the overlay. It does not reserve width
        // beside the buttons when wheel, touch or keyboard scrolling is needed.
        WorkspaceNavigationScroll.VerticalScrollBarVisibility = _workspaceSidebarCompact
            ? needsScroll ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled
            : ScrollBarVisibility.Auto;
        if (!needsScroll && _workspaceSidebarCompact && WorkspaceNavigationScroll.VerticalOffset != 0)
            WorkspaceNavigationScroll.ScrollToTop();
        if (_workspaceOverflowCount == count) return;

        var focused = _workspaceOverflowCandidates.Take(count).FirstOrDefault(button => button.IsKeyboardFocusWithin);
        bool fromMore = WorkspaceNavigationMore.IsKeyboardFocusWithin;
        if (WorkspaceOverflow.IsVisible)
        {
            fromMore = true;
            CloseOverflow(false);
        }
        if (focused is not null) _workspaceOverflowFocus = focused;
        _workspaceOverflowCount = count;
        for (int index = 0; index < _workspaceOverflowCandidates.Length; index++)
            _workspaceOverflowCandidates[index].Visibility = index < count ? Visibility.Collapsed : Visibility.Visible;
        WorkspaceNavDivider2.Visibility = count == _workspaceOverflowCandidates.Length ? Visibility.Collapsed : Visibility.Visible;
        WorkspaceNavigationMore.Visibility = count == 0 ? Visibility.Collapsed : Visibility.Visible;
        UpdateOverflowSelection();
        if (focused is not null) WorkspaceNavigationMore.Focus();
        else if (fromMore && _workspaceOverflowFocus is { IsVisible: true } original)
        {
            _workspaceOverflowFocus = null;
            original.Focus();
        }
        else if (fromMore && count > 0) WorkspaceNavigationMore.Focus();
        else if (fromMore)
            (_workspaceOverflowCandidates.FirstOrDefault(button => Equals(button.Tag, "active")) ?? ClassroomModeNav).Focus();
        if (count == 0) _workspaceOverflowFocus = null;
    }

    private static double SidebarHeight(FrameworkElement element) =>
        (double.IsNaN(element.Height) ? element.MinHeight : element.Height) + element.Margin.Top + element.Margin.Bottom;

    private void UpdateOverflowSelection()
    {
        var current = _workspaceNavigation.Find(item => Equals(item.Button.Tag, "active") &&
            _workspaceOverflowCandidates.Take(_workspaceOverflowCount).Contains(item.Button)).Label?.Text;
        WorkspaceNavigationMore.Tag = current is null ? null : "active";
        string label = current is null ? "更多导航" : $"更多导航 · 当前：{current}";
        WorkspaceNavigationMore.ToolTip = label;
        AutomationProperties.SetName(WorkspaceNavigationMore, label);
    }

    private void WorkspaceNavigationMoreClicked(object sender, RoutedEventArgs e)
    {
        if (_workspaceOverflowCount == 0) return;
        if (WorkspaceOverflow.IsVisible) { CloseOverflow(true); return; }
        CloseDecision(false);
        var displaced = _workspaceOverflowCandidates.Take(_workspaceOverflowCount);
        Button? selected = null;
        foreach (var (button, label, icon) in _workspaceNavigation)
        {
            if (!displaced.Contains(button)) continue;
            bool current = Equals(button.Tag, "active");
            var row = new DockPanel();
            row.Children.Add(new TextBlock { Text = icon.Text, Style = (Style)FindResource("SidebarGlyph"), Margin = new Thickness(0, 0, 12, 0) });
            if (current)
            {
                var check = new TextBlock { Text = "\uE73E", FontFamily = icon.FontFamily, VerticalAlignment = VerticalAlignment.Center };
                DockPanel.SetDock(check, Dock.Right);
                row.Children.Add(check);
            }
            row.Children.Add(new TextBlock { Text = label.Text, VerticalAlignment = VerticalAlignment.Center });
            var item = new Button
            {
                Content = row, Style = (Style)FindResource("SidebarNavigation"), Tag = button.Tag,
                HorizontalContentAlignment = HorizontalAlignment.Stretch, MinHeight = 55,
                Margin = new Thickness(0, 2, 0, 0), Padding = new Thickness(14, 4, 12, 4)
            };
            item.SetBinding(IsEnabledProperty, new Binding(nameof(IsEnabled)) { Source = button });
            AutomationProperties.SetName(item, current ? $"{label.Text}（当前页面）" : label.Text);
            AutomationProperties.SetAutomationId(item, AutomationProperties.GetAutomationId(button) + "Overflow");
            item.Click += (_, _) =>
            {
                if (!WorkspaceOverflow.IsVisible || !button.IsEnabled) return;
                _workspaceOverflowFocus = button;
                CloseOverflow(true);
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
            };
            OverflowDestinations.Children.Add(item);
            if (current && button.IsEnabled) selected = item;
        }
        WorkspaceOverflow.Visibility = Visibility.Visible;
        OverflowSurface.Margin = new Thickness(8, 6, 0, 6);
        WorkspaceOverflow.UpdateLayout();
        double bottom = WorkspaceOverflow.ActualHeight - WorkspaceNavigationMore.TranslatePoint(
            new Point(0, WorkspaceNavigationMore.ActualHeight), WorkspaceOverflow).Y;
        double space = WorkspaceOverflow.ActualHeight - OverflowSurface.ActualHeight - 6;
        OverflowSurface.Margin = new Thickness(8, 6, 0, Math.Clamp(bottom, 6, Math.Max(6, space)));
        AutomationProperties.SetItemStatus(WorkspaceNavigationMore, "已展开");
        WorkspaceOverflow.UpdateLayout();
        (selected ?? OverflowDestinations.Children.OfType<Button>().FirstOrDefault(b => b.IsEnabled) ?? CloseWorkspaceOverflow).Focus();
    }

    private void OverflowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { e.Handled = true; CloseOverflow(true); }
        else if (e.Key is Key.Home or Key.End)
        {
            e.Handled = true;
            var items = OverflowDestinations.Children.OfType<Button>().Where(item => item.IsEnabled);
            (e.Key == Key.Home ? items.FirstOrDefault() : items.LastOrDefault())?.Focus();
        }
    }

    private void DismissOverflowClicked(object sender, RoutedEventArgs e) => CloseOverflow(true);
    private void CloseOverflow(bool restoreFocus)
    {
        if (WorkspaceOverflow.Visibility != Visibility.Visible) return;
        WorkspaceOverflow.Visibility = Visibility.Collapsed;
        OverflowDestinations.Children.Clear();
        AutomationProperties.SetItemStatus(WorkspaceNavigationMore, "");
        if (restoreFocus && WorkspaceNavigationMore.IsVisible) WorkspaceNavigationMore.Focus();
    }
}
