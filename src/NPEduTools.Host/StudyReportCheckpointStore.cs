using System.Text.Json;
using System.Threading.Channels;
using NPEduTools.Contracts;

namespace NPEduTools.Host;

/// <summary>Bounded local statistics. Checkpoints are never read for capture authorization.</summary>
internal sealed class StudyReportCheckpointStore : IAsyncDisposable
{
    internal const string FileName = "study-report-checkpoints.json";
    internal const int MaximumCheckpoints = 64;
    internal const int MaximumFileBytes = 4 * 1024 * 1024;
    private const double MaximumSeconds = 4 * 60 * 60;
    private const double Tolerance = 0.01;
    private const double CaptureTailSeconds = 2;
    private static readonly TimeSpan Retention = TimeSpan.FromDays(14);
    private static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(2);

    private sealed record Document(int Version, StudyReportCheckpoint[] Checkpoints);

    private readonly object _sync = new();
    private readonly string _directory;
    private readonly string _path;
    private readonly TimeProvider _time;
    private readonly List<StudyReportCheckpoint> _checkpoints = [];
    private readonly Channel<bool> _dirty = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.DropWrite
    });
    private readonly CancellationTokenSource _stopWaiting = new();
    private readonly Task _writer;
    private Dictionary<StudyReportRecoveryKey, IReadOnlyList<StudyReportCheckpoint>> _snapshot = [];
    private long _version, _savedVersion;
    private bool _loaded, _closed;

    public StudyReportCheckpointStore(string directory, TimeProvider? time = null)
    {
        _directory = directory;
        _path = Path.Combine(directory, FileName);
        _time = time ?? TimeProvider.System;
        _writer = Task.Run(RunAsync);
    }

    public bool IsLoaded => Volatile.Read(ref _loaded);

    public IReadOnlyList<StudyReportCheckpoint> Read(StudyReportRecoveryKey key) =>
        Volatile.Read(ref _snapshot).GetValueOrDefault(key) ?? Array.Empty<StudyReportCheckpoint>();

    public void Record(StudyReportCheckpoint item)
    {
        if (!Valid(item) || item.RecordedUtc < _time.GetUtcNow() - Retention) return;
        var sanitized = Sanitize(item);
        lock (_sync)
        {
            if (_closed || !Upsert(sanitized)) return;
            Publish();
            _version++;
            _dirty.Writer.TryWrite(true);
        }
    }

    // Caller holds _sync. Arrival order breaks ties only after cumulative progress.
    private bool Upsert(StudyReportCheckpoint incoming)
    {
        int index = _checkpoints.FindIndex(old => old.Key == incoming.Key && old.Report.SessionId == incoming.Report.SessionId);
        if (index >= 0)
        {
            var existing = _checkpoints[index];
            if (PreferExisting(existing.Report, incoming.Report)) return false;
            _checkpoints.RemoveAt(index);
        }
        _checkpoints.Add(incoming);
        return true;
    }

    private static bool PreferExisting(StudySessionReport existing, StudySessionReport incoming)
    {
        int progress = existing.Raw.SampledSeconds.CompareTo(incoming.Raw.SampledSeconds);
        if (progress != 0) return progress > 0;
        if (existing.Complete != incoming.Complete) return existing.Complete;
        int elapsed = existing.ElapsedSeconds.CompareTo(incoming.ElapsedSeconds);
        return elapsed != 0 ? elapsed > 0 : existing.Frames > incoming.Frames;
    }

    private void Publish()
    {
        var cutoff = _time.GetUtcNow() - Retention;
        _checkpoints.RemoveAll(item => item.RecordedUtc < cutoff);
        if (_checkpoints.Count > MaximumCheckpoints)
            _checkpoints.RemoveRange(0, _checkpoints.Count - MaximumCheckpoints);
        Volatile.Write(ref _snapshot, _checkpoints.GroupBy(item => item.Key).ToDictionary(group => group.Key,
            group => (IReadOnlyList<StudyReportCheckpoint>)Array.AsReadOnly(group.ToArray())));
    }

    private async Task RunAsync()
    {
        bool loaded = false;
        while (true)
        {
            while (_dirty.Reader.TryRead(out _)) { }
            if (!loaded) loaded = await LoadAsync();
            bool saved = loaded && await SaveAsync();
            lock (_sync)
            {
                if (_closed && (!saved || _version == _savedVersion)) return;
            }
            if (!saved)
            {
                try { await Task.Delay(RetryAfter, _time, _stopWaiting.Token); }
                catch (OperationCanceledException) when (_stopWaiting.IsCancellationRequested) { }
                continue;
            }
            if (!await _dirty.Reader.WaitToReadAsync()) return;
        }
    }

    private async Task<bool> LoadAsync()
    {
        Document document;
        try
        {
            using var input = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                bufferSize: 4096, options: FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (input.Length > MaximumFileBytes) return false;
            if (await JsonSerializer.DeserializeAsync<Document>(input, Protocol.Json)
                is not { Version: 1, Checkpoints: { } entries } stored || entries.Any(item => !Valid(item))) return false;
            document = stored;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            Volatile.Write(ref _loaded, true);
            return true;
        }
        // Preserve a malformed or temporarily unreadable file. RAM observations remain available.
        catch (Exception error) when (StorageError(error)) { return false; }

        lock (_sync)
        {
            var pending = _checkpoints.ToArray();
            _checkpoints.Clear();
            foreach (var item in document.Checkpoints) Upsert(Sanitize(item));
            foreach (var item in pending) Upsert(item);
            Publish();
            if (_checkpoints.Count != document.Checkpoints.Length ||
                document.Checkpoints.Any(item => item.Report.ReferenceNote is not null ||
                    item.Report.EstimateReason is not (null or "ESTIMATE_UNAVAILABLE")))
                _version++;
        }
        Volatile.Write(ref _loaded, true);
        return true;
    }

    private async Task<bool> SaveAsync()
    {
        StudyReportCheckpoint[] entries;
        long version;
        lock (_sync)
        {
            if (_savedVersion == _version) return true;
            entries = _checkpoints.ToArray();
            version = _version;
        }
        string? temporary = null;
        try
        {
            Directory.CreateDirectory(_directory);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new Document(1, entries), Protocol.Json);
            if (bytes.Length > MaximumFileBytes) return false;
            temporary = Path.Combine(_directory, $"study-report-checkpoints.{Guid.NewGuid():N}.tmp");
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 4096, options: FileOptions.Asynchronous | FileOptions.WriteThrough))
                await output.WriteAsync(bytes);
            File.Move(temporary, _path, overwrite: true);
            lock (_sync) _savedVersion = version;
            return true;
        }
        catch (Exception error) when (StorageError(error)) { return false; }
        finally
        {
            if (temporary is not null)
            {
                try { File.Delete(temporary); }
                catch (Exception error) when (StorageError(error)) { }
            }
        }
    }

    private static StudyReportCheckpoint Sanitize(StudyReportCheckpoint item) =>
        item with
        {
            Report = item.Report with
            {
                Raw = CopyChannel(item.Report.Raw),
                Estimated = item.Report.Estimated is { } estimated ? CopyChannel(estimated) : null,
                EstimateReason = item.Report.EstimateReason is null ? null : "ESTIMATE_UNAVAILABLE",
                ReferenceNote = null
            }
        };

    private static StudyReportChannel CopyChannel(StudyReportChannel channel) =>
        channel with { Trend = Array.AsReadOnly(channel.Trend.ToArray()) };

    private static bool Valid(StudyReportCheckpoint? item)
    {
        if (item is not { HostId: var id, Key: { Window: { } window } key, Report: { Raw: { } raw } report } ||
            id == Guid.Empty || report.SessionId == Guid.Empty || item.RecordedUtc.Offset != TimeSpan.Zero ||
            key.ScopeHash is not { Length: 64 } || !key.ScopeHash.All(Uri.IsHexDigit) || key.Mode is not ("Daily" or "Exam"))
            return false;

        double expected = (window.End - window.Start).TotalSeconds;
        return expected is > 0 and <= MaximumSeconds && item.Offset >= 0 && item.Offset < expected &&
            report.ElapsedSeconds > 0 && Duration(report.ElapsedSeconds) && Duration(report.ClippedSeconds) &&
            report.Frames is >= 0 and <= 10_000_000 && report.DisciplineReminders is >= 0 and <= 1_000_000 &&
            raw.SampledSeconds > 0 && raw.SampledSeconds <= Math.Min(expected, report.ElapsedSeconds) + CaptureTailSeconds &&
            report.ClippedSeconds <= raw.SampledSeconds + Tolerance &&
            ValidChannel(raw, "dBFS") && (report.Estimated is not { } estimated || ValidChannel(estimated, "estimated-dB(A)"));
    }

    private static bool ValidChannel(StudyReportChannel channel, string unit) =>
        channel.Unit == unit && Duration(channel.SampledSeconds) &&
        Level(channel.EnergyMean) && Level(channel.Maximum) &&
        Duration(channel.ThresholdSampledSeconds) && channel.ThresholdSampledSeconds <= channel.SampledSeconds + Tolerance &&
        Duration(channel.MediumThresholdSampledSeconds) && channel.MediumThresholdSampledSeconds <= channel.ThresholdSampledSeconds + Tolerance &&
        Duration(channel.HighSeconds) && channel.HighSeconds <= channel.ThresholdSampledSeconds + Tolerance &&
        Duration(channel.MediumSeconds) && channel.MediumSeconds <= channel.ThresholdSampledSeconds + Tolerance &&
        channel.Trend is { Count: <= 180 } points && points.All(point => point is not null &&
            Duration(point.Seconds) && Duration(point.SampledSeconds) && Level(point.Mean) && Level(point.Maximum));

    private static bool Duration(double value) => value is >= 0 and <= MaximumSeconds;
    // Keep restored energy conversion finite for both channels.
    private static bool Level(double? value) => value is null or (>= -500 and <= 500);
    private static bool StorageError(Exception error) =>
        error is IOException or UnauthorizedAccessException or JsonException or System.Security.SecurityException;

    public async ValueTask DisposeAsync()
    {
        lock (_sync) _closed = true;
        _dirty.Writer.TryComplete();
        _stopWaiting.Cancel();
        try { await _writer.WaitAsync(TimeSpan.FromSeconds(3)); }
        catch (TimeoutException) { }
    }
}
