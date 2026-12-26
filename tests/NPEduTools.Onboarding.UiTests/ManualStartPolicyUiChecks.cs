using System.Collections.Concurrent;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using NPEduTools.App;
using NPEduTools.Contracts;

internal static partial class Program
{
    private static void RunManualStartPolicyChecks()
    {
        string pipe = "NPEduTools.Test.manual-start-policy." + Guid.NewGuid().ToString("N");
        Guid instance = Guid.NewGuid(), ticket = Guid.NewGuid();
        string version = new('a', 64), mode = "unavailable";
        var writes = new ConcurrentQueue<HostRequest>();
        int policyReads = 0;
        string deviceList = "available";
        var manual = new ManualStudyState(Guid.NewGuid(), 1, null, "Idle", null, null, null, false, null);
        var device = new NoiseDevice("synthetic-classroom", "教室麦克风");
        NoiseState Signal(ManualStudyState m) => new(instance, 1, m.State is "Starting" or "Active" ? m.State : "Idle",
            m.State == "Active" ? "正在采集教室麦克风。" : "", device.Id, device.Name, null, m.State == "Active" ? -48 : null,
            m.State == "Active" ? "Good" : "NoSignal", null, [], SessionId: m.SessionId, SelectedDeviceId: device.Id);
        using var stop = new CancellationTokenSource();
        var server = Task.Run(() => WorkspaceProxy(pipe, request =>
        {
            var current = Volatile.Read(ref manual);
            string rule = Volatile.Read(ref mode);
            var protection = new NoiseProtectionState(false, true, instance, null, ManagementSource: "School",
                ClassroomPolicy: new(version, "deny", "deny", StartManualStudy: rule));
            HostResponse Success() => new(1, request.RequestId, "Succeeded", null, "", Noise: Signal(current), ManualStudy: current);
            HostResponse Reject(string code, string message) => new(1, request.RequestId, "Rejected", code, message);
            HostResponse reply;
            switch (request.Capability)
            {
                case "noise.status":
                case "manual.study.status":
                    reply = Success(); break;
                case "noise.devices":
                    var list = Volatile.Read(ref deviceList);
                    if (list == "disconnected") throw new System.IO.IOException("Device list interrupted");
                    reply = Success() with { NoiseDevices = list == "empty" ? [] : [device] }; break;
                case ClassroomActionAccess.ManualStudyStatusCapability:
                    Interlocked.Increment(ref policyReads);
                    reply = rule switch {
                        "unavailable" => Reject("PolicyUnavailable", "暂无法读取学校策略"),
                        "old" => Reject("UnknownCapability", "旧版后台"),
                        _ => Success() with { NoiseProtection = protection }
                    };
                    break;
                case "noise.management.command":
                    writes.Enqueue(request);
                    reply = Success() with { NoiseProtection = protection with { Ticket = ticket } }; break;
                case "manual.study.command":
                    writes.Enqueue(request);
                    var command = request.ManualStudy!;
                    current = command.Action == "start" ? new(current.InstanceId, current.Revision + 1, Guid.NewGuid(),
                        command.StartUtc.HasValue ? "Waiting" : "Starting", null, command.StartUtc ?? DateTimeOffset.UtcNow,
                        command.EndUtc, command.EndUtc.HasValue, command.HideSeconds) :
                        current with { Revision = current.Revision + 1, State = current.State == "Waiting" ? "Cancelled" : "Stopped",
                            Reason = current.State == "Waiting" ? "CancelledBeforeStart" : "UserEnded" };
                    Volatile.Write(ref manual, current);
                    reply = Success(); break;
                default:
                    writes.Enqueue(request);
                    reply = Reject("ProbeUnexpectedCapability", "Unexpected fixture request"); break;
            }
            return Task.FromResult(reply);
        }, stop.Token));
        // The controller starts polling in its constructor. Create it in the same UI context as the running shell.
        var window = Dispatcher.CurrentDispatcher.Invoke(() => new NoiseWindow(pipe), DispatcherPriority.Normal);
        try
        {
            Exercise(window, _ =>
            {
                var start = Button(window, "StartButton");
                string Label(string id) => ((TextBlock)window.FindName(id)).Text;
                void Submit() => Click(window, "StartButton");
                void ExpectEnded()
                {
                    try { PumpUntil(() => start.IsVisible && start.IsEnabled, "start action did not become available"); }
                    catch (InvalidOperationException error)
                    {
                        throw new InvalidOperationException(error.Message + " / " + Label("ManualHeading") + " / " +
                            Label("ManualActionHint") + " / " + Label("StateText") + " / " + Label("MessageText"), error);
                    }
                }
                ExpectEnded();
                Submit();
                PumpUntil(() => start.IsEnabled && Label("MessageText").Contains("无法核实操作权限"), "status failure silently allowed a start");
                Volatile.Write(ref mode, "deny");
                Submit();
                PumpUntil(() => start.IsEnabled && Label("MessageText").Contains("学校已禁止"), "school denial not visible");
                Assert(writes.IsEmpty, "denial/status failure dispatched a grant or manual command");
                Checks.Add("A failed v4 status and an explicit school denial emit no grant or start.");

                // Use the normal reservation fields and focus the same buttons as a classroom operator.
                window.MinHeight = 0; window.Width = 840; window.Height = 480;
                ((RadioButton)window.FindName("UseStart")).IsChecked = true;
                ((DatePicker)window.FindName("ManualStartDate")).SelectedDate = DateTime.Today.AddDays(1);
                ((TextBox)window.FindName("ManualStartTime")).Text = "09:15";
                Assert(window.MessageText.IsVisible && Label("MessageText").Contains("学校已禁止"),
                    "editing the draft erased a school denial");
                window.ManualDeviceSettings.IsExpanded = true;
                Volatile.Write(ref deviceList, "empty");
                Click(window, "RefreshButton");
                PumpUntil(() => window.RefreshButton.IsEnabled && window.ManualDeviceFeedback.Text.Contains("没有可用麦克风"),
                    "no device feedback for an empty list");
                Assert(!start.IsEnabled && window.ManualActionHint.Text.Contains("麦克风") && !window.ManualDraftSummary.IsVisible &&
                    Label("MessageText").Contains("学校已禁止"), "empty device list lost its blocking hint or replaced the denial");
                Volatile.Write(ref deviceList, "available");
                Click(window, "RefreshButton");
                ExpectEnded();
                Assert(Label("MessageText").Contains("学校已禁止") && window.ManualDeviceFeedback.Text.Contains("已更新") &&
                    writes.IsEmpty, "device recovery erased denial or issued a command");
                Volatile.Write(ref deviceList, "disconnected");
                Click(window, "RefreshButton");
                PumpUntil(() => window.ManualDeviceFeedback.IsVisible && window.ManualDeviceFeedback.Text.Contains("无法刷新"),
                    "interrupted device request left a stale success or no feedback");
                Volatile.Write(ref deviceList, "available");
                Click(window, "RefreshButton");
                PumpUntil(() => window.ManualDeviceFeedback.Text.Contains("已更新") && start.IsEnabled,
                    "retry did not restore the device list");
                window.ManualDeviceSettings.IsExpanded = false;
                Checks.Add("Editing and refreshing preserve policy denial. Missing microphones disable submission until restored");
                Volatile.Write(ref mode, "both");
                var verification = window.ManualVerification;
                void Press(Button button) => button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                void OpenVerification()
                {
                    Submit();
                    PumpUntil(() => verification.IsVisible, "manual start did not present inline verification");
                    window.UpdateLayout();
                    Assert(Window.GetWindow(verification) == window && !start.IsVisible && !window.ManualPageScroll.IsVisible &&
                        !Application.Current.Windows.OfType<NoiseManagementDialog>().Any(d => d.IsVisible),
                        "manual start opened another window or left its draft actions accessible");
                }
                OpenVerification();
                verification.ManagementPassword.Password = "discard-on-cancel";
                Press(verification.CancelManagement);
                PumpUntil(() => start.IsEnabled && Label("MessageText").Contains("预约未提交"), "verification cancel lost original reservation");
                Assert(writes.IsEmpty && verification.ManagementPassword.Password.Length == 0 &&
                    window.ManualStartTime.Text == "09:15" && System.Windows.Input.FocusManager.GetFocusedElement(window) == start,
                    "cancel retained credentials, submitted a request or lost the draft or focus");
                OpenVerification();
                var wait = Stopwatch.StartNew();
                Assert(verification.ManagementHeading.Text.Contains("预约手动自习") &&
                    verification.ManagementTarget.Text.Contains("09:15") && verification.TargetDetail.Text.Contains(device.Name) &&
                    verification.PolicyHint.Text.Contains("同时验证") && verification.UsbInstructions.Text.Contains("预约受理后即可拔出") &&
                    verification.UsbHint.IsVisible && verification.ManagementPassword.IsVisible &&
                    Equals(verification.SubmitManagement.Content, "验证并保存预约"), "reservation lost its time, device or factors");
                var scroll = verification.VerificationScroll;
                Assert(scroll.ComputedVerticalScrollBarVisibility != Visibility.Visible && scroll.ScrollableHeight == 0,
                    $"reservation fits but shows a scrollbar: {scroll.ExtentHeight:F1} / {scroll.ViewportHeight:F1}");
                Snapshot(window, "02-narrow-reservation-verification.png");
                window.Height = 300;
                PumpUntil(() => scroll.ScrollableHeight > 0 && scroll.ComputedVerticalScrollBarVisibility == Visibility.Visible,
                    "a genuinely short reservation did not allow scrolling");
                scroll.ScrollToEnd();
                PumpUntil(() => scroll.VerticalOffset >= scroll.ScrollableHeight - 1, "short reservation cannot reach the actions");
                Reachable(window, verification.SubmitManagement);
                window.Height = 480;
                verification.ManagementPassword.Password = "short";
                Press(verification.SubmitManagement);
                Assert(verification.ManagementError.Text.Contains("8–128 个字符") && writes.IsEmpty, "short password reached Host");
                PumpUntil(() => wait.Elapsed.TotalSeconds >= 5.3, "verification wait did not elapse", 8);
                verification.ManagementPassword.Password = "isolated-classroom-pass";
                Press(verification.SubmitManagement);
                Press(verification.SubmitManagement);
                PumpUntil(() => Label("ManualHeading").Contains("已预约"), "reservation did not survive verification beyond five seconds");
                var issued = writes.ToArray();
                Assert(issued is [{ NoiseManagement: { Purpose: "start-manual-study" } grant }, { ManualStudy: { Action: "start" } command }] &&
                    grant.ClassroomPolicyVersion == version && grant.TargetRequestId == issued[1].RequestId && grant.ManualStudyTarget == command &&
                    issued[1].NoiseAuthorization == ticket && command.DeviceId == device.Id && command.StartUtc is not null,
                    "verification or sent ticket escaped its original reservation, device, revision or request");
                Assert(Label("ManualStatus").Contains("尚未开始采集") && Button(window, "StopButton").IsEnabled,
                    "an accepted reservation claimed that capture had already started");
                Snapshot(window, "03-narrow-reservation-accepted.png");
                Checks.Add("Both-factor reservation keeps its request, device and time beyond the five-second transport timer. Cancel sends nothing.");
                Volatile.Write(ref mode, "deny");
                int readsBeforeEnd = Volatile.Read(ref policyReads);
                Click(window, "StopButton"); ExpectEnded();
                Assert(writes.Last() is { ManualStudy.Action: "end", NoiseAuthorization: null } && readsBeforeEnd == Volatile.Read(ref policyReads),
                    "cancelling an accepted reservation used initiation permission");
                Checks.Add("A later deny still allows cancellation of the original reservation without a policy read or ticket.");

                ((RadioButton)Find(window, "ManualStartNow")).IsChecked = true;
                Volatile.Write(ref mode, "either");
                int writesBeforeImmediate = writes.Count;
                OpenVerification();
                Assert(verification.ManagementHeading.Text.Contains("开始手动自习") &&
                    verification.ManagementTarget.Text.Contains("立即开始") && Equals(verification.SubmitManagement.Content, "验证并开始自习") &&
                    !verification.UsbInstructions.Text.Contains("预约"), "immediate start retained the reservation context");
                verification.ManagementPassword.Password = "discard-on-switch";
                verification.UsbChoice.IsChecked = true;
                Assert(verification.ManagementPassword.Password.Length == 0 && verification.UsbHint.IsVisible &&
                    !verification.ManagementPassword.IsVisible, "switching to USB retained a password");
                Press(verification.CancelManagement);
                ExpectEnded();
                Assert(writes.Count == writesBeforeImmediate, "cancelled immediate start requested a ticket");
                Checks.Add("Immediate start clears reservation details and discards the password on switch to USB.");
                Volatile.Write(ref mode, "usb");
                OpenVerification();
                Assert(!verification.ManagementPassword.IsVisible && !verification.FactorChoices.IsVisible &&
                    verification.UsbHint.IsVisible, "USB-only start requested a password");
                Press(verification.SubmitManagement);
                PumpUntil(() => Label("ManualHeading").Contains("正在启动"), "USB grant did not start the immediate session");
                var usbPair = writes.Skip(writesBeforeImmediate).ToArray();
                Assert(usbPair is [{ NoiseManagement: { Secret: null, Purpose: "start-manual-study" } usb },
                    { ManualStudy: { Action: "start", StartUtc: null } immediate }] &&
                    usb.ManualStudyTarget == immediate && usb.TargetRequestId == usbPair[1].RequestId &&
                    usbPair[1].NoiseAuthorization == ticket, "USB start lost the original command or submitted a password");
                Click(window, "StopButton"); ExpectEnded();
                Checks.Add("USB-only immediate start issues one grant for the original request without a password.");
                Volatile.Write(ref mode, "allow");
                Submit();
                PumpUntil(() => Label("ManualHeading").Contains("正在启动"), "immediate initiation did not distinguish startup from sampling");
                var pair = writes.TakeLast(2).ToArray();
                Assert(pair is [{ NoiseManagement: { Secret: null, ManualStudyTarget.StartUtc: null } allowed }, { ManualStudy.Action: "start" }] &&
                    allowed.TargetRequestId == pair[1].RequestId && pair[1].NoiseAuthorization == ticket, "allow failed to obtain a scoped grant");
                Volatile.Write(ref manual, Volatile.Read(ref manual) with { State = "Active" });
                PumpUntil(() => Label("ManualHeading").Contains("进行中") && Label("LevelText").Contains("48"), "active signal and manual state did not appear together");
                window.Width = 1160; window.Height = 780; window.UpdateLayout();
                Snapshot(window, "01-wide-manual-study-active.png");
                Volatile.Write(ref mode, "deny"); readsBeforeEnd = Volatile.Read(ref policyReads);
                Click(window, "StopButton"); ExpectEnded();
                Assert(writes.Last() is { ManualStudy.Action: "end", NoiseAuthorization: null } && readsBeforeEnd == Volatile.Read(ref policyReads),
                    "ending actual manual sampling used initiation permission");
                Checks.Add("Allow authorizes only the immediate start; Active comes from Host status, and a subsequent deny leaves End available.");
                Volatile.Write(ref mode, "old");
                int priorWrites = writes.Count;
                Submit();
                PumpUntil(() => Label("ManualHeading").Contains("正在启动"), "old Host did not retain its ordinary unprotected manual start");
                Assert(writes.Count == priorWrites + 1 && writes.Last() is { ManualStudy.Action: "start", NoiseAuthorization: null },
                    "explicit UnknownCapability did not retain the old command");
                var revoked = Volatile.Read(ref manual) with { State = "Cancelled", Reason = "CLASSROOM_POLICY_CHANGED" };
                Assert(ManualStudyPresentation.Heading(revoked).Contains("预约已取消") && ManualStudyPresentation.Details(revoked).Contains("学校授权已变化"),
                    "revoked reservation hid the reason for not starting");
                Checks.Add("Only explicit UnknownCapability takes the old start route. A revoked reservation names the changed authorization.");
                window.Shutdown();
            });
        }
        finally
        {
            window.Shutdown(); stop.Cancel();
            try { server.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
        }
    }
}
