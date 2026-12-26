using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using NPEduTools.App;
using NPEduTools.Contracts;
using NPEduTools.Host;

internal static partial class Program
{
    private static void RunExamAwarePlanRecoveryChecks()
    {
        string root = Path.Combine(Path.GetTempPath(), "NPEduTools.ExamPlanUi." + Guid.NewGuid().ToString("N"));
        string? unc = Environment.GetEnvironmentVariable("NPEEDUTOOLS_EXAM_PLAN_TEST_UNC");
        Assert(unc is null || unc.StartsWith(@"\\", StringComparison.Ordinal), "the optional ExamAware file fixture must use a UNC directory");
        string input = unc is null ? root : Path.Combine(unc, Path.GetFileName(root));
        Directory.CreateDirectory(input);
        Directory.CreateDirectory(root);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        string pipe = "NPEduTools.Test.exam-plan-recovery." + Guid.NewGuid().ToString("N");
        string stages = Path.Combine(_output, "exam-plan-stages.log");
        void Stage(string message)
        {
            File.AppendAllText(stages, message + Environment.NewLine);
            Console.WriteLine(message);
        }
        Stage("Initializing private ExamAware Host off the WPF dispatcher");
        var host = Task.Run(() => new ExamAwareService(root, new ExamPlanUiTarget())).GetAwaiter().GetResult();
        var main = IsolatedMainWindow(pipe);
        Task proxy = Task.CompletedTask, peer = Task.CompletedTask;
        try
        {
            var pairing = Task.Run(async () =>
            {
                var configure = await host.HandleAsync(new(1, Guid.NewGuid(), "examaware.config.set", ExecutablePath: "isolated-examaware.exe", ExpectedRevision: 0));
                Assert(configure.Outcome == "Succeeded", "private ExamAware Host did not initialize");
                return (await host.HandleAsync(new(1, Guid.NewGuid(), "examaware.pairing.get"))).ExamAwarePairing!;
            }).GetAwaiter().GetResult();
            int pipeWrites = 0, bridgeWrites = 0, drop = 1;
            string responseFlavor = "exact";
            var original = new TaskCompletionSource<HostRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
            Guid unrelated = Guid.NewGuid();
            string wrongHash = new('0', 64);
            peer = Task.Run(() => ExamPlanUiBridge(pairing, () => Interlocked.Increment(ref bridgeWrites), stop.Token));
            proxy = Task.Run(() => WorkspaceProxy(pipe, async request =>
            {
                if (request.Capability == "examaware.plan")
                {
                    Interlocked.Increment(ref pipeWrites);
                    Assert(request.ExamPlan is { Action: "prepare" } && Protocol.Validate(request) is null,
                        "fixture unexpectedly launched an exam or sent invalid input");
                    var accepted = await host.HandleAsync(request, stop.Token);
                    Assert(accepted.Outcome == "Accepted", "isolated Host did not accept the preparation: " + accepted.ErrorCode);
                    if (Interlocked.Exchange(ref drop, 0) == 1)
                    {
                        original.TrySetResult(request);
                        throw new IOException("deliberately severed the App-to-Host submission reply");
                    }
                    return accepted;
                }
                Assert(request.Capability == "examaware.status", "unexpected ExamAware request: " + request.Capability);
                var reply = await host.HandleAsync(request, stop.Token);
                var state = reply.ExamAware!;
                return state is { PlanOperation.State: "Prepared", PreparedPlan: { } prepared } ? Volatile.Read(ref responseFlavor) switch
                {
                    "unrelated" => reply with { ExamAware = state with { PlanOperation = state.PlanOperation with { RequestId = unrelated } } },
                    "empty" => reply with { ExamAware = state with { PlanOperation = null, PreparedPlan = null } },
                    "wrong-digest" => reply with { ExamAware = state with { PreparedPlan = prepared with { Sha256 = wrongHash } } },
                    _ => reply
                } : reply;
            }, stop.Token));

            main.Show();
            new WindowInteropHelper(main).EnsureHandle();
            nint hwnd = new WindowInteropHelper(main).Handle;
            Click(main, "HomeOpenExamAware", true);
            var panel = (ContentControl)main.FindName("ExamAwareWorkspaceHost");
            var exam = (ExamAwareWindow)((WorkspacePanel)panel.Content).Controller;
            var plans = (Expander)exam.FindName("PlanConfiguration");
            var prepare = Button(exam, "PreparePlanButton");
            var present = Button(exam, "PresentPlanButton");
            string Summary() => ((TextBlock)exam.FindName("PlanSummaryText")).Text;
            string FileLabel() => ((TextBlock)exam.FindName("PlanFileText")).Text;
            ExamAwareStatus? ViewState() => (ExamAwareStatus?)typeof(ExamAwareWindow).GetField("_state", ExamPlanPrivate)!.GetValue(exam);
            void Reenter()
            {
                Click(main, "HomeOpenExamAware", true);
                PumpUntil(() => panel.IsVisible && prepare.IsEnabled, "return did not confirm the bridge at the same page", 8);
                Assert(ReferenceEquals(((WorkspacePanel)panel.Content).Controller, exam) && new WindowInteropHelper(main).Handle == hwnd,
                    "opening the exam page again replaced the controller or native main window");
                plans.IsExpanded = true;
            }
            void See(string title, Task operation)
            {
                PumpUntil(() => operation.IsCompleted && Summary().Contains(title) && present.IsEnabled,
                    "the exact preparation did not become usable: " + title, 8);
                operation.GetAwaiter().GetResult();
            }

            PumpUntil(() => prepare.IsEnabled, "private signed bridge did not connect", 8);
            main.Width = 840;
            main.Height = 600;
            main.UpdateLayout();
            PumpUntil(() => Math.Abs(main.ActualWidth - 840) < 2 && Math.Abs(main.ActualHeight - 600) < 2,
                "the exam plan fixture did not reach 840×600");
            Stage("Signed bridge ready; selecting the file and dropping the original acceptance reply");
            plans.IsExpanded = true;
            string plan = Path.Combine(input, "first-selection.json");
            byte[] bytes = ExamPlanBytes("隔离原编号考试");
            File.WriteAllBytes(plan, bytes);
            Volatile.Write(ref responseFlavor, "unrelated");
            var selection = SelectExamPlanForTest(exam, plan);
            PumpUntil(() => original.Task.IsCompleted && selection.IsCompleted && ViewState()?.PlanOperation?.RequestId == unrelated,
                "the dropped submission did not reach a real prepared Host or the unrelated status was not received", 10);
            selection.GetAwaiter().GetResult();
            var request = original.Task.GetAwaiter().GetResult();
            string expectedSha = Convert.ToHexStringLower(SHA256.HashData(bytes));
            Assert(Convert.FromBase64String(request.ExamPlan!.DataBase64!).SequenceEqual(bytes) &&
                host.Snapshot() is { PlanOperation: { State: "Prepared" } originalOperation, PreparedPlan: { } originalPlan } &&
                originalOperation.RequestId == request.RequestId && originalPlan.Sha256 == expectedSha,
                "the real Host did not finish validating the original uploaded bytes");
            Assert(!present.IsEnabled && !Summary().Contains("隔离原编号考试"), "an unrelated success became actionable");
            var operationText = (TextBlock)exam.FindName("PlanOperationText");
            var retryMissing = Button(exam, "RetryPlanButton");
            for (int repaint = 0; repaint < 4; repaint++) ShowExamAware(exam, ViewState());
            Assert(operationText.Text.Contains("正在查询"), "local repaints exhausted the receipt wait");
            Volatile.Write(ref responseFlavor, "empty");
            PumpUntil(() => operationText.Text.Contains("未查到本次校验结果"), "missing receipt remained in an endless query", 9);
            Assert(retryMissing.IsVisible && retryMissing.IsEnabled && !present.IsEnabled &&
                Volatile.Read(ref pipeWrites) == 1 && Volatile.Read(ref bridgeWrites) == 1,
                "missing receipt implicitly resubmitted, blocked retry or enabled presentation");
            retryMissing.BringIntoView(); main.UpdateLayout();
            Snapshot(main, "examaware-receipt-missing.png");
            Checks.Add("Only independent connected status reads count toward a missing exam receipt. Retry stays explicit and presentation stays locked.");
            ShowExamAware(exam, ViewState()! with { BridgeState = "Disconnected", CanPresent = false, PreparedPlan = null });
            Assert(!present.IsEnabled && ((TextBlock)exam.FindName("PlanOperationText")).Text.Contains("待核对"),
                "a transient bridge loss discarded an unconfirmed request or allowed stale playback");
            Volatile.Write(ref responseFlavor, "wrong-digest");
            PumpUntil(() => ViewState()?.PreparedPlan?.Sha256 == wrongHash, "status did not expose the wrong-digest fixture to the page", 8);
            Assert(!present.IsEnabled && !Summary().Contains("隔离原编号考试"), "same request number with different bytes restored the wrong plan");
            Stage("Wrong original ID and wrong digest remained unusable; reopening for the exact read-only status");
            Click(main, "ExamAwareBack", true);
            Assert(!panel.IsVisible, "exit action did not navigate away from the exam page");
            Volatile.Write(ref responseFlavor, "exact");
            Reenter();
            See("隔离原编号考试", selection);
            Assert(FileLabel().Contains("first-selection.json") && Volatile.Read(ref pipeWrites) == 1 && Volatile.Read(ref bridgeWrites) == 1,
                "same-window recovery lost the selected filename or replayed preparation");
            present.BringIntoView(); main.UpdateLayout();
            Snapshot(main, "examaware-original-plan-recovered-840-600.png");
            Checks.Add("T16 real ExamAware Host + signed synthetic bridge: discarded original Accept, fenced unrelated request and wrong digest, reentered same HWND and restored exact bytes from read-only status; one preparation reached both transports");
            Stage("Exact original plan restored; testing the bounded file size");

            var open = typeof(ExamAwareWindow).GetField("_openPlanFile", ExamPlanPrivate)!;
            var originalOpen = open.GetValue(exam);
            string good = Path.Combine(input, "bounded-current.json"), oversized = Path.Combine(input, "too-large.json");
            byte[] exact = new byte[ExamAwarePlanContract.MaxBytes];
            exact.AsSpan().Fill((byte)' ');
            ExamPlanBytes("上限内新方案").CopyTo(exact, 0);
            File.WriteAllBytes(good, exact);
            File.WriteAllBytes(oversized, [.. exact, (byte)' ']);
            var rejected = SelectExamPlanForTest(exam, oversized);
            PumpUntil(() => rejected.IsCompleted && prepare.IsEnabled, "oversized file did not settle");
            rejected.GetAwaiter().GetResult();
            Assert(!present.IsEnabled && Volatile.Read(ref pipeWrites) == 1 &&
                ((TextBlock)exam.FindName("PlanOperationText")).Text.Contains("超过 24 KiB"),
                "oversized file was sent, mislabelled or older plan was reenabled");
            See("上限内新方案", SelectExamPlanForTest(exam, good));
            Assert(Volatile.Read(ref pipeWrites) == 2, "exact 24 KiB file did not send exactly once");
            Checks.Add($"T15 {(unc is null ? "local" : "real UNC")} FileStream: exact 24 KiB passes and one byte over is rejected before any Host mutation");
            Stage("File bounds passed; holding the file open and read separately");

            using var releaseOpen = new ManualResetEventSlim();
            using var releaseRead = new ManualResetEventSlim();
            var enteredOpen = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var enteredRead = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            string slowOpen = Path.Combine(input, "late-open.json"), slowRead = Path.Combine(input, "late-read.json");
            open.SetValue(exam, (Func<string, Stream>)(path =>
            {
                if (path == slowOpen)
                {
                    enteredOpen.TrySetResult(main.Dispatcher.CheckAccess());
                    if (!releaseOpen.Wait(TimeSpan.FromSeconds(10))) throw new IOException("fixture did not release held open");
                    return new MemoryStream(ExamPlanBytes("迟到打开不可显示"));
                }
                if (path == slowRead) return new HeldExamPlanRead(ExamPlanBytes("迟到读取不可显示"), enteredRead,
                    releaseRead, main.Dispatcher.CheckAccess);
                return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            }));
            try
            {
                var opening = SelectExamPlanForTest(exam, slowOpen);
                var cancel = Button(exam, "CancelPlanReadButton");
                PumpUntil(() => enteredOpen.Task.IsCompleted && cancel.IsVisible, "read state did not expose cancellation during held FileStream open");
                Assert(!enteredOpen.Task.Result && !opening.IsCompleted && !present.IsEnabled, "FileStream open ran on the dispatcher or left the old plan usable");
                bool dispatched = false;
                _ = main.Dispatcher.InvokeAsync(() => dispatched = true);
                PumpUntil(() => dispatched, "WPF dispatcher did not respond while the file open was blocked");
                cancel.BringIntoView(); main.UpdateLayout();
                Snapshot(main, "examaware-reading-cancellable-840-600.png");
                Click(exam, "CancelPlanReadButton");
                PumpUntil(() => prepare.IsEnabled && !cancel.IsVisible, "cancelling did not reopen choice while old IO was still blocked");
                Assert(((TextBlock)exam.FindName("PlanOperationText")).Text.Contains("已取消读取") &&
                    Button(exam, "RetryPlanButton").IsEnabled && !present.IsEnabled, "cancel did not leave a retryable selection");
                string newer = Path.Combine(input, "picked-after-cancel.json");
                File.WriteAllBytes(newer, ExamPlanBytes("取消后选择的新方案"));
                See("取消后选择的新方案", SelectExamPlanForTest(exam, newer));
                releaseOpen.Set();
                PumpUntil(() => opening.IsCompleted, "late file open did not settle");
                opening.GetAwaiter().GetResult();
                Assert(Volatile.Read(ref pipeWrites) == 3 && Summary().Contains("取消后选择的新方案") && FileLabel().Contains("picked-after-cancel.json"),
                    "late cancelled file open overwrote the selected path/summary or sent a mutation");
                Checks.Add("T15 held file open stays off dispatcher; cancel immediately allows a new selection and the delayed old read cannot replace its summary or send a prepare");

                var reading = SelectExamPlanForTest(exam, slowRead);
                PumpUntil(() => enteredRead.Task.IsCompleted && cancel.IsVisible, "fixture did not reach held Read with cancel visible");
                Assert(!enteredRead.Task.Result && !reading.IsCompleted, "bounded file read ran on the WPF dispatcher or completed ahead of its gate");
                Click(main, "ExamAwareBack", true);
                Assert(!panel.IsVisible, "navigation was blocked by an in-progress file read");
                Reenter();
                string afterReturn = Path.Combine(input, "picked-after-return.json");
                File.WriteAllBytes(afterReturn, ExamPlanBytes("返回后选择的新方案"));
                See("返回后选择的新方案", SelectExamPlanForTest(exam, afterReturn));
                releaseRead.Set();
                PumpUntil(() => reading.IsCompleted, "late file read did not settle");
                reading.GetAwaiter().GetResult();
                Assert(Volatile.Read(ref pipeWrites) == 4 && Volatile.Read(ref bridgeWrites) == 4 && present.IsEnabled &&
                    Summary().Contains("返回后选择的新方案") && FileLabel().Contains("picked-after-return.json"),
                    "navigation-cancelled late bytes reached the Host or overwrote the recovered page");
                Checks.Add("T15 held bounded read stays off dispatcher; navigation/reentry preserve the same real window; superseded late bytes cannot send or overwrite new plan");
                Stage("Both held file stages passed");
            }
            finally { releaseOpen.Set(); releaseRead.Set(); open.SetValue(exam, originalOpen); }
            CheckExamPlanRetry(main, exam, input, ViewState()!, () => Volatile.Read(ref pipeWrites));
            Assert(Volatile.Read(ref bridgeWrites) == 5, "plan retry did not reach the bridge exactly once");
        }
        finally
        {
            Stage("Closing the WPF fixture and stopping the private Host");
            main.Close(); stop.Cancel();
            try { Task.WhenAll(proxy, peer).GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
            finally
            {
                Task.Run(async () => await host.DisposeAsync()).GetAwaiter().GetResult();
                foreach (string folder in new[] { input, root }.Distinct())
                {
                    // A localhost UNC input can be another name for the same directory.
                    if (!Directory.Exists(folder)) continue;
                    foreach (string file in Directory.EnumerateFiles(folder)) File.Delete(file);
                    Directory.Delete(folder);
                }
                Stage("Private Host stopped and isolated inputs removed");
            }
        }
    }

    private const BindingFlags ExamPlanPrivate = BindingFlags.Instance | BindingFlags.NonPublic;

    private static Task SelectExamPlanForTest(ExamAwareWindow exam, string path)
    {
        var selected = typeof(ExamAwareWindow).GetMethod("PrepareSelectedPlanAsync", ExamPlanPrivate);
        if (selected is not null) return (Task)selected.Invoke(exam, [path])!;
        // Reproduce the old post-picker path with the same file and real lost response; the old modal picker only provided the filename.
        typeof(ExamAwareWindow).GetField("_allowPreparedPlan", ExamPlanPrivate)!.SetValue(exam, false);
        ((TextBlock)exam.FindName("PlanFileText")).Text = "本次选择：" + Path.GetFileName(path);
        long revision = (long)typeof(ExamAwareWindow).GetField("_revision", ExamPlanPrivate)!.GetValue(exam)!;
        return (Task)typeof(ExamAwareWindow).GetMethod("RunAsync", ExamPlanPrivate)!.Invoke(exam,
            ["examaware.plan", false, null, revision, new ExamAwarePlanInput("prepare", Convert.ToBase64String(File.ReadAllBytes(path)))])!;
    }

    private static byte[] ExamPlanBytes(string examName) => Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
    {
        examName, message = "", examInfos = new[] { new { name = "隔离语文", start = "2026-12-03T09:00:00", end = "2026-12-03T10:00:00", alertTime = 5 } }
    }));

    private sealed class ExamPlanUiTarget : IExamAwareTarget
    {
        string IExamAwareTarget.Validate(string path) => path;
        void IExamAwareTarget.Open(string path, string? link) => throw new InvalidOperationException("No native exam application may start in the fixture.");
        IExamAwareProcess IExamAwareTarget.Capture(int processId, string path) => new ExamPlanUiProcess();
    }

    private sealed class ExamPlanUiProcess : IExamAwareProcess
    {
        public bool HasExited => false;
        public void Dispose() { }
    }

    private sealed class HeldExamPlanRead(byte[] bytes, TaskCompletionSource<bool> entered, ManualResetEventSlim release,
        Func<bool> onDispatcher) : MemoryStream(bytes)
    {
        private void Hold()
        {
            entered.TrySetResult(onDispatcher());
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new IOException("fixture did not release held file read");
        }
        public override int Read(byte[] buffer, int offset, int count) { Hold(); return base.Read(buffer, offset, count); }
        public override int Read(Span<byte> buffer) { Hold(); return base.Read(buffer); }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        { Hold(); return base.ReadAsync(buffer, cancellationToken); }
    }

    private static async Task ExamPlanUiBridge(ExamAwarePairing pairing, Action record, CancellationToken token)
    {
        using var peer = new TcpClient();
        await peer.ConnectAsync(IPAddress.Loopback, pairing.Port, token);
        var stream = peer.GetStream();
        var hello = await Protocol.ReadAsync<ExamAwareHello>(stream, token);
        Assert(ExamAwareService.Verify(pairing.Key, "host\n" + hello.Nonce, hello.Proof), "private bridge rejected Host challenge");
        string nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        await Protocol.WriteAsync(stream, new ExamAwareHello(2, "challenge", nonce,
            ExamAwareService.Sign(pairing.Key, $"peer-auth\n{hello.Nonce}\n{nonce}")), token);
        var auth = await Protocol.ReadAsync<ExamAwareHello>(stream, token);
        Assert(ExamAwareService.Verify(pairing.Key, $"host-auth\n{hello.Nonce}\n{nonce}", auth.Proof), "Host did not respond to the private challenge");
        long sequence = 0;
        Task Send<T>(string type, T model)
        {
            string payload = JsonSerializer.Serialize(model, Protocol.Json);
            long current = ++sequence;
            return Protocol.WriteAsync(stream, new ExamAwareFrame(2, type, current, payload,
                ExamAwareService.Sign(pairing.Key, ExamAwareService.FrameText("peer", hello.Nonce, nonce, current, type, payload))), token);
        }
        var sample = new ExamAwareSample("ExamAware", "1.6.1", "win32", true, false, CanSetAutoStart: true, CanPresent: true, Player: new(true, []));
        await Send("status", sample);
        var read = Protocol.ReadAsync<ExamAwareFrame>(stream, token);
        while (!token.IsCancellationRequested)
        {
            if (await Task.WhenAny(read, Task.Delay(600, token)) != read)
            { await Send("status", sample); continue; }
            var frame = await read;
            Assert(frame.Type == "command" && ExamAwareService.Verify(pairing.Key,
                ExamAwareService.FrameText("host", hello.Nonce, nonce, frame.Sequence, frame.Type, frame.Payload), frame.Proof), "unexpected private Host frame");
            var command = JsonSerializer.Deserialize<ExamAwarePlanWireCommand>(frame.Payload, Protocol.Json)!;
            Assert(command.Action == "plan.prepare" && command.DataBase64 is not null, "test would launch an exam player");
            record();
            byte[] content = Convert.FromBase64String(command.DataBase64!);
            using var parsed = JsonDocument.Parse(content);
            string name = parsed.RootElement.GetProperty("examName").GetString()!;
            var summary = new ExamAwarePlanSummary(Guid.NewGuid(), Convert.ToHexStringLower(SHA256.HashData(content)), name, "",
                [new("隔离语文", "2026-12-03T09:00:00", "2026-12-03T10:00:00", 5)]);
            await Send("plan.reply", new ExamAwarePlanAck(command.RequestId, "Prepared", summary));
            read = Protocol.ReadAsync<ExamAwareFrame>(stream, token);
        }
    }
}
