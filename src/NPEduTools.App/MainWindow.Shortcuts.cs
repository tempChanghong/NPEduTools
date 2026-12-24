using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace NPEduTools.App;

public partial class MainWindow
{
    private ShortcutCatalog _shortcutStore = null!;
    private ShortcutEntry[] _shortcuts = [];
    private (ShortcutEntry[] Items, Guid RemovedId)? _beforeShortcutDelete;
    private sealed record ShortcutEdit(ShortcutEntry? Original, Guid? Selection);
    private sealed record ShortcutFeedback(string Message, ShortcutEntry? Repair = null, bool Error = false, bool CanRetry = false);
    private sealed class ShortcutSurface
    {
        public ShortcutFeedback Feedback { get; set; } = new("");
        public long Revision { get; set; }
        public (ShortcutLaunch Launch, string Name)? ObservedLaunch { get; set; }
    }
    private sealed class ShortcutLaunch(ShortcutEntry entry, ShortcutSurface surface, (string Kind, string Target) key)
    {
        public ShortcutEntry Entry { get; } = entry;
        public ShortcutSurface Surface { get; } = surface;
        public (string Kind, string Target) Key { get; } = key;
        public long Revision { get; } = ++surface.Revision;
        public bool StillWaiting { get; set; }
    }
    private const int MaximumShortcutLaunches = 3;
    private static readonly TimeSpan ShortcutWaitingHint = TimeSpan.FromSeconds(5);
    private readonly ShortcutSurface _homeShortcuts = new(), _managerShortcuts = new(), _railShortcuts = new();
    private readonly Dictionary<Guid, ShortcutLaunch> _openingShortcuts = [];
    private readonly Dictionary<(string Kind, string Target), long> _shortcutDebounceUntil = [];
    private ShortcutEdit? _shortcutEdit;
    private bool _shortcutsReadable;
    private Func<ShortcutEntry, Task> _startShortcut = StartShortcutOnSta;

    private void InitializeShortcuts()
    {
        _shortcutStore = new(ShortcutCatalog.PathFor(_pipe));
        ShortcutEditor.SaveRequested += SaveShortcutDraft;
        ShortcutEditor.CancelRequested += CancelShortcutDraft;
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.F || Keyboard.Modifiers != ModifierKeys.Control || !ShortcutSearch.IsVisible) return;
            e.Handled = true;
            ShortcutSearch.Focus();
            ShortcutSearch.SelectAll();
        };
        ReloadShortcuts();
    }

    private void ReloadShortcuts()
    {
        if (_shortcutEdit is not null) return;
        try
        {
            _shortcuts = _shortcutStore.Read(); _shortcutsReadable = true;
            _beforeShortcutDelete = null; SetShortcutMessage("");
        }
        catch (Exception error) when (IsShortcutError(error))
        {
            _shortcutsReadable = false; _shortcuts = [];
            SetShortcutMessage("快捷启动配置未能读取，原文件已保留。修复配置后可重新读取。", error: true);
        }
        PopulateShortcuts();
    }

    private void PopulateShortcuts(Guid? selection = null)
    {
        HomeShortcutItems.ItemsSource = _shortcuts.Take(6).ToArray();
        HomeShortcutEmpty.Visibility = _shortcutsReadable && _shortcuts.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        HomeShortcutCount.Text = !_shortcutsReadable ? "暂不可用"
            : _shortcuts.Length > 6 ? $"{_shortcuts.Length} 项 · 显示前 6 项" : $"{_shortcuts.Length} 项";
        _quick?.SetShortcuts(_shortcuts);
        RefreshShortcutList(selection);
    }

    private bool SearchingShortcuts => !string.IsNullOrWhiteSpace(ShortcutSearch.Text);

    private void RefreshShortcutList(Guid? selection)
    {
        // Filter only the manager. The home page, rail and persisted order always use the full catalog.
        string query = ShortcutSearch.Text.Trim();
        bool Matches(string text) => text.Contains(query, StringComparison.OrdinalIgnoreCase);
        var visible = query.Length == 0 ? _shortcuts : _shortcuts.Where(item =>
            Matches(item.Name) || Matches(item.KindLabel) || Matches(item.Target)).ToArray();
        ShortcutList.ItemsSource = visible;
        ShortcutList.SelectedItem = visible.FirstOrDefault(item => item.Id == selection);
        ShortcutCount.Text = !_shortcutsReadable ? "暂不可用" : query.Length > 0
            ? $"找到 {visible.Length} 项" : $"{_shortcuts.Length} / {ShortcutCatalog.MaximumItems} 项";
        ShortcutSearchHint.Visibility = ShortcutSearch.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearShortcutSearch.Visibility = ShortcutSearch.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        ShortcutEmpty.Visibility = visible.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ShortcutEmptyGlyph.SetResourceReference(System.Windows.Shapes.Path.DataProperty,
            !_shortcutsReadable ? "SymbolWarning" : SearchingShortcuts ? "SymbolSearch" : "SymbolShortcut");
        ShortcutEmptyGlyph.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty,
            _shortcutsReadable ? "TeacherAccentBrush" : "TeacherWarningBrush");
        ShortcutEmptyTitle.Text = !_shortcutsReadable ? "无法读取快捷项" : SearchingShortcuts ? "没有匹配的快捷项" : "还没有快捷项";
        ShortcutEmptyHint.Text = !_shortcutsReadable ? "修复配置后，点「重新读取」。"
            : SearchingShortcuts ? "换个关键词，或清除搜索查看全部。" : "添加应用、文件或网址，主页和屏边都能打开。";
        RefreshShortcutControls();
    }

    private void ShortcutSearchChanged(object sender, TextChangedEventArgs e) =>
        RefreshShortcutList((ShortcutList.SelectedItem as ShortcutEntry)?.Id);

    private void ClearShortcutSearchClicked(object sender, RoutedEventArgs e)
    {
        ShortcutSearch.Clear();
        ShortcutSearch.Focus();
    }

    private void ShortcutSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && ShortcutSearch.Text.Length > 0)
        {
            e.Handled = true;
            ShortcutSearch.Clear();
        }
        else if (e.Key == Key.Down && ShortcutList.Items.Count > 0)
        {
            e.Handled = true;
            FocusShortcut(((ShortcutEntry)ShortcutList.Items[0]).Id);
        }
    }

    private void RefreshShortcutControls()
    {
        bool editable = _shortcutsReadable && _shortcutEdit is null;
        int index = ShortcutList.SelectedIndex;
        AddShortcutButton.IsEnabled = editable && _shortcuts.Length < ShortcutCatalog.MaximumItems;
        EditShortcutButton.IsEnabled = RemoveShortcutButton.IsEnabled = editable && index >= 0;
        bool browsing = _shortcutEdit is null;
        ShortcutSearchBox.Visibility = browsing && _shortcutsReadable && (_shortcuts.Length > 0 || SearchingShortcuts)
            ? Visibility.Visible : Visibility.Collapsed;
        AddShortcutButton.Visibility = ShortcutToolbar.Visibility = browsing ? Visibility.Visible : Visibility.Collapsed;
        ShortcutActions.Visibility = index >= 0 ? Visibility.Visible : Visibility.Collapsed;
        ShortcutSelectionText.Text = ShortcutList.SelectedItem is ShortcutEntry selected ? selected.Name :
            SearchingShortcuts ? "清除搜索后可排序" : "选择一项即可编辑或调整顺序";
        ShortcutSelectionText.Visibility = ShortcutList.Items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        MoveShortcutUp.Visibility = MoveShortcutDown.Visibility = SearchingShortcuts ? Visibility.Collapsed : Visibility.Visible;
        MoveShortcutUp.IsEnabled = editable && !SearchingShortcuts && index > 0;
        MoveShortcutDown.IsEnabled = editable && !SearchingShortcuts && index >= 0 && index < _shortcuts.Length - 1;
        UndoShortcutDelete.IsEnabled = editable && _beforeShortcutDelete is not null;
        UndoShortcutDelete.Visibility = !browsing || _beforeShortcutDelete is null ? Visibility.Collapsed : Visibility.Visible;
        ReloadShortcutsButton.IsEnabled = _shortcutEdit is null;
        ShortcutEditor?.SetSaveEnabled(_shortcutsReadable);
        SetShortcutActions(HomeRepairShortcutButton, HomeRetryShortcutButton, _homeShortcuts, editable);
        SetShortcutActions(RepairShortcutButton, RetryShortcutButton, _managerShortcuts, editable);
        ApplyShortcutFeedback(HomeShortcutMessage, _homeShortcuts);
        ApplyShortcutFeedback(ShortcutMessage, _managerShortcuts);
        var railEntry = ShortcutRepairFor(_railShortcuts);
        _quick?.SetShortcutStatus(ShortcutFeedbackText(_railShortcuts), _shortcutsReadable,
            railEntry, _railShortcuts.Feedback.Error, editable,
            railEntry is not null && _railShortcuts.Feedback.CanRetry ? () => RetryShortcut(_railShortcuts, railEntry) : null,
            waiting: _openingShortcuts.Values.Any(launch => launch.Surface == _railShortcuts));
    }

    private void SetShortcutMessage(string message, bool error = false)
    {
        var feedback = new ShortcutFeedback(message, Error: error);
        foreach (var surface in new[] { _homeShortcuts, _managerShortcuts, _railShortcuts })
            SetShortcutFeedback(surface, feedback);
        RefreshShortcutControls();
    }

    private static void SetShortcutFeedback(ShortcutSurface surface, ShortcutFeedback feedback)
    {
        surface.Revision++;
        surface.Feedback = feedback;
        surface.ObservedLaunch = null;
    }

    private void ApplyShortcutFeedback(TextBlock label, ShortcutSurface surface)
    {
        label.Text = ShortcutFeedbackText(surface);
        label.SetResourceReference(TextBlock.ForegroundProperty,
            surface.Feedback.Error ? "TeacherErrorBrush" : "TeacherMutedBrush");
    }

    private string ShortcutFeedbackText(ShortcutSurface surface)
    {
        var pending = _openingShortcuts.Values.Where(launch => launch.Surface == surface).ToArray();
        string message = surface.Feedback.Message;
        if (surface.ObservedLaunch is { } observed)
        {
            if (_openingShortcuts.GetValueOrDefault(observed.Launch.Entry.Id) == observed.Launch)
            {
                string duplicate = $"“{observed.Name}”仍在等待 Windows 响应，未重复打开。";
                message = string.IsNullOrEmpty(message) ? duplicate : $"{message}\n{duplicate}";
            }
            else surface.ObservedLaunch = null;
        }
        if (pending.Length == 0) return message;
        string name = pending.Length == 1 ? $"“{pending[0].Entry.Name}”" : $"{pending.Length} 个快捷项";
        string waiting = pending.Any(launch => launch.StillWaiting)
            ? $"{name}仍在等待 Windows 响应，可继续使用其他快捷项。"
            : $"正在等待 Windows 打开{name}…";
        return string.IsNullOrEmpty(message) ? waiting : $"{message}\n{waiting}";
    }

    private ShortcutEntry? ShortcutRepairFor(ShortcutSurface surface) =>
        surface.Feedback.Repair is { } repair ? _shortcuts.FirstOrDefault(item => item == repair) : null;

    private void SetShortcutActions(Button repair, Button retry, ShortcutSurface surface, bool editable)
    {
        var entry = ShortcutRepairFor(surface);
        bool visible = entry is not null && (surface != _managerShortcuts || _shortcutEdit is null);
        repair.DataContext = retry.DataContext = entry;
        repair.Content = surface.Feedback.CanRetry ? "重新选择文件" : "编辑此项";
        repair.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        retry.Visibility = visible && surface.Feedback.CanRetry ? Visibility.Visible : Visibility.Collapsed;
        repair.IsEnabled = retry.IsEnabled = editable;
    }

    private void ShortcutNavClicked(object sender, RoutedEventArgs e) => ShowShortcutManager();
    private void ShowShortcutManager()
    {
        SelectPage(false);
        HomePage.Visibility = Visibility.Collapsed; ShortcutPage.Visibility = Visibility.Visible;
        HomeNav.Tag = null; ShortcutNav.Tag = "active";
        PageBreadcrumb.Text = "快捷启动";
        RestoreWindow();
        if (_shortcutEdit is not null) FocusShortcutDraft();
    }

    private void AddShortcutClicked(object sender, RoutedEventArgs e) => EditShortcut(null);
    private void EditShortcutClicked(object sender, RoutedEventArgs e) { if (ShortcutList.SelectedItem is ShortcutEntry entry) EditShortcut(entry); }
    private void EditShortcut(ShortcutEntry? entry, bool focusTarget = false)
    {
        if (_shortcutEdit is { } open)
        {
            ShowShortcutManager();
            if (open.Original?.Id != entry?.Id) ShortcutEditor.ShowError("请先保存或取消当前编辑，再编辑另一项。");
            return;
        }
        if (!_shortcutsReadable || (entry is null && _shortcuts.Length >= ShortcutCatalog.MaximumItems)) return;
        Guid? previous = entry?.Id ?? (ShortcutList.SelectedItem as ShortcutEntry)?.Id;
        if (entry is not null && !ShortcutList.Items.Contains(entry)) ShortcutSearch.Clear();
        ShowShortcutManager();
        _shortcutEdit = new(entry, previous);
        ShortcutList.SelectedItem = _shortcuts.FirstOrDefault(item => item.Id == previous);
        ShortcutEditor.Begin(entry);
        UpdateShortcutLayout();
        RefreshShortcutControls();
        FocusShortcutDraft(focusTarget);
    }

    private void ShortcutLayoutChanged(object sender, SizeChangedEventArgs e) => UpdateShortcutLayout();

    private void UpdateShortcutLayout()
    {
        if (ShortcutEditor is null) return;
        bool editing = _shortcutEdit is not null;
        bool split = editing && ShortcutPage.ActualWidth >= 840;
        bool stack = ShortcutPage.ActualWidth < 600;
        Grid.SetRow(ShortcutSearchBox, stack ? 1 : 0);
        Grid.SetColumn(ShortcutSearchBox, stack ? 0 : 1);
        Grid.SetColumnSpan(ShortcutSearchBox, stack ? 3 : 1);
        ShortcutSearchBox.Margin = stack ? new Thickness(0, 8, 0, 0) : new Thickness(12, 0, 0, 0);
        ShortcutSearchBox.MaxWidth = stack ? double.PositiveInfinity : 320;
        ShortcutListPane.Visibility = editing && !split ? Visibility.Collapsed : Visibility.Visible;
        ShortcutEditorColumn.Width = split ? new GridLength(0.95, GridUnitType.Star) : new GridLength(0);
        Grid.SetColumn(ShortcutEditor, split ? 1 : 0);
        ShortcutEditor.Margin = split ? new Thickness(16, 0, 0, 0) : new Thickness(0);
        ShortcutEditor.Visibility = editing ? Visibility.Visible : Visibility.Collapsed;
    }

    private void FocusShortcutDraft(bool target = false)
    {
        var edit = _shortcutEdit;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (!ShortcutEditor.IsVisible || !ReferenceEquals(edit, _shortcutEdit) || !IsActive) return;
            if (target) ShortcutEditor.FocusTarget();
            else ShortcutEditor.FocusName();
        });
    }

    private void SaveShortcutDraft(ShortcutEntry result)
    {
        if (_shortcutEdit is not { } edit) return;
        if (edit.Original is { } original && !_shortcuts.Any(item => item.Id == original.Id))
        {
            ShortcutEditor.ShowError("原快捷项已不存在，当前输入仍保留。请核对后再处理。");
            return;
        }
        var next = edit.Original is null ? [.. _shortcuts, result] :
            _shortcuts.Select(item => item.Id == edit.Original.Id ? result : item).ToArray();
        if (!WriteShortcuts(next, ShortcutEditor.ShowError)) return;
        _shortcutEdit = null;
        UpdateShortcutLayout();
        ApplySavedShortcuts(next, result.Id);
        SetShortcutMessage("已保存，首页与屏边面板已同步。");
        if (edit.Original is { Kind: "file" } file && result.Kind == "file" && file.Target != result.Target)
        {
            SetShortcutFeedback(_managerShortcuts, new($"已更新“{result.Name}”的位置。点该项右侧的「打开」查看文件。"));
            RefreshShortcutControls();
        }
        FocusShortcut(result.Id);
    }

    private void CancelShortcutDraft()
    {
        if (_shortcutEdit is not { } edit) return;
        _shortcutEdit = null;
        UpdateShortcutLayout();
        RefreshShortcutControls();
        FocusShortcut(edit.Selection);
    }

    private bool SaveShortcuts(ShortcutEntry[] next, Guid? selection = null)
    {
        if (!WriteShortcuts(next, message => SetShortcutMessage(message, error: true))) return false;
        ApplySavedShortcuts(next, selection);
        return true;
    }

    private bool WriteShortcuts(ShortcutEntry[] next, Action<string> onError)
    {
        try
        {
            _shortcutStore.Save(next);
            return true;
        }
        catch (Exception error) when (IsShortcutError(error))
        {
            onError(error is InvalidDataException
                ? $"未能保存更改，列表保持原样。{error.Message}"
                : "未能保存更改，列表保持原样。请检查配置文件是否被占用，或目录是否可写。");
            return false;
        }
    }

    private void ApplySavedShortcuts(ShortcutEntry[] next, Guid? selection)
    {
        _shortcuts = next;
        _beforeShortcutDelete = null;
        PopulateShortcuts(selection);
    }

    private void RemoveShortcutClicked(object sender, RoutedEventArgs e)
    {
        if (_shortcutEdit is not null || ShortcutList.SelectedItem is not ShortcutEntry entry) return;
        var before = _shortcuts;
        int index = ShortcutList.SelectedIndex;
        var next = _shortcuts.Where(item => item.Id != entry.Id).ToArray();
        var rows = ShortcutList.Items;
        Guid? neighbour = rows.Count <= 1 ? null : ((ShortcutEntry)rows[index + 1 < rows.Count ? index + 1 : index - 1]).Id;
        if (!SaveShortcuts(next, neighbour)) return;
        _beforeShortcutDelete = (before, entry.Id);
        SetShortcutMessage($"已移除“{entry.Name}”。原应用或文件仍保留，可撤销本次移除。");
        FocusShortcut(neighbour);
    }

    private void UndoShortcutClicked(object sender, RoutedEventArgs e)
    {
        if (_shortcutEdit is not null || _beforeShortcutDelete is not { } before || !SaveShortcuts(before.Items, before.RemovedId)) return;
        SetShortcutMessage("已恢复移除前的列表。");
        FocusShortcut(before.RemovedId);
    }

    private void MoveShortcutClicked(object sender, RoutedEventArgs e)
    {
        if (_shortcutEdit is not null || ShortcutList.SelectedItem is not ShortcutEntry entry) return;
        if (SearchingShortcuts) return;
        int current = ShortcutList.SelectedIndex, nextIndex = current + (ReferenceEquals(sender, MoveShortcutUp) ? -1 : 1);
        if (nextIndex < 0 || nextIndex >= _shortcuts.Length) return;
        var next = _shortcuts.ToArray(); (next[current], next[nextIndex]) = (next[nextIndex], next[current]);
        if (!SaveShortcuts(next, entry.Id)) return;
        SetShortcutMessage("顺序已保存。");
        FocusShortcut(entry.Id);
    }

    private void FocusShortcut(Guid? id)
    {
        if (!ShortcutPage.IsVisible) return;
        if (id is not null && _shortcuts.FirstOrDefault(item => item.Id == id) is { } entry)
        {
            // A rename, add or undo can put the focused item outside the current search.
            if (!ShortcutList.Items.Contains(entry)) ShortcutSearch.Clear();
            ShortcutList.SelectedItem = entry;
            ShortcutList.ScrollIntoView(entry);
            ShortcutList.UpdateLayout();
            if (ShortcutList.ItemContainerGenerator.ContainerFromItem(entry) is ListBoxItem row && row.Focus()) return;
            if (ShortcutList.Focus()) return;
        }
        if (SearchingShortcuts && ShortcutSearch.Focus()) return;
        if (!AddShortcutButton.Focus()) ReloadShortcutsButton.Focus();
    }

    private void ShortcutSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_shortcutEdit is { } edit && (ShortcutList.SelectedItem as ShortcutEntry)?.Id != edit.Selection)
            ShortcutList.SelectedItem = _shortcuts.FirstOrDefault(item => item.Id == edit.Selection);
        if (AddShortcutButton is not null) RefreshShortcutControls();
    }
    private void ReloadShortcutsClicked(object sender, RoutedEventArgs e) => ReloadShortcuts();
    private void RepairShortcutClicked(object sender, RoutedEventArgs e)
    {
        var surface = sender == HomeRepairShortcutButton ? _homeShortcuts : _managerShortcuts;
        if (sender is Button { DataContext: ShortcutEntry entry } && ShortcutRepairFor(surface) == entry)
            EditShortcut(entry, surface.Feedback.CanRetry);
    }

    private void RepairShortcut()
    {
        if (ShortcutRepairFor(_railShortcuts) is { } entry) EditShortcut(entry, _railShortcuts.Feedback.CanRetry);
    }

    private void RetryShortcutClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ShortcutEntry entry })
            RetryShortcut(sender == HomeRetryShortcutButton ? _homeShortcuts : _managerShortcuts, entry);
    }

    private void RetryShortcut(ShortcutSurface surface, ShortcutEntry entry)
    {
        if (_shortcutEdit is not null || !surface.Feedback.CanRetry || ShortcutRepairFor(surface) != entry) return;
        if (surface == _railShortcuts) LaunchRailShortcut(entry, retry: true);
        else _ = OpenShortcutAsync(entry, surface, retry: true);
    }

    private void OpenShortcutClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ShortcutEntry entry }) return;
        var surface = HomePage.Visibility == Visibility.Visible ? _homeShortcuts : _managerShortcuts;
        // Align the selection with the pressed row now, never when a delayed reply arrives.
        if (surface == _managerShortcuts && _shortcutEdit is null && ShortcutList.Items.Contains(entry))
            ShortcutList.SelectedItem = entry;
        _ = OpenShortcutAsync(entry, surface);
    }

    private void OpenShortcutFromRail(ShortcutEntry entry) => LaunchRailShortcut(entry, retry: false);

    private void LaunchRailShortcut(ShortcutEntry entry, bool retry)
    {
        if (_quick is not { } rail) return;
        long view = rail.ShortcutViewRevision;
        _ = OpenShortcutAsync(entry, _railShortcuts, () => rail.CompleteShortcutHandoff(view), retry);
    }

    private static (string Kind, string Target) ShortcutLaunchKey(ShortcutEntry entry)
    {
        // The same normalization used for Shell launch is lexical and does not probe a network path.
        var normalized = ShortcutCatalog.Normalize(entry);
        return (normalized.Kind, normalized.Target);
    }

    private async Task OpenShortcutAsync(ShortcutEntry entry, ShortcutSurface surface, Action? onHandoff = null, bool retry = false)
    {
        if (_exitBusy || _exiting || !_shortcuts.Contains(entry)) return;
        var key = ShortcutLaunchKey(entry);
        var existing = _openingShortcuts.Values.FirstOrDefault(launch => launch.Entry.Id == entry.Id || launch.Key == key);
        if (existing is not null)
        {
            if (existing.Surface != surface)
            {
                surface.ObservedLaunch = (existing, entry.Name);
                RefreshShortcutControls();
            }
            return;
        }

        long now = Environment.TickCount64;
        foreach (var expired in _shortcutDebounceUntil.Where(pair => pair.Value <= now).ToArray())
            _shortcutDebounceUntil.Remove(expired.Key);
        // A deliberate retry skips only the double-tap delay, never an in-flight launch.
        if (!retry && _shortcutDebounceUntil.ContainsKey(key)) return;
        if (_openingShortcuts.Count >= MaximumShortcutLaunches)
        {
            SetShortcutFeedback(surface, new($"Windows 正在处理 {_openingShortcuts.Count} 个快捷项。“{entry.Name}”尚未打开，请稍后再点。"));
            RefreshShortcutControls();
            return;
        }

        foreach (var other in new[] { _homeShortcuts, _managerShortcuts, _railShortcuts })
        {
            if (other != surface && other.Feedback.Repair is { } failed &&
                (failed.Id == entry.Id || ShortcutLaunchKey(failed) == key))
                SetShortcutFeedback(other, new(""));
        }

        var launch = new ShortcutLaunch(entry, surface, key);
        _openingShortcuts.Add(entry.Id, launch);
        surface.Feedback = new("");
        surface.ObservedLaunch = null;
        RefreshShortcutControls();
        Action? finishHandoff = null;
        try
        {
            Task operation = _startShortcut(entry);
            if (!operation.IsCompleted && await Task.WhenAny(operation, Task.Delay(ShortcutWaitingHint)) != operation)
            {
                launch.StillWaiting = true;
                if (!_exiting) RefreshShortcutControls();
            }
            await operation;
            if (StillOwnsShortcutFeedback(launch))
            {
                surface.Feedback = new($"已将“{entry.Name}”交给 Windows 打开。");
                finishHandoff = onHandoff;
            }
        }
        catch (Exception error) when (IsShortcutError(error))
        {
            if (StillOwnsShortcutFeedback(launch))
            {
                // Lead with the next step so a long filename cannot hide it on the rail.
                surface.Feedback = error switch
                {
                    Win32Exception { NativeErrorCode: 1223 } => new($"已取消打开 · {entry.Name}"),
                    Win32Exception { NativeErrorCode: 1155 } => new(entry.Kind == "url"
                        ? $"请先设置默认浏览器 · {entry.Name}" : $"请先为这类文件设置默认应用 · {entry.Name}", Error: true),
                    IOException or UnauthorizedAccessException or
                        Win32Exception { NativeErrorCode: 2 or 3 or 5 or 15 or 21 or 32 or 53 or 67 or 1167 }
                        when entry.Kind == "file" => new(surface == _railShortcuts
                            ? "暂时无法读取文件"
                            : $"暂时无法读取文件 · {entry.Name}", entry, Error: true, CanRetry: true),
                    FileNotFoundException when entry.Kind == "app" => new($"请检查程序位置 · {entry.Name}", entry, Error: true),
                    _ => new($"Windows 未能打开“{entry.Name}”，请检查路径、访问权限或默认应用。", entry, Error: true)
                };
            }
        }
        finally
        {
            _openingShortcuts.Remove(entry.Id);
            // Coalesce a touchscreen double tap across surfaces without blocking unrelated items.
            _shortcutDebounceUntil[key] = Environment.TickCount64 + 700;
            if (!_exiting) RefreshShortcutControls();
        }
        finishHandoff?.Invoke();
    }

    private bool StillOwnsShortcutFeedback(ShortcutLaunch launch) =>
        !_exiting && launch.Surface.Revision == launch.Revision && _shortcuts.Contains(launch.Entry);

    private static Task StartShortcutOnSta(ShortcutEntry entry)
    {
        // Shell handlers can require STA and may wait for an application. Keep the UI responsive.
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                using var process = Process.Start(ShortcutCatalog.PrepareLaunch(entry));
                completion.SetResult();
            }
            catch (Exception error) { completion.SetException(error); }
        }) { IsBackground = true, Name = "NPEduTools shortcut launch" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    private static bool IsShortcutError(Exception error) => error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or
        ArgumentException or NotSupportedException or InvalidOperationException or Win32Exception or System.Security.SecurityException;
}
