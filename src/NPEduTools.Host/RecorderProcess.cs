using System.Diagnostics;
using System.Text.Json;
using NPEduTools.Contracts;

namespace NPEduTools.Host;

internal sealed class RecorderBusyException() : IOException(RecordingContract.RecorderBusyStartupState.Error);

public sealed class RecorderProcess(string executable, string? fixture = null) : IAsyncDisposable
{
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(8);
    private readonly SemaphoreSlim _write = new(1, 1);
    private readonly SemaphoreSlim _disposeGate = new(1, 1);
    private readonly object _receiptGate = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TaskCompletionSource<RecordingState?> _hello = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Process? _process;
    private Task? _read, _lease, _errors;
    private RecordingState _state = new("Idle", "准备录制");
    private RecorderControl? _control;
    public RecordingState State => Volatile.Read(ref _state) with { Control = Volatile.Read(ref _control) };
    private bool _startMayHaveBeenSent;
    internal bool StartMayHaveBeenSent => Volatile.Read(ref _startMayHaveBeenSent);
    private bool _disposed;
    public bool Alive { get { try { return _process is { HasExited: false }; } catch (InvalidOperationException) { return false; } } }
    private ProcessStartInfo Info(params string[] args)
    {
        var info = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string arg in args) info.ArgumentList.Add(arg);
        return info;
    }
    public async Task<RecordingEnvironment> ProbeAsync(string? outputDirectory = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var info = outputDirectory is null ? Info("--probe") : Info("--probe-output", outputDirectory);
        using var process = Process.Start(info) ?? throw new IOException("录制组件无法启动。");
        var output = process.StandardOutput.ReadToEndAsync(); var errors = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(12), cancellationToken); }
        catch { if (!process.HasExited) process.Kill(true); throw; }
        await errors;
        if (process.ExitCode != 0) throw new IOException("录制设备检测失败。");
        return JsonSerializer.Deserialize<RecordingEnvironment>(await output, RecordingContract.Json) ?? throw new InvalidDataException("录制环境无效。");
    }
    public async Task StartAsync(RecordingOptions options, RecorderControl control, Func<Task>? confirmStart = null)
    {
        _control = control;
        _state = new("Starting", "后台正在准备录制", Control: control);
        _process = Process.Start(Info(fixture is null ? [] : ["--fixture-window", fixture])) ?? throw new IOException("无法启动录制组件。");
        _read = ReadAsync(_process);
        _errors = DrainAsync(_process);
        long startupBegan = Stopwatch.GetTimestamp();
        var hello = await _hello.Task.WaitAsync(StartupTimeout);
        if (hello == RecordingContract.RecorderBusyStartupState)
        {
            // Both the first unowned receipt and the exit code must prove this
            // worker was blocked by the capture mutex. No start was attempted.
            var remaining = StartupTimeout - Stopwatch.GetElapsedTime(startupBegan);
            await _process.WaitForExitAsync().WaitAsync(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
            if (_process.ExitCode == RecordingContract.RecorderBusyExitCode) throw new RecorderBusyException();
        }
        if (hello?.Phase != "Idle" || State.Phase == "Failed" || !Alive)
            throw new IOException(State.Error ?? "录制组件提前退出。");
        if (confirmStart is not null) await confirmStart();
        // Absolute deadlines include startup time; never grant a fresh duration after the handshake.
        if (control.Owner == "Automatic" && RecorderDeadline.SecondsUntil(control.HardDeadline) <= 0) throw new IOException("准备期间已超过截止时间。");
        _control = control with { LeaseDeadline = RecorderDeadline.After(TimeSpan.FromSeconds(8)) };
        await WriteAsync(new("start", options, _control));
        _lease = LeaseAsync();
    }
    private async Task ReadAsync(Process process)
    {
        bool receivedHello = false;
        try
        {
            while (await process.StandardOutput.ReadLineAsync() is { } line)
            {
                if (line.Length > 16384) throw new InvalidDataException("录制状态过大。");
                var state = JsonSerializer.Deserialize<RecordingState>(line, RecordingContract.Json) ?? throw new InvalidDataException();
                RecordingContract.ValidateState(state);
                // Before start, the worker must be idle and unowned (or report a startup failure).
                // A parseable object or a receipt from an existing session is not a readiness handshake.
                if (!receivedHello && (state.Phase is not ("Idle" or "Failed") || state.Control is not null ||
                    string.IsNullOrWhiteSpace(state.Message)))
                    throw new InvalidDataException("录制组件未返回有效的启动状态。");
                if (state.Phase == "Saved" && (state.Bytes <= 0 || state.OutputFile is not { } output || !Path.IsPathFullyQualified(output)))
                    state = Unconfirmed(state, "录制器没有返回完整的保存凭据。请核对原会话目录。");
                if (state.Phase != "Idle" && (state.Control is null && state.Phase == "Failed" || _control?.Matches(state.Control) == true))
                    AcceptReceipt(state);
                if (!receivedHello)
                {
                    receivedHello = true;
                    _hello.TrySetResult(state);
                }
            }
            // stdout can close while the worker remains alive. Withdraw its
            // active claim now so the independent lease loop cannot keep an
            // unobservable capture alive while this reader waits for process exit.
            LoseReceipt("录制状态连接提前结束；当前状态未确认，请检查输出文件和保留片段。录制器将按截止或租约结束。");
            _hello.TrySetResult(null);
            await process.WaitForExitAsync();
        }
        catch (Exception error) when (error is IOException or InvalidDataException or JsonException or InvalidOperationException)
        { LoseReceipt("录制状态连接中断，录制器将按截止或租约结束。"); }
        finally { _hello.TrySetResult(null); }
    }
    private static async Task DrainAsync(Process process)
    { try { while (await process.StandardError.ReadLineAsync() is not null) { } } catch (IOException) { } }
    private async Task LeaseAsync()
    {
        try
        {
            while (!_lifetime.IsCancellationRequested && Alive && State.Active)
            {
                await Task.Delay(2000, _lifetime.Token);
                if (_control is not { } c || !Alive || !State.Active) break;
                await WriteAsync(new("lease", Control: c with { LeaseDeadline = RecorderDeadline.After(TimeSpan.FromSeconds(8)) }));
            }
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or InvalidOperationException or TimeoutException) { }
    }
    public async Task CommandAsync(string action, RecorderControl expected)
    {
        if (_control?.Matches(expected) != true) throw new InvalidOperationException("录制会话已变化，旧操作已拒绝。");
        // The worker awaits finalization inside its command loop and cannot
        // drain stdin until saving completes. Repeated deadline/stop checks
        // must not fill that pipe and fail the scheduler during a normal save.
        if (State.Phase == "Saving" && action is "stop" or "shorten") return;
        if (action == "shorten" && _control.Owner == "Automatic")
            _control = _control with { HardDeadline = Math.Min(_control.HardDeadline, expected.HardDeadline) };
        await WriteAsync(new(action, Control: _control with { LeaseDeadline = RecorderDeadline.After(TimeSpan.FromSeconds(8)) }));
    }
    private async Task WriteAsync(RecorderCommand command)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await _write.WaitAsync(deadline.Token);
        try
        {
            if (_process is null || _process.HasExited) throw new IOException("录制进程已结束。");
            string payload = JsonSerializer.Serialize(command, RecordingContract.Json);
            if (command.Action == "start")
            {
                lock (_receiptGate)
                {
                    if (State.Phase == "Failed") throw new IOException(State.Error ?? "录制组件提前退出。");
                    // A canceled or failed write may still have transmitted start.
                    Volatile.Write(ref _startMayHaveBeenSent, true);
                }
            }
            await _process.StandardInput.WriteLineAsync(payload.AsMemory(), deadline.Token);
            await _process.StandardInput.FlushAsync(deadline.Token);
        }
        finally { _write.Release(); }
    }
    public void Fail(string message) => Volatile.Write(ref _state, State with { Phase = "Failed", Message = "录制未完成", Error = message });

    internal void LoseReceipt(string reason)
    {
        lock (_receiptGate)
        {
            while (Volatile.Read(ref _state) is { Active: true } previous)
            {
                var next = StartMayHaveBeenSent ? Unconfirmed(previous, reason) :
                    previous with { Phase = "Failed", Message = "录制未完成", Error = reason, OutputFile = null };
                if (ReferenceEquals(Interlocked.CompareExchange(ref _state, next, previous), previous)) return;
            }
        }
    }

    private void AcceptReceipt(RecordingState receipt)
    {
        while (Volatile.Read(ref _state) is { Active: true } previous)
            if (ReferenceEquals(Interlocked.CompareExchange(ref _state, receipt, previous), previous)) return;
    }

    private static RecordingState Unconfirmed(RecordingState state, string reason) =>
        state with { Phase = "Unconfirmed", Message = "录制结果待核对", OutputFile = null, Error = reason };

    internal void RequireOutputVerification(Guid session, string reason)
    {
        var previous = Volatile.Read(ref _state);
        if (previous.Phase == "Saved" && Volatile.Read(ref _control)?.SessionId == session)
            Interlocked.CompareExchange(ref _state, Unconfirmed(previous, reason), previous);
    }

    internal void ConfirmRecoveredOutput(RecordingExecution entry, RecordingState receipt)
    {
        var previous = Volatile.Read(ref _state);
        if (previous.Phase != "Unconfirmed" || Volatile.Read(ref _control) is not { Owner: "Automatic" } control ||
            control.SessionId != entry.SessionId || control.OccurrenceId != entry.Key) return;
        Interlocked.CompareExchange(ref _state, previous with { Phase = receipt.Phase, Message = receipt.Message,
            Bytes = receipt.Bytes, OutputFile = receipt.OutputFile, RecoveryDirectory = receipt.RecoveryDirectory, Error = null }, previous);
    }
    public void EndUnsentPreparation()
    {
        if (StartMayHaveBeenSent) throw new InvalidOperationException("开录命令可能已经送达。");
        Volatile.Write(ref _state, new("Idle", "准备录制"));
    }
    public async ValueTask DisposeAsync()
    {
        await _disposeGate.WaitAsync();
        try
        {
            if (_disposed) return;
            _lifetime.Cancel();
            if (_lease is not null) await _lease;
            if (_process is not null)
            {
                try { _process.StandardInput.Close(); } catch (IOException) { }
                try { await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (TimeoutException)
                {
                    // Keep cleanup retryable while EOF and the watchdog allow finalization to finish.
                    return;
                }
                if (_read is not null) await _read; if (_errors is not null) await _errors;
                _process.Dispose();
            }
            _lifetime.Dispose();
            _disposed = true;
        }
        finally { _disposeGate.Release(); }
    }
}
