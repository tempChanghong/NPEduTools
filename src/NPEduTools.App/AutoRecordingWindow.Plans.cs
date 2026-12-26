using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using NPEduTools.Contracts;
using NPEduTools.Core;

namespace NPEduTools.App;

public partial class AutoRecordingWindow
{
    private RecordingPlanBook _book = RecordingPlanBook.Create();
    private RecordingPlanBookStore _bookStore = null!;
    private RecordingPlanBook? _savedBook;
    private DateOnly? _today, _viewDate;
    private DayForecast? _forecast;
    private Guid _bridgeInstance;
    private Guid? _editingDated;
    private sealed record DatedDraft(string Name, string Start, string End);
    private readonly Dictionary<(DateOnly Date, Guid? Id), DatedDraft> _datedDrafts = [];
    private readonly Dictionary<DateOnly, (Guid? Id, bool Expanded)> _datedViews = [];
    private bool _refreshingPlans;
    private bool _ready, _setting, _followToday = true, _calendarReading;
    private int _calendarGeneration;
    private DaySchedule? ViewSource => _viewDate == _today ? _source : _forecast?.Schedule;
    private PlannedRecording[] ViewPlans => _viewDate is { } date ? CalendarRecordingPlanner.Build(_book, date, ViewSource) : [];

    private void InitializePlanBook(bool hadLegacy)
    {
        _bookStore = new(StartupPreferencesStore.PathFor(_pipe).Replace(".startup.json", ".recording-plans.json", StringComparison.Ordinal));
        try
        {
            _book = _bookStore.Read(hadLegacy && _writable ? _preview.State : null);
            if (_bookStore.Migrated)
            {
                string legacy = StartupPreferencesStore.PathFor(_pipe).Replace(".startup.json", ".recording-preview.json", StringComparison.Ordinal);
                if (!File.Exists(legacy + ".pre-plan-book.bak")) File.Copy(legacy, legacy + ".pre-plan-book.bak", false);
                else if (new FileInfo(legacy + ".pre-plan-book.bak").Length > 512 * 1024 || File.ReadAllText(legacy + ".pre-plan-book.bak") != File.ReadAllText(legacy))
                    throw new InvalidDataException("已有不同的旧规则备份，请先核对。");
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        { _writable = false; SetPlanFeedback("录课计划无法读取，原文件已保留；修改及试运行已停用。"); }
        if (_writable && _bookStore.Migrated) ShowPlanNotice($"旧规则已备份并导入，暂未启用。新规则默认排除 {RecordingPlanBook.DefaultExcluded.Length} 项科目，请核对原筛选后再启用。");
        else if (_writable && _bookStore.DefaultExclusionsUpdated) ShowPlanNotice("原默认排除科目已补充周测；明确指定录制的科目和单日安排继续有效。请保存设置。");
        InitializePlanDates();
        InitializePolicyEditors();
        TrackRuleEdits();
        _ready = true;
        RefreshRuleList();
    }

    private bool _temporaryFeedback;
    private string FeedbackBrush(bool error) => !error ? "TeacherAccentBrush" :
        _writable ? "TeacherErrorBrush" : "TeacherWarningBrush";

    private void SetPlanFeedback(string text, bool error = true)
    {
        _temporaryFeedback = _writable;
        ErrorText.SetResourceReference(TextBlock.ForegroundProperty, FeedbackBrush(error));
        ErrorText.Text = text;
    }

    private void ShowPlanNotice(string text)
    {
        _temporaryFeedback = false;
        ErrorText.SetResourceReference(TextBlock.ForegroundProperty, "TeacherWarningBrush");
        ErrorText.Text = text;
    }

    private void ClearPlanFeedback()
    {
        if (_temporaryFeedback) ErrorText.Text = "";
    }

    private void RecordingMarginsClicked(object sender, RoutedEventArgs e)
    {
        AutoSections.SelectedIndex = 1;
        if (SelectedRule is null) { NewRule.Focus(); return; }
        RecordingMarginsDetails.IsExpanded = true;
        RecordingMargins.UpdateLayout();
        RecordingMargins.BringIntoView();
        if (LeadMinutes.IsEnabled) LeadMinutes.Focus();
        else RuleList.Focus();
    }
    private void SaveMarginsClicked(object sender, RoutedEventArgs e)
    {
        if (!_writable || !SaveMargins.IsEnabled) return;
        if (SelectedRule is not { IsFixed: false } selected || RuleKind.SelectedIndex != 0)
        { SetPlanFeedback("请选择跟随课表的每周安排；固定时段按填写的起止时间录制。"); return; }
        if (!CheckRuleMargins()) return;
        int before = (int)LeadMinutes.SelectedItem, after = (int)TailMinutes.SelectedItem;
        bool saved = ChangeBook(b => b with { Recurring = b.Recurring.Select(r => r.Id == selected.Id
            ? r with { Filter = r.Filter with { BeforeMinutes = before, AfterMinutes = after } } : r).ToArray() },
            $"已保存「{selected.Name}」的时长。课前 {before} 分钟，课后最多 {after} 分钟。");
        if (!saved) return;
        var updated = _book.Recurring.Single(r => r.Id == selected.Id);
        if (_ruleDrafts.TryGetValue(selected.Id, out var draft) && draft.Matches(RuleDraft.FromRule(updated)))
            _ruleDrafts.Remove(selected.Id);
        RefreshRuleList(selected.Id);
    }
    private static bool TryReadTime(string text, out TimeOnly time) =>
        TimeOnly.TryParseExact(text.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out time);
    private static TimeOnly ParseTime(string text) => TryReadTime(text, out var time)
        ? time : throw new InvalidDataException("时间请填写 HH:mm，例如 09:58。");
    private bool ChangeBook(Func<RecordingPlanBook, RecordingPlanBook> change, string message,
        Action<string, bool>? feedback = null, Action? committed = null)
    {
        if (!_writable) return false;
        void Report(string text, bool error)
        {
            if (feedback is null) SetPlanFeedback(text, error);
            else feedback(text, error);
        }
        try
        {
            var next = change(_book);
            if (CalendarRecordingPlanner.Validate(next) is { } error) throw new InvalidDataException(error);
            // Commit configuration before exposing it to the rehearsal engine.
            _bookStore.Save(next); _book = next; _savedBook = next;
            committed?.Invoke();
            RebuildPlans(); _preview.Tick(_source, _plans, _clock.Read(Elapsed), Elapsed); Save(); Render();
            // The plan has committed even if saving the resulting trial history fails.
            Report(_writable ? message : "录课计划已保存，但试运行记录无法保存，试运行已停止。请检查文件夹权限及剩余空间。", !_writable);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or FormatException or OverflowException)
        {
            var reason = error switch
            {
                UnauthorizedAccessException => "无法写入录课计划。请检查文件是否被占用，以及文件夹是否允许写入。",
                IOException => "无法保存录课计划。请检查文件是否被占用、磁盘空间是否充足，再重试。",
                _ => error.Message
            };
            Report("未应用修改：" + reason, true);
            return false;
        }
    }
    private void NewRuleClicked(object sender, RoutedEventArgs e)
    {
        var rule = new RecurringRecordingRule(Guid.NewGuid(), NextRuleName(), false, new(), ViewSource?.ProfileId);
        CancelRuleDeletion();
        if (!ChangeBook(b => b with { Recurring = b.Recurring.Append(rule).ToArray() }, "已新建规则。勾选「使用这条每周安排」并保存后启用。")) return;
        RefreshRuleList(rule.Id);
        RuleName.Focus();
        RuleName.SelectAll();
    }
    private static int[]? ParseLessonNumbers(string text)
    {
        var numbers = new HashSet<int>();
        foreach (var part in text.Split([',', '，', ' ', ';', '；'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!int.TryParse(part, out int number) || number is < 1 or > 64)
                return null;
            numbers.Add(number);
        }
        return numbers.ToArray();
    }

    private void SaveRecurringRule()
    {
        if (SelectedRule is not { } old) { SetPlanFeedback("请先新建一条规则。"); return; }
        if (!_writable) return;
        bool fixedTime = RuleKind.SelectedIndex == 1;
        if (!CheckRuleFields(fixedTime, out var start, out var end, out var numbers)) return;
        bool applied = ChangeBook(b =>
        {
            Guid? profile = _ruleSubjects.Profile ?? CurrentRuleProfile;
            int weekdays = SelectedWeekdays;
            // Fixed windows use weekdays only. Disabled course drafts must neither
            // block this save nor overwrite the last saved course filters.
            bool all = AllSubjects.IsChecked == true;
            // An inactive selection must not carry temporary edits (including excess IDs) into an all-subject plan.
            var subjects = !all ? _ruleSubjects.Ids : old.Filter.AllSubjects && !_ruleSubjects.Reselecting
                ? old.Filter.SubjectIds : [];
            var filter = fixedTime ? old.Filter with { Weekdays = weekdays } :
                new RecordingRules((int)LeadMinutes.SelectedItem, (int)TailMinutes.SelectedItem, weekdays, all, subjects, numbers);
            var rule = old with { Name = RuleName.Text.Trim(), Enabled = RuleEnabled.IsChecked == true, Filter = filter,
                DormantSubjectProfileId = fixedTime && old.Filter.SubjectIds is { Length: > 0 }
                    ? RuleSubjects.Saved(old).Profile : null,
                ProfileId = fixedTime ? null : profile, From = RuleFrom.SelectedDate is { } from ? DateOnly.FromDateTime(from) : null,
                Until = RuleUntil.SelectedDate is { } until ? DateOnly.FromDateTime(until) : null,
                FixedStart = start, FixedEnd = end,
                UseDefaultExclusions = fixedTime ? old.UseDefaultExclusions : UseExclusions.IsChecked == true };
            return b with { Recurring = b.Recurring.Select(r => r.Id == rule.Id ? rule : r).ToArray() };
        }, "已保存每周安排。");
        if (!applied) return;
        _ruleDrafts.Remove(old.Id);
        RefreshRuleList(old.Id);
    }
    private void RebuildPlans()
    {
        _plans = _today is { } date ? CalendarRecordingPlanner.Build(_book, date, _source?.Date == date ? _source : null) : [];
    }
    private void ObserveCalendar(SchoolClockFrame frame)
    {
        var reading = _clock.Read(Elapsed);
        if (!reading.Fresh || reading.Now is not { } now) return;
        var date = DateOnly.FromDateTime(now.Date);
        if (_today != date || _bridgeInstance != frame.BridgeInstanceId)
        {
            _today = date; _bridgeInstance = frame.BridgeInstanceId; _forecast = null; _calendarGeneration++;
            if (_followToday || _viewDate is null || _viewDate < date || _viewDate > date.AddDays(30)) SetViewDate(date, true);
        }
        if (_viewDate is null) SetViewDate(date, true);
        PlanDate.DisplayDateStart = date.ToDateTime(TimeOnly.MinValue);
        PlanDate.DisplayDateEnd = date.AddDays(30).ToDateTime(TimeOnly.MinValue);
        if (_source is not null && _writable) _book = CalendarRecordingPlanner.BindDefaultSubjects(_book, _source);
        RebuildPlans();
        if (_viewDate != _today && _forecast is null && !_calendarReading && reading.CanStart) _ = ReadCalendarAsync();
    }
    private void SetViewDate(DateOnly date, bool follow)
    {
        if (_viewDate != date)
        {
            if (AutomaticFeedbackText.Text == ChangedSkipNotice) SetAutomaticFeedback(null);
            RealSkip.CancelPress();
            RealSkipDay.CancelPress();
            if (_viewDate is { } previous) _datedViews[previous] = (_editingDated, DatedOpen);
            ParkDatedEditor();
            Plans.SelectedItem = null;
            DayFeedback(DayPolicyFeedback, "");
            _viewDate = date;
        }
        _followToday = follow; _forecast = null; _calendarGeneration++;
        _dayInput.Load(date.ToDateTime(TimeOnly.MinValue));
        PlanDate.DisplayDate = date.ToDateTime(TimeOnly.MinValue);
        RefreshDateTarget();
        PopulateSubjects(); Render();
        if (_datedViews.Remove(date, out var view) && view.Expanded)
        {
            if (view.Id is { } id) SelectSlot(id, date);
            else LoadDatedDraft(date, null);
        }
    }
    private void ReturnToTodayClicked(object sender, RoutedEventArgs e)
    {
        if (_shutdown || !BrowsingOtherDate || _clock.Read(Elapsed) is not { CanStart: true, Now: { } now } ||
            _today is not { } today || DateOnly.FromDateTime(now.Date) != today) return;
        AutoSections.SelectedIndex = 0;
        SetViewDate(today, true);
        DayScroll.ScrollToTop();
        TodayButton.Focus();
    }

    private async void PlanDateChanged()
    {
        if (!_ready || _setting) return;
        if (PlanDate.SelectedDate is not { } date)
        {
            _dayInput.Load(_viewDate?.ToDateTime(TimeOnly.MinValue));
            RefreshDateTarget();
            return;
        }
        var target = DateOnly.FromDateTime(date);
        // A typed selection can coerce DatePicker.DisplayDateEnd past the school horizon.
        if (_today is { } today && (target < today || target > today.AddDays(30)))
        {
            _dayInput.Load(_viewDate?.ToDateTime(TimeOnly.MinValue), PlanDate.Text);
            RefreshDateTarget();
            return;
        }
        SetViewDate(target, target == _today);
        await ReadCalendarAsync(true);
    }
    private async void RelativeDayClicked(object sender, RoutedEventArgs e)
    {
        if (_clock.Read(Elapsed) is not { CanStart: true, Now: { } now }) return;
        int offset = int.Parse((string)((Button)sender).CommandParameter);
        SetViewDate(DateOnly.FromDateTime(now.Date).AddDays(offset), offset == 0); await ReadCalendarAsync(true);
    }
    private TimeSpan _calendarRetry;
    private async Task ReadCalendarAsync(bool force = false)
    {
        if (_calendarReading || _shutdown || _viewDate is not { } date || date == _today || !_clock.Read(Elapsed).CanStart || !force && Elapsed < _calendarRetry) return;
        _calendarReading = true; int generation = _calendarGeneration;
        try
        {
            DateStatus.Text = $"{date:yyyy-MM-dd} · 正在读取预计课表…";
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token); deadline.CancelAfter(TimeSpan.FromSeconds(10));
            var response = await HostClient.RequestAsync(_pipe, new HostRequest(Protocol.Version, Guid.NewGuid(), "classisland.day-plan", 8000, SchoolDate: date), deadline.Token);
            if (_shutdown || generation != _calendarGeneration) return;
            var forecast = response.Forecast;
            if (response.Outcome != "Succeeded" || forecast is null) throw new InvalidDataException(response.Message);
            if (!forecast.Forecast || forecast.BridgeInstanceId != _bridgeInstance || forecast.SchoolDate != _today || forecast.RequestedDate != date)
                throw new InvalidDataException("学校日期或连接已变化，请重新读取。");
            _forecast = forecast;
            if (_writable) _book = CalendarRecordingPlanner.BindDefaultSubjects(_book, forecast.Schedule);
            PopulateSubjects(); Save(); Render();
        }
        catch (Exception error) when (error is IOException or InvalidDataException or OperationCanceledException or TimeoutException or UnauthorizedAccessException or JsonException)
        {
            if (_shutdown || generation != _calendarGeneration) return;
            _forecast = null; Render(); DateStatus.Text = $"{date:yyyy-MM-dd} · 预计课表暂不可用：{error.Message}";
        }
        finally
        {
            _calendarReading = false;
            if (generation == _calendarGeneration) _calendarRetry = Elapsed + TimeSpan.FromSeconds(10);
            else
            {
                // A date selected during this read needs its own query, not the old date's cooldown.
                _calendarRetry = TimeSpan.Zero;
                if (!_shutdown) _ = ReadCalendarAsync();
            }
        }
    }
    private void DayFeedback(TextBlock target, string text, bool error = false)
    {
        target.Text = text;
        target.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        target.SetResourceReference(TextBlock.ForegroundProperty, FeedbackBrush(error));
        if (target == DatedFeedback && text.Length != 0) target.BringIntoView();
    }

    private void OnlyExplicitClicked(object sender, RoutedEventArgs e)
    {
        if (!DayActions.IsEnabled || _viewDate is not { } date || ViewSource is not { ProfileId: var profile, Date: var day } ||
            day != date || profile == Guid.Empty || !_writable) { Render(); return; }
        bool only = OnlyExplicit.IsChecked == true;
        if (!ChangeBook(b => b with { Days = b.Days.Where(d => d.Date != date || d.ProfileId != profile)
            .Append(new(date, profile, only)).ToArray() }, only ? "当天已停用每周安排，单次录课和单独指定的课程仍保留。" : "当天已恢复每周安排，单节设置仍保留。",
            (text, error) => DayFeedback(DayPolicyFeedback, text, error))) Render();
    }

    private bool DatedOpen => DatedEditor.Visibility == Visibility.Visible;
    private DatedRecording? SelectedSlot => Plans.SelectedItem is PlanRow { Number: 0 } row && _viewDate is { } date
        ? _book.Dated.FirstOrDefault(d => d.Date == date && row.Key == SlotKey(d.Id, date)) : null;
    private static string SlotKey(Guid id, DateOnly date) => $"fixed/{id:N}/{date:yyyy-MM-dd}";
    private TextBox? _pickingTime;
    private Guid? _deletingDated;

    private void PlanSelected(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _refreshingPlans) return;
        ParkDatedEditor();
        if (SelectedSlot is { } item) LoadDatedDraft(item.Date, item.Id);
        RefreshDayOverride();
        RefreshSubjectActions();
        RefreshDatedTarget();
        if (Plans.IsKeyboardFocusWithin && (DatedOpen || CourseEditor.Visibility == Visibility.Visible))
            (DatedOpen ? DatedEditor : CourseEditor).BringIntoView();
    }

    private void ParkDatedEditor()
    {
        if (DatedOpen && _viewDate is { } date)
            _datedDrafts[(date, _editingDated)] = new(DatedName.Text, DatedStart.Text, DatedEnd.Text);
        CloseDatedEditor();
    }

    private void CloseDatedEditor()
    {
        _editingDated = null;
        DatedEditor.Visibility = Visibility.Collapsed;
        DatedName.Text = DatedStart.Text = DatedEnd.Text = "";
        CloseDatedTime();
        CancelDatedDelete();
        DayFeedback(DatedFeedback, "");
    }

    private void LoadDatedDraft(DateOnly date, Guid? id)
    {
        var item = SelectedSlot;
        if (_viewDate != date || id != item?.Id || id is null && Plans.SelectedItem is not null) return;
        _editingDated = id;
        _datedDrafts.Remove((date, id), out var draft);
        DatedName.Text = draft?.Name ?? item?.Name ?? "单次录课";
        DatedStart.Text = draft?.Start ?? item?.Start.ToString("HH:mm") ?? "10:00";
        DatedEnd.Text = draft?.End ?? item?.End.ToString("HH:mm") ?? "10:40";
        DatedEditor.Visibility = Visibility.Visible;
        RefreshDatedTarget();
    }

    private bool CanEditDated => _writable && DatedOpen && _viewDate.HasValue &&
        (_editingDated is { } id ? SelectedSlot?.Id == id : Plans.SelectedItem is null);

    private static string FixedPhaseLabel(string phase) => phase switch
    {
        "Recorded" => "已录制", "Skipped" => "已跳过", "Recording" => "录制中", "Paused" => "已暂停",
        "Starting" => "准备录制", "Finalizing" => "正在保存", "Missed" => "已错过", "Conflict" => "时段冲突",
        "Failed" => "录制失败", "Interrupted" => "录制中断", _ => "结果待核对"
    };

    private string? ExecutionPhase(DatedRecording? slot)
    {
        if (slot is null) return null;
        if (!_realRecording.AutomaticAvailable) return "Unknown";
        string key = SlotKey(slot.Id, slot.Date);
        var status = _realRecording.Automatic;
        var info = status.Ledger;
        if (info?.SchoolDate == slot.Date && info.FixedPhases.TryGetValue(key, out var phase)) return phase;
        var recent = status.Recent.FirstOrDefault(e => e.Fixed && e.Key == key);
        if (recent is not null) return recent.Phase;
        return info is { Complete: true, SchoolDate: { } date } && date == slot.Date ? null : "Unknown";
    }

    private void RefreshDatedTarget()
    {
        NewDated.IsEnabled = _writable && _viewDate.HasValue && (!DatedOpen || _editingDated.HasValue);
        NewDated.Content = _viewDate is { } date && _datedDrafts.ContainsKey((date, null)) ? "继续添加录课" : "＋ 添加单次录课";
        var item = SelectedSlot;
        var phase = ExecutionPhase(item);
        bool locked = phase is not (null or "Unknown");
        DatedTarget.Text = item is null ? $"添加单次录课 · {_viewDate:yyyy-MM-dd}" :
            $"{(locked ? "单次录课" : "修改时段")} · {item.Name} · {item.Date:yyyy-MM-dd} {item.Start:HH:mm}–{item.End:HH:mm}";
        bool running = phase is "Starting" or "Recording" or "Paused" or "Finalizing";
        DatedExecution.Visibility = item is null ? Visibility.Collapsed : Visibility.Visible;
        AddSeparate.Visibility = locked ? Visibility.Visible : Visibility.Collapsed;
        AddSeparate.IsEnabled = NewDated.IsEnabled;
        DatedState.Text = phase switch
        {
            null => "尚未执行 · 保存后按新时段安排。",
            "Unknown" when item?.Date > _today => "保存后按新时段安排，届时按学校时间执行。",
            "Unknown" => "执行状态待确认。修改时段不会让已处理的录课再次执行。",
            "Recorded" => "已录制 · 如需再录一次，请添加新时段。",
            "Skipped" => "已跳过 · 另加一次会保留原来的跳过记录。",
            _ when running => $"{FixedPhaseLabel(phase)} · 本场时间已锁定。另加一次不会停止本场。",
            _ => "本场已处理，不会自动重录。请先核对录制记录。"
        };
        if (locked && _pickingTime is not null) CloseDatedTime();
        if (running && _deletingDated is not null) CancelDatedDelete();
        DatedName.IsEnabled = DatedStart.IsEnabled = DatedEnd.IsEnabled = PickStart.IsEnabled = PickEnd.IsEnabled =
            CanEditDated && !locked && _deletingDated is null;
        SaveDated.Content = item is null ? "添加录课" : "保存修改";
        SaveDated.IsEnabled = CanEditDated && !locked && _pickingTime is null && _deletingDated is null;
        DeleteDated.Visibility = item is null ? Visibility.Collapsed : Visibility.Visible;
        DeleteDated.IsEnabled = CanEditDated && !running && item is not null && _pickingTime is null;
        ConfirmDatedDelete.IsEnabled = CanEditDated && _deletingDated.HasValue && _deletingDated == item?.Id;
    }

    private void NewDatedClicked(object sender, RoutedEventArgs e)
    {
        if (_viewDate is not { } date || !NewDated.IsEnabled) return;
        ParkDatedEditor();
        Plans.SelectedItem = null;
        LoadDatedDraft(date, null);
        DatedEditor.BringIntoView();
        DatedName.Focus();
        DatedName.SelectAll();
    }

    private void CancelDatedClicked(object sender, RoutedEventArgs e)
    {
        CloseDatedEditor();
        Plans.SelectedItem = null;
        RefreshDatedTarget();
        NewDated.Focus();
    }

    private void DatedChanged(object sender, TextChangedEventArgs e)
    {
        if (!_ready || !DatedOpen) return;
        DayFeedback(DatedFeedback, "");
        if (_pickingTime == sender) { CloseDatedTime(); RefreshDatedTarget(); }
    }

    private void PickDatedTime(object sender, RoutedEventArgs e)
    {
        if (!CanEditDated || _deletingDated.HasValue) return;
        var input = sender == PickStart ? DatedStart : DatedEnd;
        if (_pickingTime == input) { CloseDatedTime(); RefreshDatedTarget(); return; }
        _pickingTime = input;
        TimeTarget.Text = sender == PickStart ? "开始时间" : "结束时间";
        DatedHour.ItemsSource ??= Enumerable.Range(0, 24).Select(i => i.ToString("00")).ToArray();
        DatedMinute.ItemsSource ??= Enumerable.Range(0, 60).Select(i => i.ToString("00")).ToArray();
        bool valid = TimeOnly.TryParseExact(input.Text.Trim(), ["HH:mm", "H:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var value);
        DatedHour.SelectedIndex = valid ? value.Hour : -1;
        DatedMinute.SelectedIndex = valid ? value.Minute : -1;
        ApplyDatedTime.IsEnabled = valid;
        DatedTimePicker.Visibility = Visibility.Visible;
        DatedActions.Visibility = Visibility.Collapsed;
        RefreshDatedTarget();
        DatedTimePicker.BringIntoView();
        DatedHour.Focus();
    }

    private void DatedTimeChanged(object sender, SelectionChangedEventArgs e) =>
        ApplyDatedTime.IsEnabled = DatedHour.SelectedIndex >= 0 && DatedMinute.SelectedIndex >= 0;

    private void CloseDatedTime()
    {
        _pickingTime = null;
        DatedActions.Visibility = Visibility.Visible;
        DatedTimePicker.Visibility = Visibility.Collapsed;
    }

    private void CloseDatedTimeClicked(object sender, RoutedEventArgs e)
    {
        var target = _pickingTime;
        CloseDatedTime();
        RefreshDatedTarget();
        target?.Focus();
    }

    private void ApplyDatedTimeClicked(object sender, RoutedEventArgs e)
    {
        if (!CanEditDated || _pickingTime is not { } input || DatedHour.SelectedIndex < 0 || DatedMinute.SelectedIndex < 0) return;
        CloseDatedTimeClicked(sender, e);
        input.Text = $"{DatedHour.SelectedItem}:{DatedMinute.SelectedItem}";
    }

    private void SaveDatedClicked(object sender, RoutedEventArgs e)
    {
        RefreshDatedTarget();
        if (!CanEditDated || !SaveDated.IsEnabled || _viewDate is not { } date) return;
        var editing = _editingDated;
        Guid id = editing ?? Guid.NewGuid();
        if (!ChangeBook(b =>
        {
            if (editing is not null && !b.Dated.Any(d => d.Id == id && d.Date == date))
                throw new InvalidDataException("原时段已变更或删除，请重新选择。");
            var name = DatedName.Text.Trim();
            if (name.Length is 0 or > 80) throw new InvalidDataException("录课名称需填写 1 至 80 个字符。");
            var start = ParseTime(DatedStart.Text);
            var end = ParseTime(DatedEnd.Text);
            if (start >= end) throw new InvalidDataException("结束时间须晚于开始时间，并在同一天。");
            var slot = new DatedRecording(id, name, date, start, end);
            return b with { Dated = editing is null ? [.. b.Dated, slot] : b.Dated.Select(d => d.Id == id ? slot : d).ToArray() };
        }, editing is null ? "已添加单次录课。" : "已保存时段修改。", (text, error) =>
        {
            if (!error && ViewedPause is { } pause)
                DraftFeedback(DatedFeedback, $"{text}{pause}，该时段不录。");
            else DayFeedback(DatedFeedback, text, error);
        })) return;
        _refreshingPlans = true;
        try { SelectSlot(id, date); }
        finally { _refreshingPlans = false; }
        if (SelectedSlot?.Id == id) _editingDated = id;
        else
        {
            CloseDatedEditor();
            DayFeedback(DatedFeedback, "已保存，请刷新课表查看时段。");
        }
        RefreshDatedTarget();
        RefreshDayOverride();
        RefreshSubjectActions();
    }

    private void SelectSlot(Guid id, DateOnly date) =>
        Plans.SelectedItem = Plans.Items.OfType<PlanRow>().FirstOrDefault(row => row.Key == SlotKey(id, date));

    private void DeleteDatedClicked(object sender, RoutedEventArgs e)
    {
        if (!CanEditDated || !DeleteDated.IsEnabled || SelectedSlot is not { } item) return;
        _deletingDated = item.Id;
        DayFeedback(DatedFeedback, "");
        DeleteDatedPrompt.Text = $"删除「{item.Name}」{item.Start:HH:mm}–{item.End:HH:mm}？";
        DatedActions.Visibility = Visibility.Collapsed;
        DatedDeleteReview.Visibility = Visibility.Visible;
        RefreshDatedTarget();
        KeepDated.Focus();
    }

    private void CancelDatedDelete()
    {
        _deletingDated = null;
        DatedActions.Visibility = Visibility.Visible;
        DatedDeleteReview.Visibility = Visibility.Collapsed;
    }

    private void KeepDatedClicked(object sender, RoutedEventArgs e)
    {
        CancelDatedDelete();
        RefreshDatedTarget();
        DeleteDated.Focus();
    }

    private void ConfirmDatedDeleteClicked(object sender, RoutedEventArgs e)
    {
        if (!DayEditors.IsEnabled || !CanEditDated || SelectedSlot is not { } item || _deletingDated != item.Id) return;
        CancelDatedDelete();
        RefreshDatedTarget();
        if (!ChangeBook(b => b with { Dated = b.Dated.Where(d => d.Id != item.Id).ToArray() },
            "单日固定时段已删除。", (text, error) => DayFeedback(DatedFeedback, text, error))) return;
        RefreshDatedTarget();
        NewDated.Focus();
    }
}
