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
    private Process? _checkingBanjianPermit;
    private long _banjianPermitChecked;
    private long _banjianStarted;

    private StudyBanjianOpen? CurrentBanjianTarget() => !_shutdown && IsVisible &&
        WindowState != System.Windows.WindowState.Minimized && _surface.CanOpenBanjian
        ? BanjianTarget(_state)
        : null;

    private StudyBanjianOpen? BanjianTarget(StudyHostState? state)
    {
        if (state is not { Phase: "Active", PolicyState: "APPLIED", ClockReady: true, ProjectionPriority: false,
            SchoolNow: not null, Display: { Available: true, Selected: true } display,
            Version: { } version, Window: { } window }) return null;
        if (_manual ? state.Manual is not { State: "Active", SessionId: not null } : state.Manual is not null) return null;
        return new(display.InstanceId, version, window, state.Manual?.SessionId,
            state.Settings?.Homework.Enabled == true && state.Homework is { State: "READY" } homework ? homework.SnapshotId : null);
    }

    private async Task OpenBanjianAsync()
    {
        if (CurrentBanjianTarget() is not { } target || _banjianOpening is not null) return;
        if (_banjianProcess is { } open)
        {
            nint handle = BanjianWindow(open);
            if (handle != 0) SetBanjianForeground(handle);
            return;
        }

        // The bytes come from this window's existing, hash-checked Host feed, never
        // from a separately logged-in Banjian profile or another display.
        if (target.SnapshotId is null && _state!.Settings?.Homework.Enabled == true)
        {
            _surface.SetBanjianStatus(_state.Homework?.State switch
            {
                "UNSUPPORTED" => "学校服务暂不支持读取本场作业。",
                "UNAVAILABLE" => "本场作业暂不可用，请稍后重试。",
                _ => "本场作业正在同步，请稍后打开班笺。"
            });
            return;
        }
        StudyHomeworkSnapshot? homework = null;
        if (target.SnapshotId is { } id)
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

        using var opening = new CancellationTokenSource();
        _banjianOpening = opening;
        _banjianTarget = target;
        bool StillOpening() => _banjianOpening == opening && CurrentBanjianTarget() == target;
        try
        {
            var request = BanjianRequest(target);
            var reply = await SendBanjianRequestAsync(request, opening.Token);
            if (!StillOpening()) return;
            if (reply.RequestId == request.RequestId && reply.ErrorCode == "MANAGEMENT_REQUIRED")
            {
                var authorized = await NoiseManagementDialog.AuthorizeAsync(this, _pipe, request,
                    reportBlocked: _surface.SetBanjianStatus, stillCurrent: StillOpening);
                if (authorized is null || !StillOpening()) return;
                reply = await SendBanjianRequestAsync(authorized, opening.Token);
                if (!StillOpening()) return;
            }
            if (reply.RequestId != request.RequestId || reply.Outcome != "Succeeded" ||
                reply.StudyBanjianPermit is not { } permit || permit == Guid.Empty || BanjianTarget(reply.Study) != target)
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

            var executable = FindBanjianCompanion();
            if (executable is null)
            {
                _surface.SetBanjianStatus("本机未安装支持自习阅读的班笺，可继续使用「放大作业」。");
                return;
            }
            if (GetBanjianPlacement() is not { } placement)
            {
                _surface.SetBanjianStatus("当前屏幕空间不足，可继续使用「放大作业」。");
                return;
            }

            var bounds = placement.Bounds;
            BanjianAssignment[] assignments = homework?.Items.Select(item =>
                new BanjianAssignment(item.Id, item.Subject, item.Title, item.Content,
                    string.Join(" · ", item.Sources.Select(source => source.Name).Distinct(StringComparer.Ordinal).Take(2)))).ToArray() ?? [];
            var payload = JsonSerializer.Serialize(new BanjianPayload(target.InstanceId,
                reply.Study!.SchoolNow!.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                bounds.Left, bounds.Top, bounds.Right - bounds.Left, bounds.Bottom - bounds.Top, assignments), BanjianJson);
            if (Encoding.UTF8.GetByteCount(payload) > BanjianMessageLimit)
            {
                _surface.SetBanjianStatus("本场作业内容超过班笺读取上限，可继续使用「放大作业」。");
                return;
            }
            _banjianPlacement = placement;
            _banjianPermit = permit;
            _banjianPermitChecked = Stopwatch.GetTimestamp();
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(opening.Token);
            startup.CancelAfter(TimeSpan.FromSeconds(5));
            await StartBanjianAsync(executable, payload, startup.Token);
            if (_banjianOpening == opening) _surface.SetBanjianStatus(null);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or
            TimeoutException or OperationCanceledException or JsonException or System.ComponentModel.Win32Exception)
        {
            if (_banjianOpening == opening)
            {
                CloseBanjian();
                if (CurrentBanjianTarget() == target) _surface.SetBanjianStatus("班笺暂时无法打开，可继续使用「放大作业」。");
            }
        }
        finally
        {
            if (_banjianOpening == opening)
            {
                _banjianOpening = null;
                if (_banjianProcess is null) CloseBanjian();
            }
        }
    }

    private HostRequest BanjianRequest(StudyBanjianOpen target, Guid? permit = null) =>
        new(Protocol.Version, Guid.NewGuid(), _manual ? "manual.study.banjian" : "study.banjian",
            StudyBanjian: target, StudyBanjianPermit: permit, StudyBanjianLeased: true);

    private async Task<HostResponse> SendBanjianRequestAsync(HostRequest request, CancellationToken cancellation = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(1200));
        return await HostClient.RequestAsync(_pipe, request, deadline.Token);
    }

    private async Task StartBanjianAsync(string executable, string payload, CancellationToken cancellation)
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
        start.ArgumentList.Add("--study-companion");
        var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the Banjian companion.");
        _banjianProcess = process;
        _banjianStarted = Stopwatch.GetTimestamp();
        process.Exited += (_, _) => Dispatcher.BeginInvoke(new Action(() => BanjianExited(process)));
        process.EnableRaisingEvents = true;
        var input = process.StandardInput;
        input.NewLine = "\n";
        await input.WriteLineAsync(payload.AsMemory(), cancellation);
        await input.FlushAsync(cancellation);
    }

    private void CheckBanjian()
    {
        if (_banjianTarget is not { } target) return;
        if (CurrentBanjianTarget() != target ||
            _banjianPlacement is { } placement && GetBanjianPlacement() != placement)
        {
            CloseBanjian();
            return;
        }
        if (_banjianProcess is not { } process || process.HasExited) return;
        if (BanjianWindow(process) == 0 && Stopwatch.GetElapsedTime(_banjianStarted) > TimeSpan.FromSeconds(10))
        {
            CloseBanjian();
            _surface.SetBanjianStatus("班笺窗口没有就绪，请重试。");
            return;
        }
        if (_banjianPermit is { } permit && _checkingBanjianPermit != process &&
            Stopwatch.GetElapsedTime(_banjianPermitChecked) >= TimeSpan.FromMilliseconds(500))
            _ = CheckBanjianPermitAsync(process, target, permit);
    }

    private async Task CheckBanjianPermitAsync(Process process, StudyBanjianOpen target, Guid permit)
    {
        _checkingBanjianPermit = process;
        _banjianPermitChecked = Stopwatch.GetTimestamp();
        var request = BanjianRequest(target, permit);
        string message = "无法核实班笺权限，已收起班笺。";
        try
        {
            var reply = await SendBanjianRequestAsync(request);
            if (reply.RequestId == request.RequestId && reply.Outcome == "Succeeded" &&
                reply.StudyBanjianPermit == permit && BanjianTarget(reply.Study) == target) return;
            message = reply.ErrorCode switch
            {
                "CLASSROOM_ACTION_DENIED" => "学校已禁止在自习中打开班笺。",
                "STUDY_BANJIAN_HOMEWORK_UNAVAILABLE" => "本场作业尚未同步，班笺已收起。",
                _ => "自习权限已更新，班笺已收起。"
            };
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or
            TimeoutException or OperationCanceledException or JsonException) { }
        finally
        {
            if (ReferenceEquals(_checkingBanjianPermit, process)) _checkingBanjianPermit = null;
        }
        if (ReferenceEquals(_banjianProcess, process))
        {
            CloseBanjian();
            if (CurrentBanjianTarget() == target) _surface.SetBanjianStatus(message);
        }
    }

    private void BanjianExited(Process process)
    {
        if (!ReferenceEquals(_banjianProcess, process)) return;
        bool restoreFocus = _banjianTarget is { } target && CurrentBanjianTarget() == target;
        bool failed = process.ExitCode != 0;
        CloseBanjian();
        if (!restoreFocus) return;
        if (failed) _surface.SetBanjianStatus("班笺暂时无法打开，可继续使用「放大作业」。");
        Activate();
        _surface.FocusBanjianEntry();
    }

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

    private void CloseBanjian()
    {
        _banjianTarget = null;
        _banjianPlacement = null;
        _banjianPermit = null;
        _checkingBanjianPermit = null;
        var opening = _banjianOpening;
        _banjianOpening = null;
        opening?.Cancel();

        var process = _banjianProcess;
        _banjianProcess = null;
        if (process is null) return;
        try { process.StandardInput.BaseStream.Dispose(); }
        catch (Exception error) when (error is IOException or InvalidOperationException) { }
        try
        {
            if (!process.HasExited)
            {
                nint handle = BanjianWindow(process);
                if (handle != 0) HideBanjianWindow(handle, 0);
                process.Kill(); // Only this session's dedicated read-only child is owned here.
            }
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        finally { _banjianWindow = 0; process.Dispose(); }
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

    private static string? FindBanjianCompanion()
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
                // An older EXE can ignore unknown arguments and open the ordinary editor.
                if (metadata.TypeDefinitions.Any(handle =>
                    {
                        var type = metadata.GetTypeDefinition(handle);
                        return metadata.GetString(type.Namespace) == "Banjian" &&
                            metadata.GetString(type.Name) == "StudyCompanionSession";
                    }))
                    return app;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or BadImageFormatException or InvalidOperationException) { }
        }
        return null;
    }

    private sealed record BanjianAssignment(string Id, string Subject, string Title, string Content, string Group);
    private sealed record BanjianPayload(Guid SessionId, string Date, int Left, int Top, int Width, int Height, BanjianAssignment[] Assignments);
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
}
