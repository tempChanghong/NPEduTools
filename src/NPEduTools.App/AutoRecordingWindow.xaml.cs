using System.IO;
using System.Diagnostics;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using NPEduTools.Contracts;
using NPEduTools.Core;

namespace NPEduTools.App;

public partial class AutoRecordingWindow : Window
{
    private sealed record SubjectOption(Guid Id, string Name);
    private sealed record PlanRow(string Key, LessonSlot Lesson, string ClassTime, string CaptureTime, string Status, string SimulationStatus, bool Scheduled, bool Skipped)
    {
        public int Number => Lesson.Number;
        public string Subject => Lesson.Subject;
        public string CaptureLabel => Skipped ? "已跳过" : !Scheduled ? CaptureTime :
            Number == 0 && ClassTime == CaptureTime ? "按时段录制" : "录 " + CaptureTime;
    }
    internal Action? WorkspaceReturn { get; init; }
    private Button? _settingsOrigin;
    private double _settingsDayOffset;
    internal void ShowWorkspaceSection(bool records, bool returningFromSettings)
    {
        if (_selectedRecording is not null) SelectRecordingResult(null);
        ((TabItem)AutoSections.Items[4]).Visibility = records ? Visibility.Visible : Visibility.Collapsed;
        AutoSections.Tag = records ? "Records" : null;
        if (records) AutoSections.SelectedIndex = 4;
        else if (!returningFromSettings) AutoSections.SelectedIndex = 0;
        AutoOverview.Visibility = AutoFooter.Visibility = records ? Visibility.Collapsed : Visibility.Visible;
    }

    internal void RestoreSettingsOrigin()
    {
        var origin = _settingsOrigin;
        _settingsOrigin = null;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (origin?.IsVisible != true) return;
            if (DayScroll.IsVisible) DayScroll.ScrollToVerticalOffset(_settingsDayOffset);
            origin.Focus();
        });
    }
    private readonly string _pipe;
    private readonly RecordingPreviewStore _store;
    private readonly RecordingPreview _preview;
    private readonly RecordingClient _realRecording;
    private readonly Action _openRecordingSettings;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly CancellationTokenSource _lifetime = new();
    private DaySchedule? _source;
    private PlannedRecording[] _plans = [];
    private readonly SchoolClockTracker _clock = new();
    private static TimeSpan Elapsed => Stopwatch.GetElapsedTime(0);
    private DateTimeOffset? EventTime => _clock.Read(Elapsed) is { Fresh: true } reading ? reading.Now : null;
    private bool _querying, _shutdown, _writable = true;
    private PreviewState? _saved;
    internal AutoRecordingWindow(string pipe, RecordingClient realRecording, Action openRecordingSettings)
    {
        _pipe = pipe;
        _realRecording = realRecording;
        _openRecordingSettings = openRecordingSettings;
        _store = new(StartupPreferencesStore.PathFor(pipe).Replace(".startup.json", ".recording-preview.json", StringComparison.Ordinal));
        bool hadLegacy = File.Exists(StartupPreferencesStore.PathFor(pipe).Replace(".startup.json", ".recording-preview.json", StringComparison.Ordinal));
        InitializeComponent();
        AutoSections.SelectionChanged += (_, e) =>
        {
            if (e.OriginalSource != AutoSections) return;
            if (_ready)
            {
                CancelRuleDeletion();
                ClearPlanFeedback();
                if (!SubjectTab.IsSelected) BackToDay.Visibility = Visibility.Collapsed;
                RefreshSubjectActions();
            }
            RealSkip.CancelPress();
            RealSkipDay.CancelPress();
        };
        DesktopDialogSizing.Attach(this, pipe);
        _recheckWait.Tick += RecheckTimedOut;
        _realRecording.AutomaticChanged += AutomaticChanged;
        _realRecording.NextSettingsChanged += ShowNextSettingsIssue;
        ShowNextSettingsIssue();
        _realRecording.Changed += RecordingChanged;
        RecordingChanged(_realRecording.State);
        AutomaticChanged(_realRecording.Automatic);
        try { _preview = new(_store.Read()); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        { _preview = new(); _writable = false; SetPlanFeedback("配置或试运行记录无法读取，原文件已保留；仍可查看今日课表。"); }
        if (_store.Migrated) ShowPlanNotice("已备份原系统时间的模拟记录并迁移规则；请按学校日期重新确认计划。");
        var rules = _preview.State.Rules;
        LeadMinutes.ItemsSource = TailMinutes.ItemsSource = Enumerable.Range(0, RecordingPlanner.MaximumMarginMinutes + 1).ToArray();
        LeadMinutes.SelectedItem = rules.BeforeMinutes; TailMinutes.SelectedItem = rules.AfterMinutes;
        foreach (CheckBox day in Weekdays.Children) day.IsChecked = (rules.Weekdays & (1 << int.Parse((string)day.Tag))) != 0;
        Numbers.Text = string.Join(",", rules.LessonNumbers ?? []);
        AllSubjects.IsChecked = rules.AllSubjects;
        Subjects.IsEnabled = !rules.AllSubjects;
        InitializePlanBook(hadLegacy);
        TogglePreview.IsEnabled = SkipDay.IsEnabled = _writable;
        Save(); Render();
        _timer.Tick += async (_, _) =>
        {
            if (_shutdown) return;
            _preview.Tick(_source, _plans, _clock.Read(Elapsed), Elapsed);
            bool changed = !ReferenceEquals(_saved, _preview.State);
            Save(); Render(changed);
            if (WorkspacePanel.Visible(this) || _preview.Enabled) await ReadAsync();
        };
        Loaded += async (_, _) =>
        {
            AutoHideButton.Visibility = WorkspaceReturn is null ? Visibility.Visible : Visibility.Collapsed;
            _timer.Start();
            await ReadAsync();
        };
        AutoSummaryGrid.SizeChanged += (_, e) =>
        {
            bool compact = e.NewSize.Width < 660;
            Grid.SetRow(AutoPrimaryActions, compact ? 1 : 0);
            Grid.SetColumn(AutoPrimaryActions, compact ? 0 : 1);
        };
        Microsoft.Win32.SystemEvents.PowerModeChanged += PowerModeChanged;
        Closing += (_, e) => { if (!_shutdown) { e.Cancel = true; Hide(); } };
    }
    public void Shutdown()
    {
        _shutdown = true; _timer.Stop(); _recheckWait.Stop(); _lifetime.Cancel();
        _realRecording.AutomaticChanged -= AutomaticChanged;
        _realRecording.NextSettingsChanged -= ShowNextSettingsIssue;
        _realRecording.Changed -= RecordingChanged;
        Microsoft.Win32.SystemEvents.PowerModeChanged -= PowerModeChanged;
        _preview.SetEnabled(false, EventTime); Save(); Close();
    }
    private void PowerModeChanged(object sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (e.Mode is not (Microsoft.Win32.PowerModes.Suspend or Microsoft.Win32.PowerModes.Resume)) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (_shutdown) return;
            _clock.Unavailable("电脑经历休眠或唤醒，请重新确认学校时间", Elapsed);
            _preview.SetEnabled(false, null); Save(); Render();
            ShowPlanNotice("休眠或唤醒后已停止试运行；请核对学校时间后重新启动试运行。");
        });
    }
    private async Task ReadAsync()
    {
        if (_querying || _shutdown) return;
        _querying = true;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(3));
            var start = Elapsed;
            var response = await HostClient.RequestAsync(_pipe, new HostRequest(Protocol.Version, Guid.NewGuid(), "classisland.school-clock", 2000), deadline.Token);
            if (_shutdown) return;
            if (response.Outcome != "Succeeded" || response.SchoolClock is null) throw new InvalidDataException(response.Message);
            _clock.Accept(response.SchoolClock, Elapsed, (Elapsed - start).TotalMilliseconds);
            var source = _clock.Schedule;
            bool changed = source?.Revision != _source?.Revision || source?.Enabled != _source?.Enabled ||
                source?.Date != _source?.Date || source?.ProfileId != _source?.ProfileId;
            _source = source;
            var previousDate = _today;
            ObserveCalendar(response.SchoolClock);
            changed |= previousDate != _today;
            SourceStatus.Text = _source is null ? "日程暂不可用，等待桥接插件提供学校课表" :
                $"学校日期 {_source.Date:yyyy-MM-dd} · {_source.Name} · {_source.Lessons.Length} 节 · {_source.ClockMessage}";
            if (changed) PopulateSubjects();
            _preview.Tick(_source, _plans, _clock.Read(Elapsed), Elapsed);
            changed |= !ReferenceEquals(_saved, _preview.State);
            Save(); Render(changed);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or OperationCanceledException or TimeoutException)
        {
            if (_shutdown) return;
            _source = null; _plans = [];
            _clock.Unavailable("学校时间连接中断", Elapsed);
            SourceStatus.Text = error is OperationCanceledException ? "读取日程超时，稍后自动重试" : "日程暂不可用：" + error.Message;
            _preview.Tick(null, [], _clock.Read(Elapsed), Elapsed); Save(); Render();
        }
        finally { _querying = false; }
    }
    private void PopulateSubjects(Guid[]? selection = null)
    {
        var selected = selection ?? Subjects.SelectedItems.Cast<SubjectOption>().Select(s => s.Id).ToArray();
        var options = (ViewSource?.Lessons.Select(l => new SubjectOption(l.SubjectId, l.Subject)) ?? [])
            .Where(s => s.Id != Guid.Empty).DistinctBy(s => s.Id).ToList();
        foreach (var id in selected.Where(id => options.All(s => s.Id != id))) options.Add(new(id, "当前课表未包含：" + id.ToString("N")[..8]));
        bool wasSetting = _setting;
        _setting = true;
        try
        {
            // WPF retains equal items across an ItemsSource change, even when the new rule selects none.
            Subjects.UnselectAll();
            Subjects.ItemsSource = SelectedRule is null ? null : options;
            foreach (var option in options.Where(o => selected.Contains(o.Id))) Subjects.SelectedItems.Add(option);
        }
        finally { _setting = wasSetting; }
    }
    private void Save()
    {
        if (!_writable) return;
        try {
            if (_ready && !ReferenceEquals(_savedBook, _book)) { _bookStore.Save(_book); _savedBook = _book; }
            if (!ReferenceEquals(_saved, _preview.State)) { _store.Save(_preview.State); _saved = _preview.State; }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _writable = false; _preview.SetEnabled(false, EventTime);
            UpdateRuleActions();
            TogglePreview.IsEnabled = SkipDay.IsEnabled = false;
            SetPlanFeedback("记录无法保存，试运行已停止。请检查文件夹权限及剩余空间。");
        }
    }
    private void Render(bool rows = true)
    {
        RefreshPolicyEditors();
        UpdateRuleActions();
        rows |= RefreshSkippedLessons();
        PreviewStatus.Text = TrialStatus(_preview.Status);
        var clock = _clock.Read(Elapsed);
        ClockStatus.Text = clock.Now is { } now ?
            $"ClassIsland 时间：{now:yyyy-MM-dd HH:mm:ss}（{(clock.Fresh ? "学校时间样本" : "最后收到，已失效")}） · {clock.Message}" : clock.Message;
        TogglePreview.Content = _preview.Enabled ? "停止试运行" : "启动试运行";
        SkipDay.IsEnabled = _writable && clock.CanStart;
        SkipDay.Content = clock.Now is { } date && _preview.State.SkipDate == DateOnly.FromDateTime(date.Date) ? "恢复今日试运行" : "今天不再试运行";
        TodayButton.IsEnabled = TomorrowButton.IsEnabled = AfterTomorrowButton.IsEnabled = clock.CanStart;
        int? selectedDay = clock.CanStart ? _viewDate?.DayNumber - _today?.DayNumber : null;
        TodayButton.Tag = selectedDay == 0 ? "active" : null;
        TomorrowButton.Tag = selectedDay == 1 ? "active" : null;
        AfterTomorrowButton.Tag = selectedDay == 2 ? "active" : null;
        SkipLesson.IsEnabled = _writable && _viewDate == _today;
        OnlyExplicit.IsEnabled = _writable && ViewSource is { ProfileId: var profile, Date: var day } && day == _viewDate && profile != Guid.Empty;
        OnlyExplicit.IsChecked = _book.Days.Any(d => d.Date == _viewDate && d.ProfileId == ViewSource?.ProfileId && d.OnlyExplicit);
        if (!rows)
        {
            RefreshDatedTarget();
            if (!_writable)
            {
                DayOverrideActions.IsEnabled = DayMargins.IsEnabled = false;
                RefreshSubjectActions();
            }
            return;
        }
        DateStatus.Text = _viewDate is not { } selectedDate ? "等待学校日期；也可选明确日期编辑草稿" : $"{selectedDate:yyyy-MM-dd} · " +
            (_viewDate != _today ? _forecast is null ? "预计课表未加载；可编辑固定时段" : "预计课表，到当天重新核对" :
                ViewSource is null ? "当天课表暂不可用；可编辑固定时段" :
                !ViewSource.Enabled ? "ClassIsland 当天课表未启用" : "当天生效安排（ClassIsland 学校时间）");
        var selected = Plans.SelectedItem as PlanRow;
        var viewPlans = ViewPlans;
        int unresolved = viewPlans.Count(p => p.Conflict), adjusted = viewPlans.Count(p => !p.Conflict && !string.IsNullOrEmpty(p.OverlapNotice));
        PlanOverlapBanner.Visibility = unresolved + adjusted > 0 ? Visibility.Visible : Visibility.Collapsed;
        PlanOverlapStatus.Text = (adjusted > 0 ? $"下一节录课优先，已调整 {adjusted} 项重叠时段。" : "") +
            (unresolved > 0 ? $"{unresolved} 项待调整冲突，暂不录制。" : "");
        var items = viewPlans.Select(p => new PlanRow(p.Key, p.Lesson,
            $"{p.Lesson.Start:HH:mm}–{p.Lesson.End:HH:mm}", p.Conflict ? "暂不录制" : p.Selected ? $"{p.Start:HH:mm}–{p.End:HH:mm}" : "不安排录制",
            DayPlanDescription(p),
            _preview.State.Active?.Plan.Key == p.Key ? "模拟录制中" : _preview.IsMarked(ViewSource?.ProfileId ?? Guid.Empty, p, viewPlans) ? "已试运行 / 已模拟跳过" : "未模拟", p.Selected && !p.Conflict, _skippedKeys.Contains(p.Key))).ToArray();
        _refreshingPlans = true;
        try
        {
            Plans.ItemsSource = items;
            if (selected is not null) Plans.SelectedItem = items.FirstOrDefault(i => i.Key == selected.Key && i.Number == selected.Number &&
                i.Lesson.SubjectId == selected.Lesson.SubjectId);
        }
        finally { _refreshingPlans = false; }
        if (DatedOpen && _editingDated is { } editing && SelectedSlot?.Id != editing) CloseDatedEditor();
        RefreshDatedTarget();
        RefreshDayOverride();
        RefreshSubjectActions();
        Events.ItemsSource = _preview.State.Events.Reverse().Select(e => $"{(e.At is { } at ? at.ToString("MM-dd HH:mm:ss") + " 学校时间" : "学校时间未知")}  {e.Action} · {e.Subject}｜{e.Message.Replace("预演", "试运行", StringComparison.Ordinal)}").ToArray();
    }
    // Translate known rehearsal status labels only; preserve user-provided course names.
    private static string TrialStatus(string status) => status
        .Replace("预演未启动；实际录制由下方自动录制开关控制", "试运行未启动；实际录制由上方总开关控制", StringComparison.Ordinal)
        .Replace("预演已停止；实际录制由下方自动录制开关控制", "试运行已停止；实际录制由上方总开关控制", StringComparison.Ordinal)
        .Replace("预演已启动，等待新鲜日程", "试运行已启动，等待最新课表", StringComparison.Ordinal)
        .Replace("今天已暂停预演", "今天已暂停试运行", StringComparison.Ordinal)
        .Replace("课表未启用，暂不预演", "课表未启用，暂不试运行", StringComparison.Ordinal)
        .Replace("本日没有待开始的预演任务", "本日没有待开始的试运行任务", StringComparison.Ordinal)
        .Replace("下次预演：", "下次试运行：", StringComparison.Ordinal);
    private void ApplyClicked(object sender, RoutedEventArgs e) => SaveRecurringRule();
    private void ToggleClicked(object sender, RoutedEventArgs e)
    {
        if (!_writable) return;
        if (!_preview.Enabled) _clock.ConfirmDate();
        _preview.SetEnabled(!_preview.Enabled, EventTime);
        _preview.Tick(_source, _plans, _clock.Read(Elapsed), Elapsed); Save(); Render();
    }
    private void SkipClicked(object sender, RoutedEventArgs e)
    {
        if (!_writable || _viewDate != _today || Plans.SelectedItem is not PlanRow row) return;
        var plan = _plans.First(p => p.Key == row.Key);
        _preview.SkipPlan(_source?.ProfileId ?? Guid.Empty, plan, EventTime, _plans);
        _preview.Tick(_source, _plans, _clock.Read(Elapsed), Elapsed); Save(); Render();
    }
    private void SkipDayClicked(object sender, RoutedEventArgs e)
    {
        if (!_writable || _clock.Read(Elapsed) is not { CanStart: true, Now: { } now }) return;
        if (_preview.State.SkipDate == DateOnly.FromDateTime(now.Date)) _preview.ResumeToday();
        else _preview.SkipToday(now);
        _preview.Tick(_source, _plans, _clock.Read(Elapsed), Elapsed); Save(); Render();
    }
    private void SubjectsChanged(object sender, RoutedEventArgs e)
    {
        if (_ready && !_setting) UpdateRuleActions();
    }
    private async void RefreshClicked(object sender, RoutedEventArgs e) { await ReadAsync(); await ReadCalendarAsync(true); }
    private void HideClicked(object sender, RoutedEventArgs e) { if (WorkspaceReturn is { } back) back(); else Hide(); }
    private void ShowNextSettingsIssue()
    {
        NextSettingsIssue.Text = _realRecording.NextSettingsIssue ?? "";
        NextSettingsIssue.Visibility = NextSettingsIssue.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void RecordingSettingsClicked(object sender, RoutedEventArgs e)
    {
        _settingsOrigin = sender as Button;
        _settingsDayOffset = DayScroll.VerticalOffset;
        _openRecordingSettings();
    }
}
