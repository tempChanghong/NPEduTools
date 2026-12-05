using System.Text.Json;
using System.Threading.Channels;
using NPEduTools.Contracts;

namespace NPEduTools.Host;

/// <summary>Local diagnostic history. Its file cannot authorize or resume capture.</summary>
internal sealed class StudyCaptureJournal : IAsyncDisposable
{
    internal const string FileName = "study-capture-history.json";
    internal const int MaximumEvents = 256;
    private const int MaximumFileBytes = 256 * 1024;
    private static readonly TimeSpan Retention = TimeSpan.FromDays(14);
    private static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(2);

    private sealed record Document(int Version, StudyCaptureEvent[] Events);

    private readonly object _sync = new();
    private readonly string _directory;
    private readonly string _path;
    private readonly TimeProvider _time;
    private readonly List<StudyCaptureEvent> _events = [];
    private readonly Channel<bool> _dirty = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.DropWrite
    });
    private readonly CancellationTokenSource _stopWaiting = new();
    private readonly Task _writer;
    private IReadOnlyList<StudyCaptureEvent> _recent = Array.Empty<StudyCaptureEvent>();
    private long _version, _storedVersion;
    private bool _closed;

    public StudyCaptureJournal(string directory, TimeProvider? time = null)
    {
        _directory = directory;
        _path = Path.Combine(directory, FileName);
        _time = time ?? TimeProvider.System;
        _writer = Task.Run(RunAsync);
    }

    public IReadOnlyList<StudyCaptureEvent> Recent => Volatile.Read(ref _recent);

    public void Record(StudyCaptureEvent item)
    {
        if (!Valid(item)) return;
        lock (_sync)
        {
            if (_closed) return;
            _events.Add(item);
            PruneAndPublish();
            _version++;
            _dirty.Writer.TryWrite(true);
        }
    }

    // Caller holds _sync. Readers only see immutable snapshots.
    private void PruneAndPublish()
    {
        var cutoff = _time.GetUtcNow() - Retention;
        _events.RemoveAll(item => item.ObservedUtc < cutoff);
        if (_events.Count > MaximumEvents) _events.RemoveRange(0, _events.Count - MaximumEvents);
        Volatile.Write(ref _recent, Array.AsReadOnly(_events.ToArray()));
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
                // If a newer event arrived during the last write, allow one more flush.
                if (_closed && (!saved || _version == _storedVersion)) return;
            }
            if (!saved)
            {
                try { await Task.Delay(RetryAfter, _time, _stopWaiting.Token); }
                catch (OperationCanceledException) when (_stopWaiting.IsCancellationRequested) { }
                continue;
            }
            // A completed channel can still contain a pending change to flush.
            if (!await _dirty.Reader.WaitToReadAsync()) return;
        }
    }

    private async Task<bool> LoadAsync()
    {
        Document? document;
        try
        {
            using var input = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                bufferSize: 4096, options: FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (input.Length > MaximumFileBytes) return false;
            document = await JsonSerializer.DeserializeAsync<Document>(input, Protocol.Json);
            if (document is not { Version: 1, Events: { } events } || events.Any(item => item is null || !Valid(item))) return false;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return true; }
        catch (Exception error) when (StorageError(error)) { return false; }

        lock (_sync)
        {
            _events.InsertRange(0, document.Events);
            int previousCount = _events.Count;
            PruneAndPublish();
            if (_events.Count != previousCount) _version++;
        }
        return true;
    }

    private async Task<bool> SaveAsync()
    {
        StudyCaptureEvent[] entries;
        long version;
        lock (_sync)
        {
            if (_storedVersion == _version) return true;
            entries = _events.ToArray();
            version = _version;
        }
        string? temporary = null;
        try
        {
            Directory.CreateDirectory(_directory);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new Document(1, entries), Protocol.Json);
            if (bytes.Length > MaximumFileBytes) return false;
            temporary = Path.Combine(_directory, $"study-capture-history.{Guid.NewGuid():N}.tmp");
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 4096, options: FileOptions.Asynchronous | FileOptions.WriteThrough))
                await output.WriteAsync(bytes);
            File.Move(temporary, _path, overwrite: true);
            lock (_sync) _storedVersion = version;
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

    private static bool Valid(StudyCaptureEvent item) =>
        item.HostId != Guid.Empty && item.SessionId != Guid.Empty && item.ObservedUtc.Offset == TimeSpan.Zero &&
        item.ScopeHash is { Length: 64 } && item.ScopeHash.All(Uri.IsHexDigit) && item.Mode is "Daily" or "Exam" &&
        item.Window is { } window && window.End > window.Start &&
        Token(item.Kind) && Token(item.Reason) &&
        (item.SampledSeconds is not { } seconds || double.IsFinite(seconds) && seconds >= 0);

    private static bool Token(string? value) =>
        value is { Length: >= 1 and <= 64 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    private static bool StorageError(Exception error) =>
        error is IOException or UnauthorizedAccessException or JsonException or System.Security.SecurityException;

    public async ValueTask DisposeAsync()
    {
        lock (_sync) _closed = true;
        _dirty.Writer.TryComplete();
        _stopWaiting.Cancel();
        // Shutdown waits briefly for diagnostics but does not depend on a writable disk.
        try { await _writer.WaitAsync(TimeSpan.FromSeconds(3)); }
        catch (TimeoutException) { }
    }
}
