using System.Windows;
using System.Windows.Input;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
namespace NPEduTools.App;
public partial class StudySurface
{
    public event Action? SeatingUploadRequested;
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
    public void ClearSeating()
    {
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
        if (HasSeating(hash, revision)) return;
        if (SeatingOpen && _seatingImage is not null) {
            _pendingSeating = image; _pendingSeatingHash = hash; _pendingSeatingRevision = revision;
        } else {
            _seatingImage = image; _seatingHash = hash; _seatingRevision = revision;
            if (SeatingOpen) SeatingViewer.ShowImage(image);
        }
        RenderAutomaticSeating(); RenderSeating(); // A downloaded image opens only inside the initial scheduled seat window.
    }
    private void RenderSeating()
    {
        bool allowed = !_paused && _timeline.Fresh && _timeline.State is { Manual: null, PolicyState: "APPLIED", Phase: "Preparing" or "Active" } && StageNotice.Visibility != Visibility.Visible;
        SeatingButton.IsEnabled = SeatingMore.IsEnabled = UploadSeating.IsEnabled = FirstSeating.IsEnabled = ShowNewSeating.IsEnabled = allowed;
        bool hasImage = _seatingImage is not null;
        SeatingEmpty.Visibility = hasImage ? Visibility.Collapsed : Visibility.Visible;
        if (!allowed || !hasImage) CloseSeatingMenu(false);
        SeatingViewer.Visibility = SeatingMore.Visibility = hasImage ? Visibility.Visible : Visibility.Collapsed;
        ShowNewSeating.Visibility = _pendingSeating is null ? Visibility.Collapsed : Visibility.Visible;
        SeatingVersion.Text = $"当前版本 {_seatingRevision}";
        UpdateVersionAction();
        UpdateSeatingEditor();
        SeatingStatus.Text = _seatingImage is null ? (allowed ? "可上传" : "暂不可用") : _pendingSeating is not null ? "新版已就绪" : $"版本 {_seatingRevision}";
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
        PromotePendingSeating();
        HideSeatingOverlay();
    }
    private void PromotePendingSeating()
    {
        if (_pendingSeating is { } next) { _seatingImage = next; _seatingHash = _pendingSeatingHash; _seatingRevision = _pendingSeatingRevision; }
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
        Grid.SetColumnSpan(SeatingSync, _compactSeating ? 2 : 1);
        Grid.SetRowSpan(ShowNewSeating, _compactSeating ? 1 : 2);
        SeatingConnection.FontSize = _compactSeating ? 15 : 16;
        SeatingTitleRow.MinHeight = _compactSeating ? 50 : 0;
        SeatingTitle.FontSize = _compactSeating ? 19 : 25;
        SeatingClock.FontSize = _compactSeating ? 24 : 34;
        CloseSeating.Width = _compactSeating ? 92 : 114;
        ((Grid)sender).ColumnDefinitions[2].Width = _compactSeating ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        UpdateVersionAction();
    }

    private void UpdateVersionAction()
    {
        SeatingUpdate.Text = _pendingSeating is null ? "" : _compactSeating ? "切换新版" : $"切换到版本 {_pendingSeatingRevision}";
        if (_pendingSeating is not null)
        {
            string label = $"当前版本 {_seatingRevision}，切换到版本 {_pendingSeatingRevision}。下次打开会显示新图。";
            ShowNewSeating.ToolTip = label;
            System.Windows.Automation.AutomationProperties.SetName(ShowNewSeating, label);
        }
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

    private void ShowNewSeatingClicked(object sender, RoutedEventArgs e)
    {
        if (!SeatingOpen || !ShowNewSeating.IsEnabled || _pendingSeating is null) return;
        CloseSeatingMenu(false);
        PromotePendingSeating();
        SeatingViewer.ShowImage(_seatingImage);
        RenderSeating();
        CloseSeating.Focus();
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
