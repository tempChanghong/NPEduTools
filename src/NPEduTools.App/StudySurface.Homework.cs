using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using NPEduTools.Contracts;
using NPEduTools.Core;

namespace NPEduTools.App;

public partial class StudySurface
{
    private const double OverviewBodySize = 32;
    private StudyHomeworkPager _pager = null!;
    private StudyHomeworkPage[] _pages = [new(false, [])];
    private sealed record PreparedHomework(string Id, StudyHomeworkSnapshot Snapshot, StudyHomeworkPage[] Pages);
    private StudyHomeworkSnapshot? _overviewHomework;
    private PreparedHomework? _pendingHomework;
    private CancellationTokenSource? _overviewPreparation;
    private bool _overviewPreparationFailed;
    private string? _loadedHomework, _latestHomework;
    private (Guid? Display, Guid? ManualSession, string? Version, string? SourceVersion, DateTime? Date) _homeworkScope;
    private string? _homeworkStatus;
    private int _drawnPage = -1;
    private HomeworkReaderView.Bookmark? _readerBookmark;
    private bool UsingCachedHomework => !_timeline.Fresh || _timeline.State?.Reason == "OFFLINE_CONTINUING";
    private PreparedHomework? ReadyHomework =>
        !_paused && !UsingCachedHomework && _pendingHomework is { } pending &&
        _timeline.State is { Homework.State: "READY" } state && HomeworkAuthorized(state) &&
        state.Homework.SnapshotId == pending.Id ? pending : null;

    private void InitializeHomework()
    {
        _pager = new(_time);
        Previous.Click += (_, _) => ChangeHomework(-1);
        Next.Click += (_, _) => ChangeHomework(1);
        ReaderBody.ReadingChanged += (_, _) => UpdateReaderControls();
    }

    // Valid only while the same overview page and snapshot are on screen. Preview navigation never writes here.
    private void SetReaderBookmark(HomeworkReaderView.Bookmark? bookmark)
    {
        if (_readerBookmark is null && bookmark is null) return;
        var items = bookmark is not null && _overviewHomework is { } snapshot
            ? snapshot.Items.Where(StudyHomeworkPages.IsDisplayable).ToArray() : [];
        int index = bookmark is null ? -1 : Array.FindIndex(items, i => i.Id == bookmark.Position.ItemId);
        var item = index < 0 ? null : items[index];
        _readerBookmark = item is null ? null : bookmark;
        string title = "";
        string description = "";
        if (item is not null)
        {
            string name = item.Title.Trim().ReplaceLineEndings(" ");
            bool duplicate = items.Any(other => other.Id != item.Id && other.Title.Trim() == item.Title.Trim());
            string label = name.Length == 0 ? item.Subject : name;
            title = duplicate ? $"第{index + 1}项 · {label}" : label;
            description = name.Length == 0 ? title : $"{item.Subject} · {title}";
        }
        OpenHomeworkLabel.Text = item is null ? "放大作业" : "继续阅读";
        ResumeHomeworkTitle.Text = title;
        ResumeHomeworkTitle.Visibility = item is null ? Visibility.Collapsed : Visibility.Visible;
        OpenHomeworkReader.ToolTip = item is null ? null : description;
        System.Windows.Automation.AutomationProperties.SetName(OpenHomeworkReader,
            item is null ? "放大作业" : $"继续阅读，{description}");
    }

    private void ChangeHomework(int delta)
    {
        if (_paused || ReaderOpen || ReaderCovered) return;
        SetReaderBookmark(null);
        _pager.Change(delta);
        _drawnPage = -1;
        Render();
    }
    public void ApplyHomework(string snapshotId, StudyHomeworkSnapshot snapshot)
    {
        if (_paused || _timeline.State is not { } state || snapshot.Version != (state.Manual is null?state.Version:state.Homework?.Version) || snapshot.Date != state.SchoolNow?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ||
            !HomeworkAuthorized(state) || state.Homework is not { State: "READY" } homework || homework.SnapshotId != snapshotId) return;
        if (_latestHomework == snapshotId) return;
        DiscardPendingHomework();
        _latestHomework = snapshotId;
        if (_loadedHomework == snapshotId) { Render(); return; }
        if (snapshot.Items.Count > 48 || snapshot.Items.Sum(item => item.Content.Length + item.Title.Length) > 8192)
        {
            _overviewPreparation = new();
            _drawnPage = -1;
            _ = PrepareOverviewAsync(snapshotId, snapshot, FontFamily.Source, _overviewPreparation);
        }
        else
        {
            PrepareHomework(new(snapshotId, snapshot, BuildOverviewPages(snapshot, FontFamily.Source)));
        }
        Render();
    }
    private void DiscardPendingHomework()
    {
        ShowHomeworkUpdate.SetTarget(null);
        ReaderUpdate.SetTarget(null);
        ReaderLatest.SetTarget(null);
        ShowReaderUpdate.SetTarget(null);
        var pending = _overviewPreparation;
        _overviewPreparation = null;
        pending?.Cancel();
        _pendingHomework = null;
        _overviewPreparationFailed = false;
        _latestHomework = _loadedHomework;
        _drawnPage = -1;
        // Loss of freshness alone keeps the authorized cached preview. Only discard it with its revision.
        ExpireHomeworkPreview();
    }
    private static StudyHomeworkPage[] BuildOverviewPages(StudyHomeworkSnapshot snapshot, string family, CancellationToken token = default)
    {
        var face = new Typeface(HomeworkReadingText.ResolveFamily(family), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        var culture = CultureInfo.GetCultureInfo("zh-CN");
        return StudyHomeworkPages.Build(snapshot.Items, (text, width) =>
            new FormattedText(text, culture, FlowDirection.LeftToRight, face, OverviewBodySize, Brushes.White, 1) { MaxTextWidth = width }.Height, token);
    }
    private async Task PrepareOverviewAsync(string snapshotId, StudyHomeworkSnapshot snapshot, string family, CancellationTokenSource pending)
    {
        var token = pending.Token;
        try
        {
            var pages = await Task.Run(() => BuildOverviewPages(snapshot, family, token), token).ConfigureAwait(false);
            await Dispatcher.InvokeAsync(() =>
            {
                if (!ReferenceEquals(_overviewPreparation, pending)) return;
                _overviewPreparation = null;
                PrepareHomework(new(snapshotId, snapshot, pages));
                Render();
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || Dispatcher.HasShutdownStarted) { }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.IO.FileFormatException)
        {
            await Dispatcher.InvokeAsync(() =>
            {
                if (!ReferenceEquals(_overviewPreparation, pending)) return;
                _overviewPreparation = null; _pendingHomework = null; _overviewPreparationFailed = true;
                _drawnPage = -1;
                Render();
            });
        }
        finally { pending.Dispose(); }
    }
    private void PrepareHomework(PreparedHomework update)
    {
        if (_loadedHomework is null || _pages.All(page => page.Items.Count == 0)) CommitHomework(update);
        else _pendingHomework = update;
    }

    private void CommitHomework(PreparedHomework update, HomeworkReadingPosition? anchor = null)
    {
        _pages = update.Pages;
        SetReaderBookmark(null);
        _pendingHomework = null;
        _overviewHomework = update.Snapshot;
        _loadedHomework = update.Id; _pager.Reset(_pages.Length); _drawnPage = -1;
        if (anchor is { } position)
        {
            int page = Array.FindLastIndex(_pages, page => page.Items.Any(part =>
                part.Item.Id == position.ItemId && part.StartOffset <= position.Offset));
            if (page > 0) _pager.Change(page);
        }
    }

    private void ShowHomeworkUpdateClicked(object sender, RoutedEventArgs e)
    {
        if (ReaderCovered || PickerOpen || ReadyHomework is not { } update) return;

        HomeworkReadingPosition? anchor;
        if (sender == ShowReaderUpdate)
        {
            if (!ReaderAcceptsInput || !Equals(ShowReaderUpdate.Target, update.Id) ||
                !ReferenceEquals(_readingSnapshot, update.Snapshot) || !CanShowPreview) return;
            anchor = ReaderBody.Position;
            CloseReader(false);
        }
        else
        {
            if (ReaderOpen || !ShowHomeworkUpdate.IsEnabled) return;
            var first = _pages[_pager.Page].Items.FirstOrDefault();
            anchor = first is null ? null : HomeworkReadingPositionResolver.Resolve(_overviewHomework, update.Snapshot,
                new HomeworkReadingPosition(first.Item.Id, first.StartOffset));
        }
        CommitHomework(update, anchor);
        Render();
        FocusHomeworkOverview();
    }
    private static bool HomeworkAuthorized(StudyHostState state) =>
        state is { PolicyState: "APPLIED", Phase: "Preparing" or "Active" } && state.Settings?.Homework.Enabled != false;

    private void RenderHomework(StudyHostState state, bool fresh)
    {
        bool readerHadFocus = ReadingInput.IsKeyboardFocusWithin;
        bool entryHadFocus = OpenHomeworkReader.IsKeyboardFocused;
        bool updateHadFocus = ShowHomeworkUpdate.IsKeyboardFocused;
        bool pagingHadFocus = Previous.IsKeyboardFocused || Next.IsKeyboardFocused;
        // A school source-policy change revokes old homework even while a
        // manual session retains its own independent version and reading timer.
        var scope = (Display: state.Display?.InstanceId, ManualSession: state.Manual?.SessionId, Version: state.Version,
            SourceVersion: state.Homework?.Version, Date: state.SchoolNow?.Date);
        string status = state.Settings?.Homework.Enabled == false ? "DISABLED" : state.Homework?.State ?? "WAITING";
        bool authorized = HomeworkAuthorized(state) && status == "READY";
        if (_homeworkScope != scope || !authorized && _latestHomework is not null)
        {
            if (_homeworkScope.Display != scope.Display || _homeworkScope.ManualSession != scope.ManualSession)
                _readingLayout = HomeworkReadingLayout.Fit;
            CloseReader(false);
            DiscardPendingHomework();
            _homeworkScope = scope; _loadedHomework = _latestHomework = null;
            _overviewHomework = null; SetReaderBookmark(null);
            _pages = [new(false, [])]; _pager.Reset(1); _drawnPage = -1;
        }
        else if (_latestHomework != _loadedHomework && _latestHomework != state.Homework?.SnapshotId)
        {
            // The Host can announce another revision before its chunks arrive.
            // Keep the page being read, but never offer or rotate to the superseded update.
            DiscardPendingHomework();
        }
        string visibleStatus = !fresh && status is "READY" or "WAITING" ? "STALE" : status;
        if (_homeworkStatus != visibleStatus && _pages[_pager.Page].Items.Count == 0) _drawnPage = -1;
        _homeworkStatus = visibleStatus;
        _pager.Configure(state.Settings?.Homework.RotationSeconds ?? 60);
        var ready = ReadyHomework;
        bool rotating = fresh && authorized && _loadedHomework is not null && !ReaderCovered && !ReaderOpen &&
            !Previous.IsPressed && !Next.IsPressed && !ShowHomeworkUpdate.IsPressed;
        if (_pager.Advance(rotating, ready is not null))
        {
            if (ready is not null)
            {
                CommitHomework(ready);
                ready = null;
            }
            SetReaderBookmark(null);
            _drawnPage = -1;
        }
        WorkUpdateLabel.Text = UsingCachedHomework && _loadedHomework is not null ? "正在显示上次同步的作业" :
            ready is not null ? "有新作业，将自动更新" :
            _overviewPreparation is not null && _loadedHomework is not null ? "正在排版新版作业…" :
            _overviewPreparationFailed && _loadedHomework is not null ? "新版暂时无法排版" : "";
        ShowHomeworkUpdate.SetTarget(ready?.Id);
        ShowHomeworkUpdate.Visibility = ready is not null ? Visibility.Visible : Visibility.Collapsed;
        ShowHomeworkUpdate.IsEnabled = ready is not null && !ReaderCovered && !ReaderOpen;
        Previous.Visibility = Next.Visibility = _pages.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
        PageLabel.Text = _pages.Length > 1 ? $"{_pager.Page + 1} / {_pages.Length}" : "";
        RotationLabel.Text = _pages.Length > 1 ? $"每 {_pager.IntervalSeconds} 秒轮换" : "";
        OpenHomeworkReader.IsEnabled = authorized && !ReaderCovered && _pages[_pager.Page].Items.Count > 0;
        if (!ReaderOpen && (readerHadFocus || entryHadFocus && !OpenHomeworkReader.IsEnabled ||
            updateHadFocus && !ShowHomeworkUpdate.IsEnabled || pagingHadFocus && _pages.Length <= 1))
            FocusHomeworkOverview();
        UpdateReaderControls();
        if (_drawnPage == _pager.Page) return;
        _drawnPage = _pager.Page; HomeworkGrid.Children.Clear();
        var page = _pages[_pager.Page];
        HomeworkGrid.ColumnDefinitions.Clear();
        for (int i = 0; i < (page.Wide ? 2 : 3); i++) HomeworkGrid.ColumnDefinitions.Add(new());
        if (page.Items.Count == 0)
        {
            string message = visibleStatus switch
            {
                "DISABLED" => "学校未启用作业展示",
                "UNSUPPORTED" => "服务器尚未支持自习作业",
                "UNAVAILABLE" => "今日作业暂不可用",
                "STALE" => "作业待同步",
                _ when _overviewPreparation is not null => "正在排版今日作业…",
                _ when _overviewPreparationFailed => "今日作业暂时无法排版",
                _ => _loadedHomework is null ? "今日作业待同步" : "今日暂无作业"
            };
            var label = new TextBlock { Text = message, FontSize = OverviewBodySize,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            label.SetResourceReference(TextBlock.ForegroundProperty, "StudyStatusMuted");
            Grid.SetRowSpan(label, 2); Grid.SetColumnSpan(label, page.Wide ? 2 : 3); HomeworkGrid.Children.Add(label); return;
        }
        for (int i = 0; i < page.Items.Count; i++)
        {
            var part = page.Items[i];
            var stack = new StackPanel { Margin = new(0, 0, 32, 10) };
            var heading = new TextBlock { Text = part.Item.Subject + (part.Parts > 1 ? $" · {part.Part}/{part.Parts}" : ""), FontSize = 28,
                FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
            heading.SetResourceReference(TextBlock.ForegroundProperty, "StudyMint");
            stack.Children.Add(heading);
            string sources = string.Join(" · ", part.Item.Sources.Select(source => source.Name));
            var attribution = new TextBlock { Text = sources, ToolTip = sources, FontSize = 19,
                TextTrimming = TextTrimming.CharacterEllipsis, Margin = new(0, 3, 0, 7) };
            attribution.SetResourceReference(TextBlock.ForegroundProperty, "StudyStatusMuted");
            stack.Children.Add(attribution);
            stack.Children.Add(new TextBlock { Text = part.Text, FontSize = OverviewBodySize, HorizontalAlignment = HorizontalAlignment.Left, FontWeight = FontWeights.Normal,
                TextWrapping = TextWrapping.Wrap, Width = page.Wide ? StudyHomeworkPages.WideWidth : StudyHomeworkPages.CompactWidth });
            Grid.SetColumn(stack, page.Wide ? i : i % 3); Grid.SetRow(stack, page.Wide || page.Tall ? 0 : i / 3);
            if (page.Wide || page.Tall) Grid.SetRowSpan(stack, 2);
            HomeworkGrid.Children.Add(stack);
        }
    }
}
