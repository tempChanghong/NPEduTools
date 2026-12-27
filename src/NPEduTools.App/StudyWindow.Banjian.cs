using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Windows.Interop;
using NPEduTools.Contracts;

namespace NPEduTools.App;

public sealed partial class StudyWindow
{
    private const int BanjianMessageLimit = 2 * 1024 * 1024;
    private const int BanjianMinimumWidth = 420;
    private const int BanjianMinimumHeight = 280;
    private const string BanjianWindowTitle = "班笺 · 自习";
    private const int GwlexStyle = -20;
    private const int WsExTopmost = 0x00000008;
    private const int HwndTopmost = -1;
    private const int HwndNotTopmost = -2;
    private const int SwRestore = 9;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;
    private static readonly JsonSerializerOptions BanjianJson = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private Process? _banjianProcess;
    private nint _banjianWindow;
    private StudyBanjianOpen? _banjianTarget;
    private CancellationTokenSource? _banjianOpening;
    private BanjianPlacement? _banjianPlacement;
    private Guid? _banjianPermit;
    private object? _checkingBanjianPermit;
    private Task _permitRefresh = Task.CompletedTask;
    private Process? _pendingBorrow;
    private long _banjianPermitChecked;
    private long _banjianStarted;
    private bool _banjianEditMode;
    private Task _banjianClosing = Task.CompletedTask;
    private Process? _borrowedBanjianProcess;
    private nint _borrowedBanjianWindow;
    private bool _borrowedWasTopmost;

    private StudyBanjianOpen? CurrentBanjianTarget()
    {
        var target = !_shutdown && IsVisible && WindowState != System.Windows.WindowState.Minimized && _surface.CanOpenBanjian
            ? BanjianTarget(_state)
            : null;
        return _banjianEditMode && target is { } active ? active with { SnapshotId = null } : target;
    }

    private StudyBanjianOpen? BanjianTarget(StudyHostState? state)
    {
        if (state is not { Phase: "Active", PolicyState: "APPLIED", ClockReady: true, ProjectionPriority: false,
            SchoolNow: not null, Display: { Available: true, Selected: true } display,
            Version: { } version, Window: { } window }) return null;
        if (_manual ? state.Manual is not { State: "Active", SessionId: not null } : state.Manual is not null) return null;
        return new(display.InstanceId, version, window, state.Manual?.SessionId,
            state.Settings?.Homework.Enabled == true && state.Homework is { State: "READY" } homework ? homework.SnapshotId : null);
    }

    private Task OpenBanjianAsync() => OpenBanjianAsync(readOnly: false);

    internal async Task OpenBanjianAsync(bool readOnly)
    {
        if (CurrentBanjianTarget() is not { } target || _banjianOpening is not null) return;
        if (!_banjianClosing.IsCompleted)
        {
            _surface.SetBanjianStatus("班笺正在关闭，请稍后再打开。");
            return;
        }
        if ((_banjianProcess is not null || _borrowedBanjianWindow != 0) && !CanRestoreBanjian(target))
        {
            CloseBanjian();
            _surface.SetBanjianStatus("自习状态已更新，请重新打开班笺。");
            return;
        }
        if (_banjianProcess is { } open)
        {
            nint handle = BanjianWindow(open);
            if (handle != 0) BringBanjianToFront(handle);
            return;
        }
        if (_borrowedBanjianWindow != 0)
        {
            if (BorrowedBanjianAvailable())
            {
                BringBanjianToFront(_borrowedBanjianWindow);
                return;
            }
            CloseBanjian();
        }

        var companion = FindBanjianCompanion();
        bool edit = !readOnly && companion?.SupportsEdit == true;
        if (companion is not null) _surface.SetBanjianEditMode(edit);
        if (!edit && !BanjianHomeworkReady(target)) return;
        StudyBanjianOpen requestTarget = edit ? target with { SnapshotId = null } : target;

        using var opening = new CancellationTokenSource();
        _banjianOpening = opening;
        _banjianTarget = requestTarget;
        _banjianEditMode = edit;
        bool StillOpening() => _banjianOpening == opening && CurrentBanjianTarget() == _banjianTarget;
        try
        {
            var request = BanjianRequest(requestTarget, edit: edit);
            var reply = await AuthorizeBanjianAsync(request, StillOpening, opening.Token);
            if (reply is null || !StillOpening()) return;

            if (edit && reply.RequestId == request.RequestId && reply.ErrorCode == "UnknownCapability")
            {
                // An older Host only knows the read-only capability. Keep the feature
                // usable and only require a homework snapshot for that fallback path.
                edit = false;
                _surface.SetBanjianEditMode(false);
                requestTarget = target;
                _banjianTarget = target;
                _banjianEditMode = false;
                if (!BanjianHomeworkReady(target)) return;
                request = BanjianRequest(target);
                reply = await AuthorizeBanjianAsync(request, StillOpening, opening.Token);
                if (reply is null || !StillOpening()) return;
            }

            if (reply.RequestId != request.RequestId || reply.Outcome != "Succeeded" ||
                reply.StudyBanjianPermit is not { } permit || permit == Guid.Empty ||
                BanjianReplyTarget(reply.Study, edit) != requestTarget)
            {
                _surface.SetBanjianStatus(reply.ErrorCode switch
                {
                    "CLASSROOM_ACTION_DENIED" => "学校已禁止在自习中打开班笺。",
                    "MANAGEMENT_NOT_CONFIGURED" => "本班管理口令尚不可用，请联系学校管理员。",
                    "STUDY_BANJIAN_HOMEWORK_UNAVAILABLE" => "本场作业尚未同步，请稍后打开班笺。",
                    "UnknownCapability" => "后台版本暂不支持受控班笺，可继续使用「放大作业」。",
                    _ => "暂时无法核实本场班笺权限，请重试。"
                });
                return;
            }

            if (companion is not { } companionPath)
            {
                _surface.SetBanjianStatus("本机未安装支持自习阅读的班笺，可继续使用「放大作业」。");
                return;
            }

            // The bytes come from this window's existing, hash-checked Host feed, never
            // from a separately logged-in Banjian profile or another display.
            StudyHomeworkSnapshot? homework = null;
            if (!edit && target.SnapshotId is { } id)
            {
                var source = _state!.Homework!;
                var expectedKey = $"{target.InstanceId}/{source.Version}/{source.Date}/{id}";
                if (_homeworkKey != expectedKey || _homeworkSnapshot is not { } snapshot ||
                    snapshot.Version != source.Version || snapshot.Date != source.Date)
                {
                    _surface.SetBanjianStatus("本场作业正在同步，请稍后打开班笺。");
                    return;
                }
                homework = snapshot;
            }
            if (GetBanjianPlacement() is not { } placement)
            {
                _surface.SetBanjianStatus("当前屏幕空间不足，可继续使用「放大作业」。");
                return;
            }

            var bounds = placement.Bounds;
            string payload;
            if (edit)
            {
                payload = JsonSerializer.Serialize(new StudyEditPayload(requestTarget.InstanceId,
                    bounds.Left, bounds.Top, bounds.Right - bounds.Left, bounds.Bottom - bounds.Top,
                    reply.Study!.SchoolNow!.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)), BanjianJson);
            }
            else
            {
                BanjianAssignment[] assignments = homework?.Items.Select(item =>
                    new BanjianAssignment(item.Id, item.Subject, item.Title, item.Content,
                        string.Join(" · ", item.Sources.Select(source => source.Name).Distinct(StringComparer.Ordinal).Take(2)))).ToArray() ?? [];
                payload = JsonSerializer.Serialize(new BanjianPayload(requestTarget.InstanceId,
                    reply.Study!.SchoolNow!.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    bounds.Left, bounds.Top, bounds.Right - bounds.Left, bounds.Bottom - bounds.Top, assignments), BanjianJson);
            }
            if (Encoding.UTF8.GetByteCount(payload) > BanjianMessageLimit)
            {
                _surface.SetBanjianStatus(edit ? "本场编辑信息超过班笺读取上限，可继续使用「放大作业」。"
                    : "本场作业内容超过班笺读取上限，可继续使用「放大作业」。");
                return;
            }
            _banjianPlacement = placement;
            _banjianPermit = permit;
            _banjianPermitChecked = Stopwatch.GetTimestamp();
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(opening.Token);
            startup.CancelAfter(TimeSpan.FromSeconds(5));
            await StartBanjianAsync(companionPath.Executable, payload, edit, startup.Token);
            if (_banjianOpening == opening && _borrowedBanjianWindow == 0) _surface.SetBanjianStatus(null);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or
            TimeoutException or OperationCanceledException or JsonException or System.ComponentModel.Win32Exception)
        {
            if (_banjianOpening == opening)
            {
                if (_borrowedBanjianWindow != 0) return;
                if (_banjianEditMode && _banjianProcess is { } editProcess && IsBanjianMutexConflict(editProcess))
                {
                    BanjianExited(editProcess);
                    return;
                }
                CloseBanjian();
                if (CurrentBanjianTarget() is not null) _surface.SetBanjianStatus("班笺暂时无法打开，可继续使用「放大作业」。");
            }
        }
        finally
        {
            if (_banjianOpening == opening)
            {
                _banjianOpening = null;
                if (_banjianProcess is null && _borrowedBanjianWindow == 0) CloseBanjian();
            }
        }
    }

    private bool BanjianHomeworkReady(StudyBanjianOpen target)
    {
        if (target.SnapshotId is null && _state!.Settings?.Homework.Enabled == true)
        {
            _surface.SetBanjianStatus(_state.Homework?.State switch
            {
                "UNSUPPORTED" => "学校服务暂不支持读取本场作业。",
                "UNAVAILABLE" => "本场作业暂不可用，请稍后重试。",
                _ => "本场作业正在同步，请稍后打开班笺。"
            });
            return false;
        }
        return true;
    }

    private StudyBanjianOpen? BanjianReplyTarget(StudyHostState? state, bool edit)
    {
        var target = BanjianTarget(state);
        return edit && target is { } active ? active with { SnapshotId = null } : target;
    }

    private async Task<HostResponse?> AuthorizeBanjianAsync(HostRequest request, Func<bool> stillCurrent, CancellationToken cancellation)
    {
        var reply = await SendBanjianRequestAsync(request, cancellation);
        if (!stillCurrent()) return null;
        if (reply.RequestId == request.RequestId && reply.ErrorCode == "MANAGEMENT_REQUIRED")
        {
            var authorized = await NoiseManagementDialog.AuthorizeAsync(this, _pipe, request,
                reportBlocked: _surface.SetBanjianStatus, stillCurrent: stillCurrent);
            if (authorized is null || !stillCurrent()) return null;
            reply = await SendBanjianRequestAsync(authorized, cancellation);
            if (!stillCurrent()) return null;
        }
        return reply;
    }

    private HostRequest BanjianRequest(StudyBanjianOpen target, Guid? permit = null, bool edit = false) =>
        new(Protocol.Version, Guid.NewGuid(),
            edit ? _manual ? "manual.study.banjian.edit" : "study.banjian.edit"
                 : _manual ? "manual.study.banjian" : "study.banjian",
            StudyBanjian: target, StudyBanjianPermit: permit, StudyBanjianLeased: true);

    private async Task<HostResponse> SendBanjianRequestAsync(HostRequest request, CancellationToken cancellation = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(1200));
        return await HostClient.RequestAsync(_pipe, request, deadline.Token);
    }

    private async Task StartBanjianAsync(string executable, string payload, bool edit, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = Path.GetDirectoryName(executable)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            StandardInputEncoding = new UTF8Encoding(false)
        };
        start.ArgumentList.Add(edit ? "--study-edit" : "--study-companion");
        var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the Banjian companion.");
        _banjianProcess = process;
        _banjianStarted = Stopwatch.GetTimestamp();
        process.Exited += (_, _) => Dispatcher.BeginInvoke(new Action(() => BanjianExited(process)));
        process.EnableRaisingEvents = true;
        var input = process.StandardInput;
        input.NewLine = "\n";
        try
        {
            await input.WriteLineAsync(payload.AsMemory(), cancellation);
            await input.FlushAsync(cancellation);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException)
        {
            // Exit 3 means another instance owns the profile. Only the Exited handler
            // may borrow its desktop window, while the original permit is still current.
            if (!(edit && IsBanjianMutexConflict(process))) throw;
        }
    }

    private static bool IsBanjianMutexConflict(Process process)
    {
        try { return process.HasExited && process.ExitCode == 3; }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }

    private bool CanRestoreBanjian(StudyBanjianOpen target) =>
        _banjianPermit is not null && _banjianTarget == target && _banjianPlacement == GetBanjianPlacement();

    private void CheckBanjian()
    {
        if (_banjianTarget is not { } target) return;
        if (CurrentBanjianTarget() != target ||
            _banjianPlacement is { } placement && GetBanjianPlacement() != placement)
        {
            if (CloseBanjian()) _surface.SetBanjianStatus("自习状态已更新，已返回自习。");
            RestoreStudyWindow();
            return;
        }
        if (_borrowedBanjianWindow != 0)
        {
            if (!BorrowedBanjianAvailable())
            {
                if (CloseBanjian()) _surface.SetBanjianStatus("已返回自习。");
                RestoreStudyWindow();
                return;
            }
            if (_banjianPermit is { } borrowedPermit && _borrowedBanjianProcess is { } borrowed &&
                !ReferenceEquals(_checkingBanjianPermit, borrowed) &&
                Stopwatch.GetElapsedTime(_banjianPermitChecked) >= TimeSpan.FromMilliseconds(500))
                _ = CheckBanjianPermitAsync(borrowed, target, borrowedPermit);
            return;
        }
        if (_banjianProcess is not { } process || process.HasExited) return;
        if (BanjianWindow(process) == 0 && Stopwatch.GetElapsedTime(_banjianStarted) > TimeSpan.FromSeconds(10))
        {
            CloseBanjian();
            _surface.SetBanjianStatus("班笺窗口没有就绪，请重试。");
            RestoreStudyWindow();
            return;
        }
        if (_banjianPermit is { } permit && !ReferenceEquals(_checkingBanjianPermit, process) &&
            Stopwatch.GetElapsedTime(_banjianPermitChecked) >= TimeSpan.FromMilliseconds(500))
            _permitRefresh = CheckBanjianPermitAsync(process, target, permit);
    }

    private async Task CheckBanjianPermitAsync(object owner, StudyBanjianOpen target, Guid permit)
    {
        _checkingBanjianPermit = owner;
        _banjianPermitChecked = Stopwatch.GetTimestamp();
        bool edit = _banjianEditMode;
        var request = BanjianRequest(target, permit, edit);
        string message = "无法核实班笺权限，已返回自习。";
        try
        {
            var reply = await SendBanjianRequestAsync(request);
            if (reply.RequestId == request.RequestId && reply.Outcome == "Succeeded" &&
                reply.StudyBanjianPermit == permit && BanjianReplyTarget(reply.Study, edit) == target) return;
            message = reply.ErrorCode switch
            {
                "CLASSROOM_ACTION_DENIED" => "学校已禁止在自习中打开班笺。",
                "STUDY_BANJIAN_HOMEWORK_UNAVAILABLE" => "本场作业尚未同步，已返回自习。",
                _ => "自习权限已更新，已返回自习。"
            };
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or
            TimeoutException or OperationCanceledException or JsonException) { }
        finally
        {
            if (ReferenceEquals(_checkingBanjianPermit, owner)) _checkingBanjianPermit = null;
        }
        if (ReferenceEquals(_banjianProcess, owner) || ReferenceEquals(_borrowedBanjianProcess, owner))
        {
            bool current = CurrentBanjianTarget() == target;
            CloseBanjian();
            if (current)
            {
                _surface.SetBanjianStatus(message);
                RestoreStudyWindow();
            }
        }
    }

    private void BanjianExited(Process process)
    {
        if (!ReferenceEquals(_banjianProcess, process)) return;
        int exitCode;
        try { exitCode = process.ExitCode; }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { exitCode = -1; }
        bool edit = _banjianEditMode;
        bool restoreFocus = _banjianTarget is { } target && CurrentBanjianTarget() == target;
        if (edit && exitCode == 3 && _banjianPermit is { } permit && _banjianTarget is { } expected && restoreFocus)
        {
            if (!ReferenceEquals(_pendingBorrow, process))
                _ = BorrowAfterConflictAsync(process, expected, permit);
            return;
        }
        CloseBanjian();
        if (!restoreFocus) return;
        _surface.SetBanjianStatus(BanjianExitStatus(edit, exitCode));
        RestoreStudyWindow();
    }

    private async Task BorrowAfterConflictAsync(Process process, StudyBanjianOpen target, Guid permit)
    {
        // Keep the original owner until the Host confirms its lease. A pending denial
        // must still be able to close this session before another HWND is raised.
        _pendingBorrow = process;
        if (ReferenceEquals(_checkingBanjianPermit, process)) await _permitRefresh;
        if (!ReferenceEquals(_banjianProcess, process)) return;
        await CheckBanjianPermitAsync(process, target, permit);
        if (!ReferenceEquals(_banjianProcess, process)) return;
        _pendingBorrow = null;
        if (_banjianPermit != permit || CurrentBanjianTarget() != target || !CanRestoreBanjian(target))
        {
            CloseBanjian();
            return;
        }
        _banjianProcess = null;
        _banjianWindow = 0;
        int excluded = process.Id;
        string executable = process.StartInfo.FileName;
        process.Dispose();
        if (TryBorrowRunningBanjian(excluded, executable))
        {
            _surface.SetBanjianStatus(null);
            return;
        }
        CloseBanjian();
        if (CurrentBanjianTarget() is not null)
            _surface.SetBanjianStatus("班笺已在桌面运行，请先关闭后重试。");
        RestoreStudyWindow();
    }

    // An exit code describes the process, not whether there was a draft or a successful write.
    internal static string? BanjianExitStatus(bool edit, int exitCode) => (edit, exitCode) switch
    {
        (true, 0) => "班笺已关闭。",
        (true, _) => "班笺意外退出，请重新打开并检查作业。",
        (false, 0) => null,
        _ => "班笺暂时无法打开，可继续使用「放大作业」。"
    };

    private nint BanjianWindow(Process process)
    {
        uint processId = (uint)process.Id;
        bool VisibleChild(nint window) => window != 0 && IsWindowVisible(window) &&
            GetWindowThreadProcessId(window, out uint owner) != 0 && owner == processId;
        if (VisibleChild(_banjianWindow)) return _banjianWindow;

        // The taskbar-free Avalonia window can be owned by a hidden helper HWND.
        // Process.MainWindowHandle excludes owned windows even after this reader is visible.
        _banjianWindow = 0;
        var caption = new StringBuilder(64);
        EnumWindows((window, _) =>
        {
            if (!VisibleChild(window) || GetWindowText(window, caption, caption.Capacity) == 0 ||
                !string.Equals(caption.ToString(), BanjianWindowTitle, StringComparison.Ordinal)) return true;
            _banjianWindow = window;
            return false;
        }, 0);
        return _banjianWindow;
    }

    private bool CloseBanjian()
    {
        bool wasEdit = _banjianEditMode;
        _banjianTarget = null;
        _banjianPlacement = null;
        _banjianPermit = null;
        _pendingBorrow = null;
        _permitRefresh = Task.CompletedTask;
        _checkingBanjianPermit = null;
        _banjianEditMode = false;
        var opening = _banjianOpening;
        _banjianOpening = null;
        opening?.Cancel();

        if (_borrowedBanjianWindow != 0)
        {
            nint window = _borrowedBanjianWindow;
            bool wasTopmost = _borrowedWasTopmost;
            var borrowed = _borrowedBanjianProcess;
            _borrowedBanjianWindow = 0;
            _borrowedWasTopmost = false;
            _borrowedBanjianProcess = null;
            if (!wasTopmost && OwnsBanjianWindow(borrowed, window))
                SetWindowPos(window, HwndNotTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
            borrowed?.Dispose();
        }

        var process = _banjianProcess;
        _banjianProcess = null;
        nint childWindow = process is null ? 0 : BanjianWindow(process);
        _banjianWindow = 0;
        if (process is not null) _banjianClosing = CloseBanjianProcessAsync(process, childWindow);
        return wasEdit;
    }

    internal static Task CloseBanjianProcessAsync(Process process, nint window)
    {
        // Withdraw the owned window immediately. EOF requests a flush but carries no receipt.
        if (window != 0) HideBanjianWindow(window, 0);
        try { process.StandardInput.BaseStream.Dispose(); }
        catch (Exception error) when (error is IOException or InvalidOperationException) { }
        return Task.Run(() =>
        {
            bool exited = false;
            try { exited = process.WaitForExit(3000); }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            if (!exited)
            {
                try
                {
                    process.Kill();
                    process.WaitForExit(1000);
                }
                catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
            process.Dispose();
        });
    }

    private void RestoreStudyWindow()
    {
        if (_shutdown || !IsVisible || WindowState == System.Windows.WindowState.Minimized ||
            OwnedWindows.OfType<NoiseManagementDialog>().Any(dialog => dialog.IsVisible)) return;
        nint study = new WindowInteropHelper(this).Handle;
        if (study != 0) SetWindowPos(study, HwndTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize);
        Activate();
        _surface.FocusBanjianEntry();
    }

    internal static bool OwnsBanjianWindow(Process? process, nint window)
    {
        try
        {
            return window != 0 && process is { HasExited: false } &&
                GetWindowThreadProcessId(window, out uint owner) != 0 && owner == process.Id;
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }

    private bool BorrowedBanjianAvailable() =>
        OwnsBanjianWindow(_borrowedBanjianProcess, _borrowedBanjianWindow) &&
        (IsWindowVisible(_borrowedBanjianWindow) || IsIconic(_borrowedBanjianWindow));

    private bool TryBorrowRunningBanjian(int excludePid, string executable)
    {
        Process[] processes;
        try { processes = Process.GetProcessesByName("Banjian.App"); }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
        bool borrowed = false;
        try
        {
            foreach (var process in processes)
            {
                try
                {
                    if (process.Id == excludePid) continue;
                    nint window = FindBorrowedBanjianWindow(process, executable);
                    if (window == 0) continue;
                    _borrowedBanjianProcess = process;
                    _borrowedBanjianWindow = window;
                    _borrowedWasTopmost = ((long)GetWindowLongPtr(window, GwlexStyle) & WsExTopmost) != 0;
                    BringBanjianToFront(window);
                    borrowed = true;
                    break;
                }
                catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
        }
        finally
        {
            foreach (var process in processes)
                if (!ReferenceEquals(process, _borrowedBanjianProcess)) process.Dispose();
        }
        return borrowed;
    }

    internal static nint FindBorrowedBanjianWindow(Process process, string executable)
    {
        if (!string.Equals(process.MainModule?.FileName, executable, StringComparison.OrdinalIgnoreCase)) return 0;
        // MainWindowHandle can point to a preview, a study session or a file picker.
        // Only the default desktop advertises this exact title.
        uint processId = (uint)process.Id;
        nint visible = 0;
        var caption = new StringBuilder(64);
        EnumWindows((window, _) =>
        {
            if (GetWindowThreadProcessId(window, out uint owner) == 0 || owner != processId) return true;
            if (!IsWindowVisible(window) && !IsIconic(window)) return true;
            if (GetWindowText(window, caption, caption.Capacity) == 0 || caption.ToString() != "班笺") return true;
            visible = window;
            return false;
        }, 0);
        return OwnsBanjianWindow(process, visible) ? visible : 0;
    }

    private static void BringBanjianToFront(nint window)
    {
        if (IsIconic(window)) ShowWindow(window, SwRestore);
        SetWindowPos(window, HwndTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpShowWindow);
        SetBanjianForeground(window);
    }

    private BanjianPlacement? GetBanjianPlacement()
    {
        nint owner = new WindowInteropHelper(this).Handle;
        if (owner == 0 || !GetBanjianOwnerBounds(owner, out var area)) return null;
        uint dpi = GetDpiForWindow(owner);
        if (dpi == 0) return null;
        int minimumWidth = (int)Math.Ceiling(BanjianMinimumWidth * dpi / 96.0);
        int minimumHeight = (int)Math.Ceiling(BanjianMinimumHeight * dpi / 96.0);
        int width = area.Right - area.Left, height = area.Bottom - area.Top;
        int side = Math.Min(Math.Max(12, width / 30), (width - minimumWidth) / 2);
        int vertical = Math.Min(height / 5 + height / 10, height - minimumHeight);
        if (side < 12 || vertical < 24) return null;
        // Preserve room for the study header and footer, with less padding on smaller displays.
        int top = vertical * 2 / 3;
        return new(new(area.Left + side, area.Top + top, area.Right - side, area.Bottom - (vertical - top)), dpi);
    }

    private static (string Executable, bool SupportsEdit)? FindBanjianCompanion()
    {
        foreach (string root in new[] { AppContext.BaseDirectory, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) })
        {
            if (string.IsNullOrEmpty(root)) continue;
            string app = Path.Combine(root, "Banjian", "Banjian.App.exe");
            if (!File.Exists(app)) continue;
            try
            {
                using var stream = File.OpenRead(Path.ChangeExtension(app, ".dll"));
                using var pe = new PEReader(stream);
                var metadata = pe.GetMetadataReader();
                // Prefer the edit session; an older EXE can ignore unknown arguments
                // and open the ordinary editor, so read-only is the compatibility floor.
                bool supportsEdit = HasBanjianSessionType(metadata, "StudyEditSession");
                if (supportsEdit || HasBanjianSessionType(metadata, "StudyCompanionSession"))
                    return (app, supportsEdit);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or BadImageFormatException or InvalidOperationException) { }
        }
        return null;
    }

    private static bool HasBanjianSessionType(MetadataReader metadata, string name) =>
        metadata.TypeDefinitions.Any(handle =>
        {
            var type = metadata.GetTypeDefinition(handle);
            return metadata.GetString(type.Namespace) == "Banjian" && metadata.GetString(type.Name) == name;
        });

    private sealed record BanjianAssignment(string Id, string Subject, string Title, string Content, string Group);
    private sealed record BanjianPayload(Guid SessionId, string Date, int Left, int Top, int Width, int Height, BanjianAssignment[] Assignments);
    private sealed record StudyEditPayload(Guid SessionId, int Left, int Top, int Width, int Height, string Date);
    private readonly record struct BanjianPlacement(BanjianRect Bounds, uint Dpi);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct BanjianRect(int Left, int Top, int Right, int Bottom);
    [DllImport("user32.dll", EntryPoint = "GetWindowRect")]
    private static extern bool GetBanjianOwnerBounds(nint handle, out BanjianRect bounds);
    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint handle);
    [DllImport("user32.dll", EntryPoint = "SetForegroundWindow")]
    private static extern bool SetBanjianForeground(nint handle);
    [DllImport("user32.dll", EntryPoint = "ShowWindowAsync")]
    private static extern bool HideBanjianWindow(nint handle, int command);
    private delegate bool BanjianWindowVisitor(nint handle, nint parameter);
    [DllImport("user32.dll")]
    private static extern bool EnumWindows(BanjianWindowVisitor visitor, nint parameter);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint handle);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint handle, out uint processId);
    [DllImport("user32.dll", EntryPoint = "GetWindowTextW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetWindowText(nint handle, StringBuilder text, int capacity);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtr(nint handle, int index);
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint handle, nint insertAfter, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint handle);
    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint handle, int command);
}
