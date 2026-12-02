using System.Security.Cryptography;
using System.Text.Json;
using NPEduTools.Contracts;
using NPEduTools.Integrations.Npep;
namespace NPEduTools.Host;
public sealed class StudyPhotoJournal(string directory, Func<byte[], bool, byte[]> protect, TimeProvider? time = null)
{
    private const int MaxEntries = 256, MaxEntryBytes = 524288, MaxPhotoBytes = 262144;
    private const long MaxQueueBytes = 64L * 1024 * 1024;
    private const string QueueUnavailable = "PHOTO_QUEUE_UNAVAILABLE", QueueFull = "PHOTO_QUEUE_FULL";
    private const string CooldownUnavailable = "PHOTO_JOURNAL_UNAVAILABLE", CooldownDamaged = "PHOTO_JOURNAL_DAMAGED";
    private readonly object _sync = new();
    private readonly string _root = Path.GetFullPath(directory);
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly HashSet<string> _review = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset? _lastUtc;
    private long? _lastMono;
    private bool _loaded, _clearPending;
    private string? _cooldownError, _queueError;
    // A healthy queue read cannot certify the independent shared cooldown store.
    public string? Error { get { lock (_sync) return _cooldownError ?? _queueError; } }
    private string CooldownPath => Path.Combine(_root, "cooldown.json");

    private FileInfo[] Files()
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(_root); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return []; }
        if (!attributes.HasFlag(FileAttributes.Directory)) throw new IOException(QueueUnavailable);
        return new DirectoryInfo(_root).EnumerateFiles("*.photo").Take(MaxEntries + 1).ToArray();
    }

    private static bool Owned(FileInfo file) => Guid.TryParseExact(Path.GetFileNameWithoutExtension(file.Name), "N", out _);
    private void Atomic(string file, byte[] bytes, bool overwrite)
    {
        Directory.CreateDirectory(_root);
        string temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { using (var s = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough)) { s.Write(bytes); s.Flush(true); } File.Move(temporary, file, overwrite); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private DateTimeOffset? ReadCooldown()
    {
        try
        {
            using var stream = new FileStream(CooldownPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length is <= 0 or > 1024) throw new InvalidDataException();
            using var reader = new StreamReader(stream);
            return JsonSerializer.Deserialize<DateTimeOffset>(reader.ReadToEnd());
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    public bool Claim(DateTimeOffset serverNow, int seconds, Guid? eventId = null)
    {
        lock (_sync)
        {
            if (_cooldownError == CooldownDamaged) return false;
            try
            {
                if (!_loaded || _cooldownError == CooldownUnavailable)
                {
                    var stored = ReadCooldown();
                    // A temporary IO error cannot reset an already observed claim or its monotonic window.
                    if (_loaded && stored != _lastUtc) throw new InvalidDataException();
                    if (!_loaded)
                    {
                        _lastUtc = stored;
                        if (serverNow < stored) _lastMono = _time.GetTimestamp(); // Conservative restart hold on rollback.
                        _loaded = true;
                    }
                    _cooldownError = null;
                }
                if (_lastMono is { } mono ? _time.GetElapsedTime(mono).TotalSeconds < seconds
                    : _lastUtc is { } utc && (serverNow - utc).TotalSeconds < seconds) return false;
                if (!CanQueue(eventId)) return false;
                Atomic(CooldownPath, JsonSerializer.SerializeToUtf8Bytes(serverNow), overwrite: true);
                _lastUtc = serverNow; _lastMono = _time.GetTimestamp(); return true;
            }
            catch (Exception error) when (error is JsonException or InvalidDataException)
            { _cooldownError = CooldownDamaged; return false; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { _cooldownError = CooldownUnavailable; return false; }
        }
    }

    private bool CanQueue(Guid? eventId)
    {
        try
        {
            CompleteClear();
            var files = Files();
            if (files.Length >= MaxEntries || files.Sum(file => file.Length) >= MaxQueueBytes)
            { _queueError = QueueFull; return false; }
            _queueError = null;
            return eventId is null || !files.Any(file => Owned(file) && Guid.ParseExact(Path.GetFileNameWithoutExtension(file.Name), "N") == eventId);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { _queueError = QueueUnavailable; return false; }
    }

    public void Save(StudyPhotoPacket packet)
    {
        lock (_sync)
        {
            CompleteClear();
            var files = Files();
            long size = files.Sum(file => file.Length);
            if (files.Length >= MaxEntries || size >= MaxQueueBytes) throw new IOException(QueueFull);
            if (packet.Bytes.Length is <= 0 or > MaxPhotoBytes) throw new InvalidDataException();
            NpepPhotoProtocol.Validate("metadata", packet.Metadata);
            byte[] clear = JsonSerializer.SerializeToUtf8Bytes(packet, Protocol.Json), encrypted;
            try { encrypted = protect(clear, true); } finally { CryptographicOperations.ZeroMemory(clear); }
            if (size + encrypted.Length > MaxQueueBytes) throw new IOException(QueueFull);
            Atomic(Path.Combine(_root, Guid.Parse(packet.Metadata.Text("eventId")).ToString("N") + ".photo"), encrypted, overwrite: false);
        }
    }

    private StudyPhotoPacket ReadPacket(FileInfo file)
    {
        byte[] encrypted;
        using (var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (stream.Length is <= 0 or > MaxEntryBytes) throw new InvalidDataException();
            encrypted = new byte[stream.Length];
            stream.ReadExactly(encrypted);
        }
        byte[] clear = protect(encrypted, false);
        StudyPhotoPacket packet;
        try { packet = JsonSerializer.Deserialize<StudyPhotoPacket>(clear, Protocol.Json) ?? throw new InvalidDataException(); }
        finally { CryptographicOperations.ZeroMemory(clear); }
        if (packet.Metadata is null || packet.Bytes is not { Length: > 0 and <= MaxPhotoBytes } || string.IsNullOrWhiteSpace(packet.Scope) ||
            !NoiseContract.ValidDeviceId(packet.Camera) || !NoiseContract.ValidDeviceId(packet.Microphone)) throw new InvalidDataException();
        NpepPhotoProtocol.Validate("metadata", packet.Metadata);
        if (Guid.ParseExact(Path.GetFileNameWithoutExtension(file.Name), "N") != Guid.Parse(packet.Metadata.Text("eventId")) ||
            packet.Metadata["byteCount"]!.GetValue<int>() != packet.Bytes.Length ||
            Convert.ToHexStringLower(SHA256.HashData(packet.Bytes)) != packet.Metadata.Text("hash")) throw new InvalidDataException();
        return packet;
    }

    public StudyPhotoPacket? Next(string scope, string camera, string microphone, DateTimeOffset? serverNow)
    {
        lock (_sync)
        {
            try
            {
                CompleteClear();
                var files = Files();
                if (files.Length <= MaxEntries) _review.IntersectWith(files.Select(file => file.Name));
                _queueError = null;
                foreach (var file in files.Where(Owned).OrderBy(file => file.CreationTimeUtc))
                {
                    try
                    {
                        var packet = ReadPacket(file);
                        var captured = DateTimeOffset.Parse(packet.Metadata.Text("capturedAt"));
                        if (packet.Scope != scope || packet.Camera != camera || packet.Microphone != microphone ||
                            serverNow is { } now && now - captured > TimeSpan.FromDays(1))
                        { file.Delete(); _review.Remove(file.Name); continue; }
                        _review.Remove(file.Name);
                        return packet;
                    }
                    catch (FileNotFoundException) { _review.Remove(file.Name); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or
                        NpepException or FormatException or CryptographicException or InvalidOperationException)
                    { _review.Add(file.Name); }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { _queueError = QueueUnavailable; }
            return null;
        }
    }

    public (int Uploads, int Review) QueueCounts()
    {
        lock (_sync)
        {
            try
            {
                if (_clearPending) return (0, 0);
                var files = Files();
                if (files.Length <= MaxEntries) _review.IntersectWith(files.Select(file => file.Name));
                int review = files.Count(file => _review.Contains(file.Name));
                return (files.Count(Owned) - review, review);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { _queueError = QueueUnavailable; return (0, _review.Count); }
        }
    }

    public int Pending { get { var counts = QueueCounts(); return counts.Uploads + counts.Review; } }

    public void Remove(Guid id)
    {
        lock (_sync)
        {
            string name = id.ToString("N") + ".photo";
            File.Delete(Path.Combine(_root, name));
            _review.Remove(name);
        }
    }

    private void CompleteClear()
    {
        if (!_clearPending) return;
        var files = Files();
        foreach (var file in files.Where(Owned)) file.Delete();
        if (files.Length > MaxEntries) throw new IOException(QueueUnavailable);
        _review.Clear();
        _clearPending = false;
    }

    public void Clear()
    {
        lock (_sync)
        {
            _clearPending = true;
            try { CompleteClear(); _queueError = null; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { _queueError = QueueUnavailable; throw; }
        }
    }
}
