using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using NPEduTools.Contracts;
using NPEduTools.Core;

namespace NPEduTools.App;

public partial class StudySeatingUploadWindow : Window
{
    private readonly string _pipe;
    private readonly CancellationTokenSource _lifetime = new();
    private StudySeatingUploadState? _scope;
    private StudySeatingUploadState? _target;
    private StudySeatingDraft? _draft;
    private StudySeatingUploadCommand? _command;
    private CancellationTokenSource? _scopeRead;
    private long _viewGeneration;
    private bool _wideLayout;
    private sealed record InspectionBookmark(StudySeatingUploadState Scope, string DraftHash,
        SeatingViewer.ViewPosition Position, UIElement? Focus);
    private InspectionBookmark? _interruptedInspection;
    private bool _bindingVerified;
    private bool _reloadAfterOperation;
    // A refused retry retires the command, but cannot settle the original upload.
    private enum UploadRecovery { None, RetryOriginal, RecheckVersion }
    private UploadRecovery _recovery;
    private bool RetryOriginal => _recovery == UploadRecovery.RetryOriginal;
    private bool _busy, _closed, _dismissed;
    internal Action? ReturnToSchool { get; init; }
    internal Action<bool>? WriteStateChanged { get; init; }
    internal bool IsWriting { get; private set; }
    private bool Embedded => ReturnToSchool is not null;

    public StudySeatingUploadWindow(string pipe)
    {
        _pipe = pipe;
        InitializeComponent();
        DesktopDialogSizing.Attach(this, pipe);
        Loaded += async (_, _) => { if (!Embedded) await RefreshAsync(); };
        Closing += (_, e) => { if ((_busy || _scopeRead is not null) && !_dismissed) e.Cancel = true; };
        Closed += (_, _) =>
        {
            _closed = true;
            _lifetime.Cancel();
            RemoveTransfer();
            ClearDraft();
            _lifetime.Dispose();
        };
    }

    public void Dismiss()
    {
        if (_closed) return;
        _dismissed = true;
        _lifetime.Cancel();
        Close();
    }

    private void RemoveTransfer()
    {
        if (_command is { } command) StudySeatingTransfer.Delete(_pipe, command.UploadId);
        _command = null;
    }

    private void SeatingLayoutChanged(object sender, SizeChangedEventArgs args)
    {
        const double minimumContentWidth = 750;
        const double minimumWorkspaceWidth = 930;
        bool wide = args.NewSize.Width >= minimumContentWidth &&
            (!Embedded || WorkspacePanel.DialogOwner(this).ActualWidth >= minimumWorkspaceWidth);
        PreviewFrame.Height = wide ? Math.Clamp(args.NewSize.Height - 188, 260, 480) : 120;
        if (wide == _wideLayout) return;
        _wideLayout = wide;
        SeatingLayout.ColumnDefinitions[1].Width = wide ? new GridLength(356) : GridLength.Auto;
        Grid.SetColumn(SeatingForm, wide ? 1 : 0);
        // Keep the target and confirmation together when the preview takes the full left column.
        bool restoreFocus = InspectDraft.IsKeyboardFocused;
        if (wide)
        {
            SeatingForm.Children.Remove(SeatingPreviewPane);
            SeatingLayout.Children.Add(SeatingPreviewPane);
        }
        else
        {
            SeatingLayout.Children.Remove(SeatingPreviewPane);
            SeatingForm.Children.Insert(1, SeatingPreviewPane);
        }
        if (restoreFocus) InspectDraft.Focus();
        SeatingPreviewPane.Margin = new Thickness(0, 0, wide ? 12 : 0, 10);
    }

    private void UpdateButtons()
    {
        bool idle = !_closed && !_busy && _scopeRead is null;
        bool verifyClass = Embedded && !_bindingVerified;
        InspectDraft.IsEnabled = idle && Preview.Source is not null;
        ChooseImage.IsEnabled = idle && !RetryOriginal && !verifyClass;
        ChooseImage.Content = _draft is null ? "选择图片" : "更换图片";
        if (Embedded)
        {
            bool checking = _scopeRead is not null;
            RefreshScope.Content = checking ? "正在核对…" : verifyClass ? "重新核对班级" : "核对当前版本";
            RefreshScope.Visibility = RetryOriginal && !verifyClass ? Visibility.Collapsed : Visibility.Visible;
            RefreshScope.SetResourceReference(StyleProperty, !checking && (verifyClass || _scope is null && _draft is not null)
                ? "TeacherPrimary" : "TeacherQuiet");
            UploadActions.Visibility = verifyClass ? Visibility.Collapsed : Visibility.Visible;
            ChooseImage.Visibility = RetryOriginal ? Visibility.Collapsed : Visibility.Visible;
            ChooseImage.SetResourceReference(StyleProperty, ChooseImage.IsEnabled && _draft is null &&
                FinishButton.Visibility != Visibility.Visible ? "TeacherPrimary" : "TeacherButton");
            SaveImage.Visibility = _draft is null ? Visibility.Collapsed : Visibility.Visible;
            if (FinishButton.Visibility != Visibility.Visible)
                EmptyDraft.Text = verifyClass ? "核对班级后显示预览" : "尚未选择座位表图片";
        }
        RefreshScope.IsEnabled = idle && (!RetryOriginal || verifyClass);
        SaveImage.IsEnabled = idle && _draft is not null && _scope is not null && !verifyClass;
        SaveImage.Content = RetryOriginal ? "重试本次上传" : _scope?.Revision > 0 ? "确认替换" : "确认上传";
    }

    private static string DraftNotice(StudySeatingUploadState scope) => scope.Revision > 0
        ? $"将替换{scope.ClassName}的座位表（当前版本 {scope.Revision}）。请核对图片和班级。"
        : $"将上传到{scope.ClassName}。请核对图片和班级。";

    private void ShowDraftNotice()
    {
        if (Embedded && _recovery == UploadRecovery.RecheckVersion)
        {
            ShowFeedback("上次上传结果未确认", _scope is null
                ? "请先核对当前版本，再决定是否重新上传。"
                : "已核对当前版本。确认后会重新上传这张图片。" + DraftNotice(_scope), "TeacherWarningBrush");
            return;
        }
        ShowFeedback("草稿待确认", _scope is null
            ? "请核对图片，再点击“核对当前版本”确认上传到哪个班级。"
            : DraftNotice(_scope));
    }

    private void ShowFeedback(string heading, string detail, string brush = "TeacherTextBrush")
    {
        ResultHeading.SetResourceReference(TextBlock.ForegroundProperty, brush);
        ResultHeading.Text = heading;
        ResultText.Text = detail;
    }

    private void ShowCompletion(bool saved)
    {
        FinishButton.Visibility = saved ? Visibility.Visible : Visibility.Collapsed;
        SavedMark.Visibility = FinishButton.Visibility;
        EmptyGlyph.Visibility = !saved && Preview.Source is null ? Visibility.Visible : Visibility.Collapsed;
        SaveImage.Visibility = saved ? Visibility.Collapsed : Visibility.Visible;
        EmptyDraft.Text = saved ? "可以选择下一张座位表" : "尚未选择座位表图片";
    }

    private void FinishClicked(object sender, RoutedEventArgs e)
    {
        if (ReturnToSchool is { } back) back();
        else Close();
    }

    internal void WorkspaceVisibilityChanged(bool visible)
    {
        if (_closed) return;
        if (!visible)
        {
            _viewGeneration++;
            var read = _scopeRead;
            _scopeRead = null;
            read?.Cancel();
            _bindingVerified = false;
            ShowCompletion(false);
            ShowDraft(false);
            ScopeText.Text = "当前班级和版本待核对";
            ShowFeedback("等待核对班级", IsWriting ? "正在等待上次上传的结果。" : "核对后可继续操作。");
            UpdateButtons();
            return;
        }
        if (_busy) _reloadAfterOperation = true;
        else _ = RefreshAsync();
    }

    private void ShowDraft(bool show)
    {
        if (!show) CloseInspection(false);
        Preview.Source = show ? _draft?.Preview : null;
        bool visible = Preview.Source is not null;
        EmptyDraft.Visibility = visible ? Visibility.Collapsed : Visibility.Visible;
        DraftRow.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        EmptyGlyph.Visibility = !visible && !SavedMark.IsVisible ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void RememberInspection()
    {
        if (!Inspection.IsVisible || !_bindingVerified || RetryOriginal || _draft is null || _scope is null) return;
        _interruptedInspection = new(_scope, _draft.Hash, DraftViewer.CapturePosition(),
            Inspection.IsKeyboardFocusWithin ? Keyboard.FocusedElement as UIElement : null);
    }

    private async void InspectDraftClicked(object sender, RoutedEventArgs e) => await OpenInspectionAsync();

    private async Task OpenInspectionAsync(InspectionBookmark? resume = null)
    {
        if (_draft is not { } draft || !InspectDraft.IsEnabled || !InspectDraft.IsVisible) return;
        long generation = _viewGeneration;
        _busy = true;
        UpdateButtons();
        try
        {
            // Decode the already normalized upload, never reopen a potentially replaced source file.
            var frame = await Task.Run(() =>
            {
                using var input = new MemoryStream(draft.Png, writable: false);
                var bitmap = BitmapFrame.Create(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                bitmap.Freeze();
                return bitmap;
            });
            if (_closed || generation != _viewGeneration || !ReferenceEquals(draft, _draft) || !InspectDraft.IsVisible) return;
            SeatingScroll.Visibility = Visibility.Collapsed;
            Inspection.Visibility = Visibility.Visible;
            DraftViewer.ShowImage(frame);
            if (resume is not null)
            {
                DraftViewer.RestorePosition(resume.Position);
                if (resume.Focus is { IsVisible: true, IsEnabled: true } focus && focus.Focus()) return;
            }
            CloseInspectionButton.Focus();
        }
        catch (Exception error) when (error is IOException or NotSupportedException or ArgumentException or FileFormatException)
        {
            if (!_closed && generation == _viewGeneration)
                ShowFeedback("暂时无法放大", "原图片和上传状态已保留。", "TeacherErrorBrush");
        }
        finally { OperationFinished(); }
    }

    private void SeatingPageKeys(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && (Embedded || Inspection.IsVisible))
        {
            e.Handled = true;
            if (!e.IsRepeat && !CloseInspection() && !IsWriting) ReturnToSchool?.Invoke();
        }
        else if (Inspection.IsVisible) DraftViewer.HandleKey(e);
    }

    private void CloseInspectionClicked(object sender, RoutedEventArgs e) => CloseInspection();

    internal bool CloseInspection(bool focus = true)
    {
        if (Inspection.Visibility != Visibility.Visible) return false;
        DraftViewer.ShowImage(null);
        Inspection.Visibility = Visibility.Collapsed;
        SeatingScroll.Visibility = Visibility.Visible;
        if (focus && InspectDraft.IsVisible) InspectDraft.Focus();
        return true;
    }

    private void ClearDraft()
    {
        _interruptedInspection = null;
        _draft = null;
        DraftInfo.Text = "";
        ShowDraft(false);
    }

    private async Task<HostResponse> SendAsync(string capability, StudySeatingUploadCommand? command = null,
        CancellationToken readToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, readToken);
        timeout.CancelAfter(16500);
        var request = new HostRequest(1, Guid.NewGuid(), capability, TimeoutMs: 15000, SeatingUpload: command);
        var result = await HostClient.RequestAsync(_pipe, request, timeout.Token);
        if (result.RequestId != request.RequestId || result.Version != 1) throw new InvalidDataException();
        return result;
    }

    private static bool TransportFailure(Exception e) =>
        e is IOException or UnauthorizedAccessException or OperationCanceledException or TimeoutException or JsonException or InvalidDataException;

    private async Task RefreshAsync()
    {
        if (_busy || _scopeRead is not null || _closed || (RetryOriginal && (!Embedded || _bindingVerified))) return;
        var resume = _interruptedInspection;
        _interruptedInspection = null;
        using var read = new CancellationTokenSource();
        _scopeRead = read;
        bool completed = Embedded && _target is { State: "Saved" } && _draft is null;
        if (!RetryOriginal) _scope = null;
        ShowCompletion(false);
        _bindingVerified = false;
        if (Embedded) ShowDraft(false);
        ScopeText.Text = "正在核对班级和版本…";
        ShowFeedback("正在核对上传目标", "核对时不会上传图片。");
        UpdateButtons();
        try
        {
            var response = await SendAsync(Embedded ? "study.seating.upload.status.scoped" : "study.seating.upload.status", readToken: read.Token);
            if (_closed || !ReferenceEquals(_scopeRead, read)) return;
            if (response.Outcome != "Succeeded" || response.SeatingUpload is not { State: "Ready", Revision: >= 0 } state ||
                state.TicketId == Guid.Empty || string.IsNullOrWhiteSpace(state.ClassId) || string.IsNullOrWhiteSpace(state.Version) ||
                Embedded && string.IsNullOrWhiteSpace(state.BindingStamp))
            {
                ShowScopeFailure(Message(response.ErrorCode));
                return;
            }
            bool changed = Embedded && _target is { } target && !SameTarget(target, state);
            bool retiredUpload = _recovery != UploadRecovery.None;
            bool retiredDraft = _draft is not null;
            if (changed)
            {
                ClearDraft();
                _recovery = UploadRecovery.None;
                RemoveTransfer();
            }
            _bindingVerified = true;
            if (RetryOriginal)
            {
                ShowDraft(true);
                ShowPending();
                return;
            }
            if (completed && !changed && _target?.Revision == state.Revision && _target.Version == state.Version)
            {
                ShowSaved(state);
                return;
            }
            _target = state;
            _scope = state;
            ScopeText.Text = state.Revision == 0 ? $"{state.ClassName} · 尚未上传座位表" :
                $"{state.ClassName} · 当前版本 {state.Revision}";
            ShowDraft(true);
            if (changed)
                ShowFeedback("上传目标已变更", (retiredUpload
                    ? "上次上传是否成功仍未确认。本机已停止重试。"
                    : retiredDraft ? "已清除原草稿。"
                    : completed ? "学校已确认上次上传。" : "") + "请为当前班级选择图片。", "TeacherWarningBrush");
            else if (_draft is null)
                ShowFeedback("选择座位表图片", "选择 PNG 或 JPEG 文件，预览后可确认上传。");
            else
                ShowDraftNotice();
        }
        catch (Exception e) when (TransportFailure(e))
        {
            if (!_closed && ReferenceEquals(_scopeRead, read))
                ShowScopeFailure("请检查学校互联是否已连接。");
        }
        finally
        {
            if (ReferenceEquals(_scopeRead, read))
            {
                _scopeRead = null;
                UpdateButtons();
            }
        }
        // A new ticket alone is expected. Never restore across a changed binding, policy or chart.
        if (resume is not null && _bindingVerified && !RetryOriginal && _scope is { } current &&
            SameTarget(resume.Scope, current) && resume.Scope.Version == current.Version &&
            resume.Scope.Revision == current.Revision && resume.Scope.Hash == current.Hash &&
            _draft?.Hash == resume.DraftHash && WorkspacePanel.Visible(this))
            await OpenInspectionAsync(resume);
    }

    private static bool SameTarget(StudySeatingUploadState left, StudySeatingUploadState right) =>
        left.ClassId == right.ClassId && left.BindingStamp == right.BindingStamp;

    private void ShowScopeFailure(string detail)
    {
        ScopeText.Text = "当前班级及版本未确认";
        if (Embedded && _recovery != UploadRecovery.None)
        {
            ShowFeedback("上次上传结果待确认", "请先核对当前班级和版本。" + detail, "TeacherWarningBrush");
            return;
        }
        ShowFeedback("无法核对当前版本", detail, "TeacherWarningBrush");
    }

    private async void ChooseClicked(object sender, RoutedEventArgs e)
    {
        if (!ChooseImage.IsEnabled) return;
        var picker = new OpenFileDialog { Title = "选择自习座位表", Filter = "座位表图片|*.png;*.jpg;*.jpeg", CheckFileExists = true };
        long generation = _viewGeneration;
        if (picker.ShowDialog(WorkspacePanel.DialogOwner(this)) == true && generation == _viewGeneration)
            await LoadDraftAsync(picker.FileName);
    }

    internal async Task LoadDraftAsync(string path)
    {
        if (_busy || _scopeRead is not null || RetryOriginal || _closed || (Embedded && !_bindingVerified)) return;
        long generation = _viewGeneration;
        _busy = true;
        ShowCompletion(false);
        ShowFeedback("正在读取图片", "正在为所选文件生成预览。");
        UpdateButtons();
        try
        {
            var draft = await StudySeatingImage.LoadAsync(path);
            if (_closed || generation != _viewGeneration) return;
            RemoveTransfer();
            _draft = draft;
            DraftInfo.Text = $"{draft.Width} × {draft.Height} · 上传为 PNG · {draft.Png.Length / 1024.0:F0} KiB　{Path.GetFileName(path)}";
            ShowDraft(true);
            if (_scope is null) ScopeText.Text = "当前班级及版本未确认";
            ShowDraftNotice();
        }
        catch (Exception e) when (TransportFailure(e) || e is NotSupportedException or ArgumentException or FileFormatException)
        {
            if (_closed || generation != _viewGeneration) return;
            string detail = e is InvalidDataException ? e.Message : "无法读取图片，请选择完整的 PNG 或 JPEG 文件。";
            if (_draft is not null) detail += " 当前预览仍是上一张图片。";
            ShowFeedback("图片未载入", detail, "TeacherErrorBrush");
        }
        finally { OperationFinished(); }
    }

    private async void RefreshClicked(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async void SaveClicked(object sender, RoutedEventArgs args)
    {
        if (_closed || _busy || Inspection.IsVisible || _scopeRead is not null || _scope is not { } scope || _draft is not { } draft ||
            (Embedded && !_bindingVerified)) return;
        _busy = true;
        IsWriting = true;
        WriteStateChanged?.Invoke(true);
        UpdateButtons();
        if (RetryOriginal) ShowFeedback("正在重试本次上传", "已沿用原申请，正在等待学校确认。");
        else ShowFeedback("正在上传", $"正在提交到{scope.ClassName}，请等待服务器确认。");

        bool sent = false;
        try
        {
            if (_command is null)
            {
                var id = Guid.NewGuid();
                StudySeatingTransfer.Write(_pipe, id, draft.Png);
                _command = new(scope.TicketId, id, scope.Version, scope.Revision, draft.Hash, draft.Png.Length, draft.Width, draft.Height);
                _recovery = UploadRecovery.None;
            }
            sent = true;
            var reply = await SendAsync(Embedded ? "study.seating.upload.scoped" : "study.seating.upload", _command);
            if (_closed) return;
            if (reply.Outcome == "Succeeded" && reply.SeatingUpload is { State: "Saved" } saved &&
                saved.TicketId == scope.TicketId && SameTarget(saved, scope) && saved.Version == scope.Version &&
                saved.Hash == draft.Hash && saved.Revision == scope.Revision + 1)
            {
                _recovery = UploadRecovery.None;
                RemoveTransfer();
                _scope = null;
                _target = saved;
                ClearDraft();
                if (!Embedded || _bindingVerified) ShowSaved(saved);
            }
            else if (reply.ErrorCode is "SEATING_CHANGED" or "POLICY_CHANGED" or "UPLOAD_EXPIRED" or "STUDY_NOT_APPLIED" or
                     "SESSION_SUPERSEDED" or "BINDING_CHANGED" or "AUTH_INVALID" or "INVALID_IMAGE" or "IMAGE_DIMENSIONS" or
                     "IDEMPOTENCY_CONFLICT" or "UnknownCapability" or "SEATING_UPLOAD_UNSUPPORTED" or "STUDY_SEATING_UNSUPPORTED")
            {
                // A refusal on retry only describes this attempt. The first one may have been saved.
                if (RetryOriginal) _recovery = UploadRecovery.RecheckVersion;
                RemoveTransfer();
                _scope = null;
                if (Embedded && !_bindingVerified) return;
                if (_recovery == UploadRecovery.RecheckVersion)
                    ShowFeedback("上次上传结果未确认", "草稿已保留。请先核对本班当前版本，再决定是否重新上传。", "TeacherWarningBrush");
                else
                    ShowFeedback("上传失败", Message(reply.ErrorCode) + " 草稿已保留，请核对当前版本后再确认。", "TeacherErrorBrush");
                if (Embedded && reply.ErrorCode is "BINDING_CHANGED" or "SESSION_SUPERSEDED" or "AUTH_INVALID")
                {
                    _bindingVerified = false;
                    ShowDraft(false);
                }
                ScopeText.Text = "当前班级及版本未确认";
            }
            else ShowPending();
        }
        catch (Exception e) when (TransportFailure(e))
        {
            if (_closed) return;
            if (sent) ShowPending();
            else
            {
                RemoveTransfer();
                ShowFeedback("上传失败", "未能准备本机图片。草稿已保留，可以重试上传。", "TeacherErrorBrush");
            }
        }
        finally
        {
            IsWriting = false;
            if (!_closed) WriteStateChanged?.Invoke(false);
            OperationFinished();
        }
    }

    private void OperationFinished()
    {
        _busy = false;
        UpdateButtons();
        if (_reloadAfterOperation)
        {
            _reloadAfterOperation = false;
            if (WorkspacePanel.Visible(this)) _ = RefreshAsync();
        }
    }

    private void ShowSaved(StudySeatingUploadState saved)
    {
        ShowCompletion(true);
        ScopeText.Text = $"{saved.ClassName} · 已保存版本 {saved.Revision}";
        ShowFeedback("已保存到本班", "学校已保存。新图下载完成后可切换版本，下次打开座位表也会显示新图。", "TeacherSuccessBrush");
    }

    private void ShowPending()
    {
        _recovery = UploadRecovery.RetryOriginal;
        if (Embedded && !_bindingVerified) return;
        if (_scope is { } scope) ScopeText.Text = $"{scope.ClassName} · 提交时版本 {scope.Revision}";
        ShowFeedback("上传结果待确认", "尚未确认学校是否已保存这张图。重试会沿用上次申请。", "TeacherWarningBrush");
    }

    private static string Message(string? code) => code switch
    {
        "SEATING_CHANGED" => "座位表已被另一端更换。",
        "POLICY_CHANGED" or "BINDING_CHANGED" or "SESSION_SUPERSEDED" or "AUTH_INVALID" => "班级绑定或学校安排已变化。",
        "UPLOAD_EXPIRED" => "本次版本核对已过期。",
        "UnknownCapability" or "SEATING_UPLOAD_UNSUPPORTED" or "STUDY_SEATING_UNSUPPORTED" => "当前后台或服务器尚不支持大屏上传，请更新后重试。",
        "INVALID_IMAGE" or "IMAGE_DIMENSIONS" => "图片未通过校验。",
        "IDEMPOTENCY_CONFLICT" => "本次上传与原提交内容不符。",
        _ => "请检查学校互联连接，并确认本班自习设置已应用。"
    };
}
