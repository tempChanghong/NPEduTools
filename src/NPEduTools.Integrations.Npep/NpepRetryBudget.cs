namespace NPEduTools.Integrations.Npep;

// Names follow the deviceRate groups in KV. A poll may share a limit with a
// command, but the scheduler never owns or replays the command itself.
internal enum NpepGroup
{
    RuntimeDevice, NoiseExchange, NoiseManagementStatus, NoiseManagementAuthorize,
    HomeworkStart, HomeworkChunks, SchoolManagement, SchoolManagementReceipts,
    Notifications, NotificationPages, NotificationReceipts
}

internal sealed class NpepRetryBudget(TimeProvider clock)
{
    private sealed class Window(int limit)
    {
        internal int Failures;
        internal long LastFailure;
        internal TimeSpan Delay;
        private readonly Queue<long> _requests = new();

        internal double Check(TimeProvider time, long now, bool reserve)
        {
            double wait = Remaining(time, now);
            if (limit == 0) return wait;
            // Failed attempts, cursor restarts and explicit wakes all count.
            while (_requests.TryPeek(out long first) && time.GetElapsedTime(first, now).TotalSeconds >= 60)
                _requests.Dequeue();
            if (_requests.Count >= limit)
                return Math.Max(wait, 60 - time.GetElapsedTime(_requests.Peek(), now).TotalSeconds);
            if (reserve && wait <= 0) _requests.Enqueue(now);
            return wait;
        }

        internal double Remaining(TimeProvider time, long now) =>
            (Delay - time.GetElapsedTime(LastFailure, now)).TotalSeconds;
    }

    private readonly Dictionary<NpepGroup, Window> _windows = new();

    internal bool Cooling(NpepGroup group)
    {
        lock (_windows)
            return _windows.TryGetValue(group, out var window) && window.Check(clock, clock.GetTimestamp(), reserve: false) > 0;
    }

    internal async Task<T> SendAsync<T>(NpepGroup group, CancellationToken token, Func<Task<T>> send)
    {
        token.ThrowIfCancellationRequested();
        Window window;
        lock (_windows)
        {
            if (!_windows.TryGetValue(group, out window!))
            {
                int limit = group switch
                {
                    NpepGroup.Notifications => 12, NpepGroup.NotificationPages => 180,
                    NpepGroup.NotificationReceipts => 30, _ => 0
                };
                _windows.Add(group, window = new(limit));
            }
            double wait = window.Check(clock, clock.GetTimestamp(), reserve: true);
            if (wait > 0) throw new NpepException("RATE_LIMITED", 429, (int)Math.Ceiling(wait));
        }

        try
        {
            var result = await send();
            // A concurrent success must not clear a newer failure in this shared group.
            lock (_windows)
                if (window.Remaining(clock, clock.GetTimestamp()) <= 0) window.Failures = 0;
            return result;
        }
        catch (Exception error) when (!token.IsCancellationRequested && Transient(error, group))
        {
            lock (_windows)
            {
                long now = clock.GetTimestamp();
                int backoff = Math.Min(60, 6 << Math.Min(window.Failures++, 4));
                double seconds = Math.Max(backoff, (error as NpepException)?.RetryAfterSeconds ?? 0);
                window.Delay = TimeSpan.FromSeconds(Math.Max(window.Remaining(clock, now), seconds + Random.Shared.NextDouble()));
                window.LastFailure = now;
            }
            throw;
        }
    }

    private static bool Transient(Exception error, NpepGroup group) => error is HttpRequestException or OperationCanceledException
        or NpepException { Status: 408 or 429 or >= 500 and <= 599 }
        or NpepException { Code: "TEMPORARILY_UNAVAILABLE" or "RATE_LIMITED", Status: not (401 or 403) }
        || group is NpepGroup.NotificationReceipts or NpepGroup.SchoolManagementReceipts
            && error is NpepException { Code: "INVALID_RESPONSE" or "REDIRECT_REJECTED", Status: not (401 or 403) };
}

public sealed partial class NpepDevice
{
    internal TimeProvider RetryTime { get; set; } = TimeProvider.System;
    private readonly object _retrySync = new();
    private string? _retryScope;
    private NpepRetryBudget? _budget;

    // Scope includes origin, deployment, device, screen binding and credential generation.
    // Keep it across pause/resume. In-flight calls keep their original budget on replacement.
    internal bool Cooling(NpepGroup group)
    {
        lock (_retrySync)
            return _budget is not null && _retryScope == ActiveNotificationScope() && _budget.Cooling(group);
    }

    internal NpepRetryBudget RetryBudget(string? expectedScope = null)
    {
        lock (_retrySync)
        {
            string scope = ActiveNotificationScope() ?? throw new NpepException("DEVICE_SUSPENDED");
            if (expectedScope is not null && scope != expectedScope) throw new NpepException("SESSION_SUPERSEDED");
            if (_retryScope != scope)
            {
                _budget = new(RetryTime);
                _retryScope = scope;
            }
            return _budget!;
        }
    }
}
