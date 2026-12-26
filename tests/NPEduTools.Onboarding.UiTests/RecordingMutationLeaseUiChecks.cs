using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Windows;
using NPEduTools.App;
using NPEduTools.Contracts;

internal static partial class Program
{
    private static void RunRecordingMutationLeaseCheck(bool stallStatus = false)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        string pipe = "NPEduTools.Test.recording-mutation-lease." + Guid.NewGuid().ToString("N");
        using var stop = new CancellationTokenSource();
        var mutations = new ConcurrentQueue<HostRequest>();
        var handlers = new ConcurrentBag<Task>();
        var active = new RecordingState("Recording", "隔离录制继续", Control: new("Manual", Guid.NewGuid(), "", 0, 0));
        var enabled = new AutomaticRecordingState(true, Guid.Empty, "隔离自动录课", null, []);
        var receipt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var heldStatus = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var statusReceipt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var leases = new ConcurrentQueue<(long At, Guid ClientId)>();
        int statusRequests = 0, leaseRequests = 0;
        var server = Task.Run(async () => {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    var stream = new NamedPipeServerStream(pipe, PipeDirection.InOut, 8,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    try { await stream.WaitForConnectionAsync(stop.Token); }
                    catch { stream.Dispose(); throw; }
                    handlers.Add(Task.Run(async () => {
                        using (stream)
                        {
                            try
                            {
                                var request = await Protocol.ReadAsync<HostRequest>(stream, stop.Token);
                                var snapshot = active;
                                bool reject = false;
                                if (request.Automatic is { Action: "lease" } lease)
                                {
                                    leases.Enqueue((Stopwatch.GetTimestamp(), lease.ClientId));
                                    reject = stallStatus && Interlocked.Increment(ref leaseRequests) == 1;
                                }
                                else if (request.Capability == "recording.status")
                                {
                                    int query = Interlocked.Increment(ref statusRequests);
                                    if (stallStatus && query == 2)
                                    {
                                        heldStatus.SetResult(Stopwatch.GetTimestamp());
                                        await statusReceipt.Task.WaitAsync(stop.Token);
                                        snapshot = active with { Message = "隔离延迟旧快照" };
                                    }
                                    else if (stallStatus && query > 2) snapshot = active with { Message = "隔离状态已恢复" };
                                }
                                else
                                { mutations.Enqueue(request); await receipt.Task.WaitAsync(stop.Token); }
                                await Protocol.WriteAsync(stream, new HostResponse(1, request.RequestId,
                                    reject ? "Rejected" : "Succeeded", reject ? "FixtureTransientLeaseFailure" : null,
                                    "隔离状态", Recording: snapshot, Automatic: enabled), stop.Token);
                            }
                            catch (Exception error) when (error is IOException or OperationCanceledException) { }
                        }
                    }));
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        });
        var type = typeof(RecordingWindow).Assembly.GetType("NPEduTools.App.RecordingClient")!;
        var client = (RecordingClient)Activator.CreateInstance(type, [Application.Current.Dispatcher, pipe])!;
        var poll = (Task)type.GetField("_poll", flags)!.GetValue(client)!;
        Task? first = null, queued = null;
        try
        {
            PumpUntil(() => client.StateAvailable, "initial lease fixture did not connect");
            if (stallStatus)
            {
                var observed = new List<RecordingState>();
                client.Changed += observed.Add;
                PumpUntil(() => heldStatus.Task.IsCompleted, "the second recording status query did not reach the hold");
                long holdStarted = heldStatus.Task.GetAwaiter().GetResult();
                PumpUntil(() => !client.StateAvailable, "rejected renewal did not invalidate live recording controls");
                Assert(!client.AutomaticAvailable && client.State.Active && client.State.Control == active.Control,
                    "a rejected lease discarded or misconfirmed the original recording session");
                PumpUntil(() => Stopwatch.GetElapsedTime(holdStarted) >= TimeSpan.FromSeconds(13),
                    "the status query was not held for 13 seconds", 15);
                long holdEnded = Stopwatch.GetTimestamp();
                var clientId = (Guid)type.GetField("_client", flags)!.GetValue(client)!;
                var duringHold = leases.Where(lease => lease.At >= holdStarted && lease.At <= holdEnded).OrderBy(lease => lease.At).ToArray();
                Assert(duringHold.Length >= 4 && duringHold.All(lease => lease.ClientId == clientId),
                    "a 13-second status query interrupted renewal or changed the lease owner");
                long prior = holdStarted;
                foreach (var lease in duringHold)
                {
                    Assert(Stopwatch.GetElapsedTime(prior, lease.At) < TimeSpan.FromSeconds(6), "a lease renewal gap exceeded six seconds");
                    prior = lease.At;
                }
                Assert(Stopwatch.GetElapsedTime(prior, holdEnded) < TimeSpan.FromSeconds(6), "renewal stopped before the held status response");
                Assert(!client.StateAvailable && mutations.IsEmpty, "a renewal receipt revived a stale status or submitted a mutation");
                statusReceipt.SetResult();
                PumpUntil(() => client.StateAvailable && client.State.Message == "隔离状态已恢复", "fresh polling did not restore recording status");
                Assert(client.AutomaticAvailable && client.State.Control == active.Control && observed.All(state => state.Message != "隔离延迟旧快照"),
                    "a delayed snapshot overwrote the failed lease or the original recording did not recover");
                Checks.Add("A 13-second status RPC cannot block same-client renewal; a transient failed lease invalidates the held snapshot and fresh polling recovers the original session");
                return;
            }
            first = client.SetAutomaticAsync("skip-day", expectedDate: new(2031, 4, 7));
            PumpUntil(() => mutations.Count == 1, "first mutation did not arrive");
            queued = client.SetAutomaticAsync("disable");
            PumpUntil(() => leases.Count >= 2, "pending mutation blocked lease renewal", 8);
            Assert(!first.IsCompleted && !queued.IsCompleted && mutations.Count == 1,
                "queued mutation was sent before the first completed, or pending work stopped lease renewal");
            type.GetMethod("Detach")!.Invoke(client, null);
            PumpUntil(() => poll.IsCompleted && first.IsCompleted && queued.IsCompleted, "client shutdown did not cancel the queued mutation");
            Assert(queued.IsCanceled && mutations.All(request => request.Automatic?.Action == "skip-day"),
                "shutdown submitted or completed an unexecuted queued disable");
            _ = first.Exception;
            Checks.Add("Pending recording mutation keeps status polling and lease renewal alive; client shutdown cancels its queued command before submission");
        }
        finally
        {
            type.GetMethod("Detach")!.Invoke(client, null);
            stop.Cancel();
            PumpUntil(() => poll.IsCompleted && (first?.IsCompleted ?? true) && (queued?.IsCompleted ?? true) && server.IsCompleted && handlers.All(task => task.IsCompleted),
                "recording mutation lease fixture did not stop");
            _ = first?.Exception; _ = queued?.Exception;
            server.GetAwaiter().GetResult();
            ((IAsyncDisposable)client).DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }
}
