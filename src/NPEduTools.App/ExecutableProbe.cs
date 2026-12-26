using System.IO;

namespace NPEduTools.App;

// File.Exists can block inside the OS. A timeout cancels only the wait, never the worker's slot.
internal sealed class ExecutableProbe(Func<string, bool> exists)
{
    private readonly Dictionary<string, Task<bool?>> _pending = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ExecutableProbe Shared = new(File.Exists);
    internal static ExecutableProbe For(Func<string, bool> check) => check == File.Exists ? Shared : new(check);
    internal TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(3);

    internal async Task<bool?> CheckAsync(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Task<bool?> work;
        lock (_pending)
        {
            foreach (var key in _pending.Where(pair => pair.Value.IsCompleted).Select(pair => pair.Key).ToArray())
                _pending.Remove(key);
            if (!_pending.TryGetValue(path, out work!))
            {
                if (_pending.Count >= 2) return null;
                work = Task.Run<bool?>(() =>
                {
                    try { return exists(path); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException
                        or ArgumentException or NotSupportedException) { return null; }
                });
                _pending.Add(path, work);
            }
        }
        try { return await work.WaitAsync(Timeout, token).ConfigureAwait(false); }
        catch (TimeoutException) { return null; }
    }
}
