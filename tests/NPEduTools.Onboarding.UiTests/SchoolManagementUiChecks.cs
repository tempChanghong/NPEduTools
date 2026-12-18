using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using NPEduTools.App;
using NPEduTools.Contracts;

internal static partial class Program
{
    private static void RunSchoolManagementChecks()
    {
        string pipe = "NPEduTools.Test.school-management." + Guid.NewGuid().ToString("N");
        using var stop = new CancellationTokenSource();
        var state = new NpepState(42, "ACTIVE", "ONLINE", "已连接", Origin: "https://school.example",
            Approval: new JsonObject { ["schoolName"] = "示例学校", ["administrativeClassName"] = "高三（1）班",
                ["screenBindingName"] = "教室大屏", ["approvalId"] = Guid.NewGuid().ToString() });
        var access = new NoiseProtectionState(true, true, Guid.NewGuid(), Guid.NewGuid(), ManagementSource: "School");
        var ticket = Guid.NewGuid();
        var attempts = new ConcurrentQueue<NoiseManagementCommand>();
        var commands = new ConcurrentQueue<HostRequest>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = Task.Run(() => WorkspaceProxy(pipe, async request =>
        {
            HostResponse Reply(NoiseProtectionState? protection = null) =>
                new(Protocol.Version, request.RequestId, "Succeeded", null, "隔离回执", NoiseProtection: protection);
            if (request.Capability == "noise.management.status") return Reply(access);
            if (request.NoiseManagement is { } auth)
            {
                attempts.Enqueue(auth);
                if (attempts.Count == 1) await release.Task.WaitAsync(stop.Token);
                return Reply(access with { Ticket = ticket, SessionId = auth.Secret == "other-scope" ? Guid.NewGuid() : access.SessionId });
            }
            if (request.Npep is { } command)
            {
                commands.Enqueue(request);
                if (command.Action == "unpair")
                {
                    state = state with { Busy = true, OperationId = request.RequestId, Revision = 43 };
                    return Reply() with { Outcome = "Accepted", Npep = state };
                }
            }
            return Reply() with { Npep = state };
        }, stop.Token));
        var main = PrivateWorkspace(pipe);
        WorkspaceCall(main, "InitializeNpepConnection");
        var view = (NpepConnectionControl)main.FindName("SettingsSchoolConnection");
        var session = (NpepConnectionSession)view.DataContext;
        var review = (WorkspaceReview)view.FindName("RemovalReview");
        var cancel = (Button)review.FindName("CancelButton");
        var accept = (Button)review.FindName("AcceptButton");
        var verification = (WorkspaceVerification)view.FindName("ManagementPanel");
        var password = (PasswordBox)verification.FindName("ManagementPassword");
        var submit = (Button)verification.FindName("SubmitManagement");

        void Press(Button button)
        {
            button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            main.UpdateLayout();
        }
        void Read()
        {
            PumpUntil(() => session.CanRefresh, "connection read remained busy");
            var refresh = session.RefreshAsync();
            PumpUntil(() => refresh.IsCompleted, "connection read did not settle");
            refresh.GetAwaiter().GetResult();
            main.UpdateLayout();
        }
        void Open(string action)
        {
            PumpUntil(() => session.CanUnpair, "binding action unavailable");
            if (session.ShowBindingManagement) OpenPauseAction(view);
            Press((Button)Find(view, action));
            Assert(review.IsVisible && Window.GetWindow(review) == main && !((FrameworkElement)view.FindName("ConnectionOverview")).IsVisible &&
                FocusManager.GetFocusedElement(main) == cancel, "review did not replace school settings with cancel focused");
        }
        try
        {
            Exercise(main, window =>
            {
                Click(window, "HomeSchoolConnection", true);
                SizeFixtureWindow(main, new Size(840, 600));
                Read();
                OpenPauseAction(view);
                main.UpdateLayout();
                Snapshot(main, "school-management.png");
                Open("NpepChangeProvider");
                Read();
                Assert(review.IsVisible && ((TextBlock)review.FindName("Target")).Text.Contains("高三（1）班") &&
                    ((TextBlock)review.FindName("Detail")).Text.Contains("https://school.example"), "review lost the provider or class on poll");
                Reachable(main, cancel);
                Reachable(main, accept);
                Snapshot(main, "school-provider-review.png");
                cancel.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(cancel)!,
                    Environment.TickCount, Key.Escape) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
                Assert(!review.IsVisible && ((Expander)Find(view, "NpepBindingManagement")).IsExpanded,
                    "Escape lost binding management context");
                Open("NpepUnpair");
                var original = state;
                state = original with { Origin = "https://other-school.example" };
                Read();
                Press(accept);
                Assert(!review.IsVisible && attempts.IsEmpty && commands.IsEmpty, "different provider inherited old consent");

                state = new(44, "PENDING", "WAITING", "等待交接", Origin: original.Origin, PairingSource: "REPLACEMENT",
                    Pairing: new JsonObject { ["pairingId"] = "first" },
                    Catalogue: new JsonObject { ["replacementTarget"] = new JsonObject { ["screenName"] = "高三（1）班 · 教室大屏",
                        ["deviceName"] = "教学一体机", ["screenBindingId"] = "one" } });
                Read();
                Open("NpepUnpair");
                Assert(Equals(accept.Content, "取消本次换机申请") && ((TextBlock)review.FindName("Detail")).Text.Contains("教学一体机"),
                    "candidate removal looked like unbinding the original device");
                Snapshot(main, "school-replacement-review.png");
                state = state with { Pairing = new JsonObject { ["pairingId"] = "second" } };
                Read();
                Assert(!review.IsVisible, "a different request inherited replacement cancellation");
                state = original;
                Read();
                Press(OpenPauseAction(view));
                PumpUntil(() => password.IsVisible, "protected pause did not offer cancellation");
                password.Password = "fixture-only";
                Press((Button)verification.FindName("CancelManagement"));
                PumpUntil(() => !password.IsVisible && session.CanPause, "cancelling verification left the page locked");
                Assert(password.Password.Length == 0 && attempts.IsEmpty && commands.IsEmpty,
                    "cancelled verification retained input or contacted the authorization endpoint");
                Press(OpenPauseAction(view));
                PumpUntil(() => password.IsVisible, "protected pause did not request inline verification");
                password.Password = "fixture-only";
                Press(submit);
                PumpUntil(() => attempts.Count == 1, "verification was not requested");
                Click(main, "HomeNav");
                release.TrySetResult();
                PumpUntil(() => session.CanRefresh, "leaving the password page blocked the shared session");
                Assert(password.Password.Length == 0 && commands.IsEmpty, "late authorization paused a hidden connection");

                Click(main, "HomeSchoolConnection", true);
                Read();
                Open("NpepChangeProvider");
                Press(accept);
                Press(accept);
                PumpUntil(() => password.IsVisible, "protected unpair did not request inline verification");
                main.UpdateLayout();
                Assert(Window.GetWindow(password) == main && !review.IsVisible && password.Password.Length == 0,
                    "verification opened elsewhere or retained another operation's password");
                Reachable(main, submit);
                Snapshot(main, "school-verification.png");
                password.Password = "other-scope";
                Press(submit);
                PumpUntil(() => submit.IsEnabled && ((TextBlock)verification.FindName("ManagementError")).Text.Contains("不符"),
                    "a ticket from a different session was not rejected");
                Assert(commands.IsEmpty && password.Password.Length == 0, "verification leaked input or accepted the wrong ticket");
                password.Password = "fixture-only";
                Press(submit);
                Press(submit);
                PumpUntil(() => session.Revision == 43 && session.CanRefresh, "unpair acceptance did not arrive");
                var origin = (TextBox)view.FindName("OriginInput");
                Assert(!origin.IsVisible, "provider editor appeared before the Host confirmed release");
                state = new(44, "UNPAIRED", "DISABLED", "已解除绑定", OperationId: commands.Single().RequestId);
                Read();
                PumpUntil(() => origin.IsVisible && FocusManager.GetFocusedElement(main) == origin,
                    "confirmed provider change did not focus the service address");
                Assert(origin.SelectedText == original.Origin, "the previous address was not ready for replacement");
                var sent = commands.Single();
                Assert(sent.Npep == new NpepCommand("unpair", 42) && sent.NoiseAuthorization == ticket &&
                    attempts.Count == 3 && attempts.Last().TargetRequestId == sent.RequestId && attempts.Last().Purpose == "change-environment" &&
                    !password.IsVisible && password.Password.Length == 0, "wrong unpair revision, scope or duplicate command");
                Checks.Add("School management stays inline across polling, provider and replacement changes, protected pause cancellation and scoped unpair authorization.");
                window.Close();
            });
        }
        finally
        {
            release.TrySetResult();
            main.Close();
            stop.Cancel();
            try { server.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
        }
    }
}
