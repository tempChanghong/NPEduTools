using System.Windows;
using System.Windows.Input;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
namespace NPEduTools.App;
public partial class StudySurface
{
    public event Action? SeatingUploadRequested;
    internal event Action<string>? SeatingRetryRequested;
    private sealed record SeatingDownload(string Key, int Revision, bool Failed);
    private SeatingDownload? _download;
    private BitmapSource? _seatingImage, _pendingSeating;
    private string? _seatingScope, _seatingHash, _pendingSeatingHash;
    private int _seatingRevision, _pendingSeatingRevision;
    private bool _seatingAutomatic, _editingSeating;
    private bool _compactSeating;
    internal StudySeatingUploadWindow? SeatingController { get; private set; }
    private IInputElement? _seatingReturnFocus;
    private bool SeatingOpen => SeatingOverlay.Visibility == Visibility.Visible;
    private readonly NPEduTools.Core.StudySeatingAutoDisplay _autoSeating = new();
    public string? SeatingHash => _seatingHash;
    public int SeatingRevision => _seatingRevision;
    public bool SeatingVisible => SeatingOpen && !_editingSeating && _seatingImage is not null && StageNotice.Visibility != Visibility.Visible && FreshRenderAgeMs is not null;
    public bool HasSeating(string hash, int revision) => _seatingHash == hash && _seatingRevision == revision || _pendingSeatingHash == hash && _pendingSeatingRevision == revision;
    public void SeatingScope(string scope)
    {
        if (_seatingScope == scope) return;
        if (_seatingScope is not null) ClearSeating();
        _seatingScope = scope;
    }
    internal bool TryUseDownloadedSeating(string hash, int revision)
    {
        if (!HasSeating(hash, revision)) return false;
        // If the manifest points back to the displayed chart, retire any superseded switch.
        if (_pendingSeating is not null && _seatingHash == hash && _seatingRevision == revision)
        {
            DiscardPendingSeating();
            _download = null;
            RenderSeating();
        }
        else SetSeatingDownload(null);
        return true;
    }

    internal void SetSeatingDownload(string? key, int revision = 0, bool failed = false)
    {
        SeatingDownload? next = key is null ? null : new(key, revision, failed);
        if (_download == next) return;
        _download = next;
        RenderSeating();
    }

    public void ClearSeating()
    {
        _download = null;
        _seatingImage = _pendingSeating = null; _seatingHash = _pendingSeatingHash = _seatingScope = null; _seatingRevision = _pendingSeatingRevision = 0;
        SeatingUpdate.Text = "";
        // Withdrawal removes the image immediately, but the editor still needs its return page.
        if (_editingSeating && SeatingOpen)
        {
            SeatingViewer.ShowImage(null);
            RenderSeating();
        }
        else HideSeatingOverlay();
    }
    public void ApplySeating(string hash, int revision, BitmapSource image)
    {
        _download = null;
        if (HasSeating(hash, revision)) { RenderSeating(); return; }
        if (SeatingOpen && _seatingImage is not null) {
            _pendingSeating = image; _pendingSeatingHash = hash; _pendingSeatingRevision = revision;
        } else {
            DiscardPendingSeating();
            _seatingImage = image; _seatingHash = hash; _seatingRevision = revision;
            if (SeatingOpen) SeatingViewer.ShowImage(image);
        }
        RenderAutomaticSeating(); RenderSeating(); // A downloaded image opens only inside the initial scheduled seat window.
    }
    private void RenderSeating()
    {
        bool allowed = !_paused && _timeline.Fresh && _timeline.State is { Manual: null, PolicyState: "APPLIED", Phase: "Preparing" or "Active" } && StageNotice.Visibility != Visibility.Visible;
        bool hasImage = _seatingImage is not null;
        bool failed = _download?.Failed == true;
        bool canSwitch = _pendingSeating is not null;
        // Move focus before removing its owner, leaving other readers and the editor alone.
        if (SeatingOpen && !_editingSeating && !_paused && StageNotice.Visibility != Visibility.Visible &&
            (ShowNewSeating.IsKeyboardFocusWithin && (!canSwitch || !allowed) ||
             RetrySeating.IsKeyboardFocusWithin && (!failed || !allowed) ||
             FirstSeating.IsKeyboardFocusWithin && (hasImage || !allowed) ||
             (SeatingMore.IsKeyboardFocusWithin || SeatingMenu.IsKeyboardFocusWithin) && (!hasImage || !allowed)))
            CloseSeating.Focus();
        SeatingButton.IsEnabled = SeatingMore.IsEnabled = UploadSeating.IsEnabled = FirstSeating.IsEnabled = allowed;
        SeatingEmpty.Visibility = hasImage ? Visibility.Collapsed : Visibility.Visible;
        if (!allowed || !hasImage) CloseSeatingMenu(false);
        SeatingViewer.Visibility = SeatingMore.Visibility = hasImage ? Visibility.Visible : Visibility.Collapsed;
        RetrySeating.Visibility = failed ? Visibility.Visible : Visibility.Collapsed;
        RetrySeating.IsEnabled = failed && allowed;
        RetrySeating.SetTarget(failed ? _download?.Key : null);
        // The verified image and the outstanding request have independent lifetimes.
        ShowNewSeating.Visibility = canSwitch ? Visibility.Visible : Visibility.Collapsed;
        ShowNewSeating.IsEnabled = canSwitch && allowed;
        ShowNewSeating.SetTarget(canSwitch ? (_pendingSeatingHash, _pendingSeatingRevision) : null);
        SeatingVersion.Text = hasImage ? $"当前版本 {_seatingRevision}" : "";
        string progress = _download is not { } read ? "" :
            failed ? $"版本 {read.Revision} 获取失败" : $"正在获取版本 {read.Revision}";
        SeatingProgress.Text = hasImage && progress.Length > 0 ? $"{SeatingVersion.Text}  ·  {progress}" :
            hasImage ? SeatingVersion.Text : progress;
        SeatingProgress.Foreground = failed ? SyncWarning : Collecting;
        if (!hasImage)
        {
            SeatingEmptyTitle.Text = _download is null ? "暂无可查看的座位表" : failed ? "座位表获取失败" : "正在获取座位表…";
            SeatingEmptyHint.Text = _download is null ? "可上传本班座位表，选择图片后还能放大核对。" :
                failed ? "稍后会自动重试，也可以点上方的“重试”。" : "获取完成后会在这里显示。";
        }
        System.Windows.Automation.AutomationProperties.SetName(RetrySeating, failed ? $"重新获取座位表版本 {_download!.Revision}" : "");
        UpdateVersionAction();
        UpdateSeatingEditor();
        SeatingStatus.Text = _download is not null ? progress : !hasImage ? (allowed ? "可上传" : "暂不可用") :
            _pendingSeating is not null ? $"版本 {_pendingSeatingRevision} 已就绪" : $"版本 {_seatingRevision}";
    }
    private void OpenSeatingClicked(object sender, RoutedEventArgs e)
    {
        if (SeatingOpen || !SeatingButton.IsEnabled) return;
        _autoSeating.ManualChoice(); _seatingAutomatic = false;
        ShowSeatingView();
    }
    private void ShowSeatingView()
    {
        if (!ReaderOpen && StudyOverview.IsKeyboardFocusWithin) _seatingReturnFocus = Keyboard.FocusedElement;
        CancelHold();
        SeatingViewer.ShowImage(_seatingImage);
        SeatingOverlay.Visibility = Visibility.Visible;
        UpdateOverviewInput();
        FocusOpenSeating(entering: true);
    }
    private void FocusOpenSeating(bool entering = false)
    {
        if (!_paused && !_editingSeating && SeatingOverlay.IsVisible && StageNotice.Visibility != Visibility.Visible &&
            (entering || !SeatingOverlay.IsKeyboardFocusWithin))
            CloseSeating.Focus();
    }
    private void RenderAutomaticSeating()
    {
        if (_timeline.State is not { } state) return;
        bool wanted = !_paused && _timeline.Fresh && _autoSeating.WantsImage(state);
        if (state is not { Manual: null, PolicyState: "APPLIED", Phase: "Preparing" or "Active" })
        {
            if (SeatingOpen) CloseSeatingView();
            return;
        }
        if (_seatingAutomatic && !wanted) { _seatingAutomatic = false; CloseSeatingView(); }
        else if (wanted && _seatingImage is not null && !SeatingOpen) {
            _seatingAutomatic = true; ShowSeatingView();
        }
    }
    private void CloseSeatingView()
    {
        _seatingAutomatic = false;
        // A downloaded intermediate revision stays opt-in while a newer one is outstanding.
        if (_download is null) PromotePendingSeating();
        HideSeatingOverlay();
    }
    private void PromotePendingSeating()
    {
        if (_pendingSeating is { } next) { _seatingImage = next; _seatingHash = _pendingSeatingHash; _seatingRevision = _pendingSeatingRevision; }
        DiscardPendingSeating();
    }
    private void DiscardPendingSeating()
    {
        _pendingSeating = null; _pendingSeatingHash = null; _pendingSeatingRevision = 0; SeatingUpdate.Text = "";
    }
    private void HideSeatingOverlay()
    {
        CloseSeatingMenu(false);
        bool wasOpen = SeatingOpen;
        var previous = _seatingReturnFocus;
        _seatingReturnFocus = null;
        SeatingOverlay.Visibility = Visibility.Collapsed;
        SeatingViewer.ShowImage(null);
        UpdateOverviewInput();
        RenderSeating();
        if (wasOpen && !_editingSeating && !_paused && IsVisible && !ReaderOpen && StageNotice.Visibility != Visibility.Visible &&
            (previous is null || !ReferenceEquals(Keyboard.Focus(previous), previous)))
            SeatingButton.Focus();
    }
    private void CloseSeatingClicked(object sender, RoutedEventArgs e) { _autoSeating.ManualChoice(); CloseSeatingView(); }
    private void SeatingHeaderResized(object sender, SizeChangedEventArgs e)
    {
        _compactSeating = e.NewSize.Width < 800;
        SeatingConnection.FontSize = _compactSeating ? 15 : 16;
        SeatingProgress.FontSize = _compactSeating ? 15 : 16;
        SeatingTitle.FontSize = _compactSeating ? 19 : 23;
        SeatingClock.FontSize = _compactSeating ? 24 : 34;
        CloseSeating.Width = _compactSeating ? 92 : 114;
        var header = (Grid)sender;
        header.ColumnDefinitions[2].Width = _compactSeating ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        // Allow a second line for offline status without shifting the map on reconnect.
        header.RowDefinitions[0].MinHeight = e.NewSize.Width < 540 ? 66 : 50;
        UpdateVersionAction();
    }

    private void UpdateVersionAction()
    {
        SeatingUpdate.Text = _pendingSeating is null ? "" : _compactSeating ? $"切换到 {_pendingSeatingRevision}" : $"切换到版本 {_pendingSeatingRevision}";
        string label = _pendingSeating is null ? "" : $"切换到版本 {_pendingSeatingRevision}。{SeatingProgress.Text}";
        ShowNewSeating.ToolTip = _pendingSeating is null ? null : label;
        System.Windows.Automation.AutomationProperties.SetName(ShowNewSeating, label);
    }

    private void SeatingMoreClicked(object sender, RoutedEventArgs e)
    {
        if (SeatingMenu.IsVisible) { CloseSeatingMenu(); return; }
        if (!SeatingMore.IsVisible || !SeatingMore.IsEnabled) return;
        SeatingViewer.IsEnabled = false;
        SeatingMenu.Visibility = Visibility.Visible;
        UploadSeating.Focus();
    }

    private void SeatingMenuOutside(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        CloseSeatingMenu();
    }

    private void CloseSeatingMenu(bool restoreFocus = true)
    {
        if (SeatingMenu.Visibility != Visibility.Visible) return;
        SeatingMenu.Visibility = Visibility.Collapsed;
        SeatingViewer.IsEnabled = true;
        if (restoreFocus) SeatingMore.Focus();
    }

    private void RetrySeatingClicked(object sender, RoutedEventArgs e)
    {
        if (!SeatingOpen || !RetrySeating.IsEnabled || _download is not { Failed: true } failed) return;
        CloseSeatingMenu(false);
        CloseSeating.Focus();
        SeatingRetryRequested?.Invoke(failed.Key);
    }

    private void ShowNewSeatingClicked(object sender, RoutedEventArgs e)
    {
        if (!SeatingOpen || !ShowNewSeating.IsEnabled || !ShowNewSeating.IsVisible || _pendingSeating is null) return;
        CloseSeatingMenu(false);
        CloseSeating.Focus();
        PromotePendingSeating();
        SeatingViewer.ShowImage(_seatingImage);
        RenderSeating();
    }

    private void UploadSeatingClicked(object sender, RoutedEventArgs e)
    {
        if (!SeatingOpen || sender is not Button { IsEnabled: true, IsVisible: true } || _editingSeating) return;
        CloseSeatingMenu(false);
        SeatingUploadRequested?.Invoke();
    }

    internal void OpenSeatingEditor(string pipe, Window owner)
    {
        if (!SeatingOpen || _editingSeating || !UploadSeating.IsEnabled) return;
        _autoSeating.ManualChoice();
        _seatingAutomatic = false;
        if (SeatingController is null)
        {
            var page = new StudySeatingUploadWindow(pipe)
            {
                ReturnToSchool = ReturnFromSeatingEditor,
                WriteStateChanged = writing => SeatingEditorBack.IsEnabled = !writing
            };
            SeatingController = page;
            SeatingEditorHost.Content = new WorkspacePanel(page, owner, page.WorkspaceVisibilityChanged);
        }
        _editingSeating = true;
        StudyBase.IsEnabled = false;
        UpdateSeatingEditor();
    }

    private void UpdateSeatingEditor()
    {
        // Stage notices take priority. Recheck the classroom binding before showing a draft again.
        bool show = _editingSeating && !_paused && _timeline.Fresh && StageNotice.Visibility != Visibility.Visible;
        if (show == (SeatingEditor.Visibility == Visibility.Visible)) return;
        if (!show && _editingSeating && !_paused) SeatingController?.RememberInspection();
        SeatingEditor.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show) SeatingEditorBack.Focus();
    }

    private void SeatingEditorBackClicked(object sender, RoutedEventArgs e) => ReturnFromSeatingEditor();

    private void ReturnFromSeatingEditor()
    {
        if (!_editingSeating || SeatingController?.IsWriting == true) return;
        _editingSeating = false;
        UpdateSeatingEditor();
        StudyBase.IsEnabled = true;
        if (!SeatingOpen && ReaderOpen) { RefreshReadingInput(); return; }
        if (SeatingMore.IsVisible && SeatingMore.Focus()) return;
        if (FirstSeating.IsVisible && FirstSeating.Focus()) return;
        if (SeatingOpen) CloseSeating.Focus();
        else SeatingButton.Focus();
    }

    internal void DismissSeatingEditor()
    {
        if (SeatingController is not { } page) return;
        _editingSeating = false;
        SeatingController = null;
        SeatingEditor.Visibility = Visibility.Collapsed;
        SeatingEditorHost.Content = null;
        page.Dismiss();
        StudyBase.IsEnabled = true;
        SeatingEditorBack.IsEnabled = true;
        if (ReaderOpen) RefreshReadingInput();
    }
}
