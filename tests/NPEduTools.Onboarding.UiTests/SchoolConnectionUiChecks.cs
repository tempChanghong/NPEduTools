using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using NPEduTools.App;
using NPEduTools.Contracts;

internal static partial class Program
{
    private static void RunSchoolConnectionChecks()
    {
        RunSchoolAdmissionJourney(occupied: false);
        RunSchoolAdmissionJourney(occupied: true);
        NpepState state = new(1, "ACTIVE", "OFFLINE", "证书恢复后将自动连接。", Error: "TLS_VALIDATION_FAILED",
            Origin: "https://school.example", LastReceivedAt: "2026-10-07T01:00:00Z",
            Catalogue: new() { ["credentialExpiresAt"] = "2027-01-04T06:00:00Z" });
        bool unavailable = false;
        bool invalidProtocol = false;
        bool accessDenied = false;
        var requests = new List<HostRequest>();
        var session = new NpepConnectionSession((request, _) =>
        {
            requests.Add(request);
            if (unavailable) throw new IOException("isolated Host unavailable");
            if (invalidProtocol) throw new InvalidDataException("isolated invalid Host receipt");
            if (accessDenied) throw new UnauthorizedAccessException("isolated Host access denied");
            if (request.Npep?.Action == "apply-class")
                return Task.FromResult(new HostResponse(Protocol.Version, request.RequestId, "Rejected", "FIXTURE", "学校暂未开放申请", Npep: state));
            return Task.FromResult(new HostResponse(Protocol.Version, request.RequestId, "Succeeded", null, "隔离状态", Npep: state));
        });
        session.RefreshAsync().GetAwaiter().GetResult();
        var settings = new NpepConnectionControl(); settings.Bind(session);
        var onboarding = new NpepConnectionControl(); onboarding.Bind(session);
        var panels = new Grid(); panels.ColumnDefinitions.Add(new()); panels.ColumnDefinitions.Add(new());
        for (int i = 0; i < 2; i++)
        {
            var content = new StackPanel();
            content.Children.Add(new TextBlock { Text = i == 0 ? "设置页共享控件" : "OOBE 共享控件", FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 0, 14) });
            content.Children.Add(i == 0 ? settings : onboarding);
            var scroll = new ScrollViewer { Content = content, Padding = new Thickness(18), VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            Grid.SetColumn(scroll, i); panels.Children.Add(scroll);
        }
        var fixture = new Window { Title = "学校互联提示 · 隔离控件测试", Width = 1180, Height = 780, Background = Brushes.White, Content = panels };
        Exercise(fixture, window =>
        {
            window.UpdateLayout();
            foreach (var view in new[] { settings, onboarding })
            {
                Assert(((TextBlock)Find(view, "NpepStatusTitle")).Text.Contains("自动重试"), "retry title binding missing");
                Assert(((TextBlock)Find(view, "NpepNextAction")).Text.Contains("每次仍验证证书"), "TLS validation advice missing");
                Assert(((TextBlock)Find(view, "NpepError")).Text.Contains("证书验证失败"), "Chinese cause binding missing");
                Assert(((TextBlock)Find(view, "NpepCredentialExpiry")).Text.Contains("2027-01"), "credential expiry missing");
                Assert(((TextBlock)Find(view, "NpepReceipt")).Text.Contains("2026-10-07") &&
                    !((TextBlock)Find(view, "NpepMessage")).IsVisible && !((TextBlock)Find(view, "NpepPairingStage")).IsVisible,
                    "bound summary lost the last receipt or repeated normal polling/setup text");
                Assert(!((Expander)Find(view, "NpepBindingManagement")).IsExpanded, "binding controls expanded before use");
                var expander = (Expander)Find(view, "NpepTechnicalDetailsPanel");
                Assert(!expander.IsExpanded, "technical details expanded by default");
            }
            Snapshot(window, "school-retry.png");
            var bindingPanel = (Expander)Find(settings, "NpepBindingManagement");
            bindingPanel.IsExpanded = true; window.UpdateLayout();
            Assert(((TextBox)Find(bindingPanel, "NpepCurrentOrigin")).Text == state.Origin &&
                ((Button)Find(bindingPanel, "NpepChangeProvider")).IsVisible && ((Button)Find(bindingPanel, "NpepUnpair")).IsVisible,
                "bound provider and removal controls must be reachable together");
            session.RefreshAsync().GetAwaiter().GetResult(); window.UpdateLayout();
            Assert(bindingPanel.IsExpanded && !((Expander)Find(onboarding, "NpepBindingManagement")).IsExpanded,
                "polling or another view changed the teacher's disclosure");
            bindingPanel.IsExpanded = false;
            var detailPanel = (Expander)Find(settings, "NpepTechnicalDetailsPanel");
            detailPanel.IsExpanded = true; window.UpdateLayout();
            var details = (TextBox)Find(settings, "NpepTechnicalDetails");
            Assert(details.IsReadOnly && details.IsVisible && details.Text.Contains("TLS_VALIDATION_FAILED"), "raw detail not copyable/visible");
            detailPanel.IsExpanded = false;
            Checks.Add("Two real shared controls show the same retry/cause/advice; collapsed details expand into a read-only diagnostic field");

            state = state with { Connection = "PAUSED", ReportingPaused = true, Error = null };
            session.RefreshAsync().GetAwaiter().GetResult(); window.UpdateLayout();
            Assert(!session.HasConfirmedReceipt, "paused connection retained the live confirmation mark");
            Assert(((TextBlock)Find(onboarding, "NpepStatusTitle")).Text.Contains("互联已暂停"), "shared pause title stale");
            Assert(OpenPauseAction(settings).Content.ToString() == "恢复互联", "resume button changed");
            state = state with { State = "SUSPENDED", Connection = "STOPPED", ReportingPaused = false, Error = "AUTH_INVALID" };
            session.RefreshAsync().GetAwaiter().GetResult(); window.UpdateLayout();
            Assert(((TextBlock)Find(settings, "NpepStatusTitle")).Text.Contains("已停用"), "suspension title missing");
            Assert(!session.CanPause && NoAvailableAction(onboarding, "NpepPause"), "suspended device shows pause/resume");
            Snapshot(window, "school-suspended.png");
            unavailable = true; session.RefreshAsync().GetAwaiter().GetResult(); window.UpdateLayout();
            Assert(((TextBlock)Find(onboarding, "NpepStatusTitle")).Text.Contains("未确认"), "missing Host retains old suspension/online title");
            Assert(!((TextBox)Find(settings, "NpepTechnicalDetails")).Text.Contains("AUTH_INVALID"), "old error survived missing snapshot");
            unavailable = false; state = state with { State = "ACTIVE", Connection = "ONLINE", Error = null };
            session.RefreshAsync().GetAwaiter().GetResult(); window.UpdateLayout();
            Assert(((TextBlock)Find(settings, "NpepStatusTitle")).Text.Contains("学校已收到设备状态"), "recovered online title missing");
            Assert(session.HasConfirmedReceipt && ((TextBlock)Find(settings, "NpepConnectionMark")).Text == "\uE930",
                "the online receipt and its icon disagree");
            Assert(!((TextBlock)Find(onboarding, "NpepError")).IsVisible, "recovered error still visible");
            Assert(requests.All(r => r.Capability == "npep.status" && r.Npep is null), "rendering or refreshing sent a mutation");
            Checks.Add("Shared bindings refresh pause/suspension/Host loss/recovery; existing buttons remain consistent; reads never create commands");

            session.DeviceName = "隔离设备草稿";
            invalidProtocol = true;
            Assert(!session.RefreshAsync().GetAwaiter().GetResult(), "invalid protocol was treated as a successful refresh");
            window.UpdateLayout();
            foreach (var view in new[] { settings, onboarding })
            {
                Assert(((TextBlock)Find(view, "NpepStatusTitle")).Text.Contains("未确认"), "invalid protocol retained the online title");
                Assert(!session.CanPause && NoAvailableAction(view, "NpepPause") && !session.CanUnpair && NoAvailableAction(view, "NpepUnpair"),
                    "invalid protocol retained school mutation controls");
                Assert(((Button)Find(view, "NpepRefresh")).IsEnabled, "invalid protocol blocked refresh");
            }
            Assert(!session.CanFinish && !session.IsWorking && session.DeviceName == "隔离设备草稿",
                "unknown school state completes onboarding, holds the gate or loses the local draft");
            Snapshot(window, "school-protocol-unconfirmed.png");
            invalidProtocol = false; state = state with { Revision = 2, ReportingPaused = true };
            Assert(session.RefreshAsync().GetAwaiter().GetResult(), "fresh school state did not recover"); window.UpdateLayout();
            foreach (var view in new[] { settings, onboarding })
                Assert(((TextBlock)Find(view, "NpepStatusTitle")).Text.Contains("互联已暂停") &&
                    OpenPauseAction(view).Content.ToString() == "恢复互联" &&
                    OpenPauseAction(view).IsEnabled, "valid recovery did not refresh both shared controls");
            Assert(requests.All(r => r.Capability == "npep.status" && r.Npep is null), "protocol recovery sent a mutation");
            Checks.Add("Invalid protocol clears both shared online views and completion eligibility; read-only refresh restores the latest paused state without losing the device draft");

            var previousContext = SynchronizationContext.Current;
            var eventContext = new QuickEventContext();
            Exception? eventError = null;
            void OnError(object sender, DispatcherUnhandledExceptionEventArgs args)
            { eventError = args.Exception; args.Handled = true; }
            Application.Current.DispatcherUnhandledException += OnError;
            SynchronizationContext.SetSynchronizationContext(eventContext);
            try
            {
                accessDenied = true;
                ((Button)Find(settings, "NpepRefresh")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                PumpUntil(() => eventContext.Active == 0, "school refresh event did not settle after access denial");
                var idle = Application.Current.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle).Task;
                PumpUntil(() => idle.IsCompleted, "school refresh exception dispatch did not settle");
                Assert(eventError is null, "school refresh event raised an unhandled " + eventError?.GetType().Name);
                window.UpdateLayout();
                foreach (var view in new[] { settings, onboarding })
                {
                    Assert(((TextBlock)Find(view, "NpepStatusTitle")).Text.Contains("未确认"), "access denial retained shared connected status");
                    Assert(!session.CanPause && NoAvailableAction(view, "NpepPause") && !session.CanUnpair && NoAvailableAction(view, "NpepUnpair") &&
                        ((Button)Find(view, "NpepRefresh")).IsEnabled, "access denial retained mutation controls or blocked recovery");
                }
                Assert(!session.CanFinish && !session.IsWorking && session.DeviceName == "隔离设备草稿",
                    "access denial allowed onboarding completion, held the request gate or discarded the draft");
                accessDenied = false; state = state with { Revision = 3, Connection = "ONLINE", ReportingPaused = false };
                Assert(session.RefreshAsync().GetAwaiter().GetResult(), "read-only refresh after access denial failed"); window.UpdateLayout();
                foreach (var view in new[] { settings, onboarding })
                    Assert(((TextBlock)Find(view, "NpepStatusTitle")).Text.Contains("学校已收到设备状态") &&
                        OpenPauseAction(view).IsEnabled, "fresh status failed to restore both shared views");
                Assert(requests.All(r => r.Capability == "npep.status" && r.Npep is null), "access recovery replayed a school mutation");
                Checks.Add("Access-denied real refresh event does not crash; both shared views become unknown and recover on read-only status without losing the draft or replaying commands");
            }
            finally
            {
                accessDenied = false;
                var idle = Application.Current.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle).Task;
                PumpUntil(() => idle.IsCompleted, "school access cleanup did not settle");
                Application.Current.DispatcherUnhandledException -= OnError;
                SynchronizationContext.SetSynchronizationContext(previousContext);
            }
            window.Close();
        });

        // Also verify the actual wizard at its minimum supported size, with the same isolated session.
        state = state with { State = "ACTIVE", Connection = "OFFLINE", ReportingPaused = false, Error = "TLS_VALIDATION_FAILED" };
        session.RefreshAsync().GetAwaiter().GetResult();
        var actionsType = typeof(OnboardingWindow).Assembly.GetType("NPEduTools.App.OnboardingActions")!;
        Action nothing = () => { };
        var actions = Activator.CreateInstance(actionsType, Enumerable.Repeat<object>(nothing, 9).ToArray())!;
        var constructor = typeof(OnboardingWindow).GetConstructors(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).Single();
        var wizard = (OnboardingWindow)constructor.Invoke(["NPEduTools.Test.connection-ui." + Guid.NewGuid().ToString("N"),
            new OnboardingState(Features: OnboardingFeatures.School, Step: "school"), (Action<OnboardingState>)(_ => { }),
            session, actions, (Action<bool>)(_ => { }), null]);
        wizard.Width = 720; wizard.Height = 600;
        Exercise(wizard, window =>
        {
            window.UpdateLayout();
            var school = (NpepConnectionControl)window.FindName("SchoolConnection");
            Assert(ReferenceEquals(school.DataContext, session), "actual OOBE uses another connection session");
            Assert(((TextBlock)Find(school, "NpepStatusTitle")).Text.Contains("自动重试"), "actual OOBE loses retry title");
            Assert(!((TextBlock)window.FindName("StepSubtitle")).IsVisible, "bound wizard still directs teacher to enter a new service address");
            CheckSchoolFirstScreen(school, (ScrollViewer)window.FindName("PageScroll"));
            Assert(Button(window, "NextButton").IsEnabled && Button(window, "NextButton").ActualHeight > 0,
                "minimum OOBE layout or offline pairing blocks the existing next button");
            Snapshot(window, "oobe-school-minimum.png");
            OpenPauseAction(school);
            ((Button)Find(school, "NpepUnpair")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            window.UpdateLayout();
            var review = (WorkspaceReview)school.FindName("RemovalReview");
            Assert(review.IsVisible && Window.GetWindow(review) == window, "setup opened an external removal prompt");
            ((Button)review.FindName("CancelButton")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Assert(!review.IsVisible && Button(window, "NextButton").IsEnabled, "setup did not return from removal");
            CheckPairingFeedback(window, school, (ScrollViewer)window.FindName("PageScroll"), "oobe");
            window.Close();
        });
        Assert(requests.All(r => r.Capability == "npep.status" && r.Npep is null), "OOBE rendering mutated school state");
        Checks.Add("Actual OOBE school step uses the shared session at 720x600; existing next action remains available for a completed offline pairing");

        var main = PrivateWorkspace("NPEduTools.Test.school-summary." + Guid.NewGuid().ToString("N"));
        typeof(MainWindow).GetField("_schoolConnection", WorkspaceFlags)!.SetValue(main, session);
        WorkspaceCall(main, "InitializeNpepConnection");
        Exercise(main, window =>
        {
            Click(window, "HomeSchoolConnection", true);
            window.Width = 900; window.Height = 650;
            window.UpdateLayout();
            var view = (NpepConnectionControl)window.FindName("SettingsSchoolConnection");
            var scroll = (ScrollViewer)window.FindName("SettingsScroll");
            CheckSchoolFirstScreen(view, scroll);
            Snapshot(window, "school-settings-summary.png");
            state = state with { Error = null };
            session.RefreshAsync().GetAwaiter().GetResult(); window.UpdateLayout();
            CheckSchoolFirstScreen(view, scroll, expectError: false);
            Assert(((TextBlock)Find(view, "NpepStatusTitle")).Text == "等待学校确认设备状态" &&
                ((TextBlock)Find(view, "NpepNextAction")).Text.Contains("后台会继续上报，无需重新配对"), "expiry without a network failure looked like a connection fault");
            Snapshot(window, "school-settings-waiting.png");
            state = state with { State = "UNPAIRED", Connection = "WAITING", Origin = null, Error = null, LastReceivedAt = null };
            session.RefreshAsync().GetAwaiter().GetResult(); window.UpdateLayout();
            Assert(((TextBox)Find(view, "NpepOrigin")).IsVisible && ((TextBlock)Find(view, "NpepPairingStage")).IsVisible &&
                ((Button)Find(view, "NpepInspect")).IsVisible, "pairing form remained folded after leaving the binding");
            state = state with { Origin = "https://school.example", Server = new JsonObject {
                ["serverInstanceId"] = Guid.NewGuid().ToString(), ["deploymentEpoch"] = Guid.NewGuid().ToString() },
                Catalogue = new JsonObject { ["items"] = new JsonArray(
                    new JsonObject { ["screenBindingId"] = "room-a", ["className"] = "一班" },
                    new JsonObject { ["screenBindingId"] = "room-b", ["className"] = "二班" }) } };
            session.RefreshAsync().GetAwaiter().GetResult(); window.UpdateLayout();
            var target = (ComboBox)view.FindName("RequestedClass");
            var secret = (PasswordBox)view.FindName("ClassManagementSecret");
            var serverConfirmation = (CheckBox)Find(view, "NpepServerConfirmed");
            Assert(serverConfirmation.IsVisible && serverConfirmation.IsEnabled && !target.IsVisible && !secret.IsVisible,
                "unverified service exposed class or password inputs");
            serverConfirmation.IsChecked = true; window.UpdateLayout();
            Assert(target.IsVisible && !secret.IsVisible && target.Items.Count == 2, "class catalogue should wait for a manual target");
            target.SelectedIndex = 0; window.UpdateLayout();
            var apply = (Button)Find(view, "NpepApplyClass");
            Assert(apply.IsVisible && apply.IsEnabled && secret.IsVisible, "class pairing fixture did not reach confirmed provider");
            apply.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Assert(((TextBlock)view.FindName("ClassInputMessage")).Text == "学校暂未开放申请",
                "class pairing replaced the school's rejection with an input error");
            var alternativeMethods = (Expander)view.FindName("WebPairingOptions");
            Assert(alternativeMethods.IsVisible && alternativeMethods.IsEnabled, "alternative routes are unreachable after checking a service");
            alternativeMethods.IsExpanded = true; window.UpdateLayout();
            var code = (TextBox)Find(view, "NpepWebPairingCode");
            Assert(code.IsVisible && code.IsEnabled, "web pairing code entry missing");
            secret.Password = "fixture-only"; code.Text = "ABCD1234";
            session.RefreshAsync().GetAwaiter().GetResult(); window.UpdateLayout();
            Assert(secret.Password == "fixture-only" && code.Text == "ABCD1234", "status poll erased pairing drafts");
            target.SelectedIndex = 1;
            Assert(secret.Password.Length == 0 && code.Text == "ABCD1234", "switching classes retained the previous class password");
            secret.Password = "fixture-only";
            state.Server!["deploymentEpoch"] = Guid.NewGuid().ToString();
            session.RefreshAsync().GetAwaiter().GetResult(); window.UpdateLayout();
            Assert(secret.Password.Length == 0 && code.Text.Length == 0 && !session.ServerConfirmed,
                "a new deployment at the same address inherited pairing drafts or consent");
            serverConfirmation.IsChecked = true; window.UpdateLayout();
            target.SelectedIndex = 0; window.UpdateLayout();
            Assert(secret.IsVisible, "new deployment could not explicitly select a class");
            secret.Password = "fixture-only";
            Click(window, "HomeNav"); window.UpdateLayout();
            Click(window, "HomeSchoolConnection", true); window.UpdateLayout();
            Assert(secret.Password.Length == 0 && target.SelectedIndex == -1, "inputs survived leaving the pairing form");
            target.SelectedIndex = 0; window.UpdateLayout();
            Assert(secret.IsVisible, "class target was not usable after returning");
            secret.Password = "fixture-only";
            ((Button)Find(view, "NpepEditServer")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent)); window.UpdateLayout();
            var editableAddress = (TextBox)Find(view, "NpepOrigin");
            Assert(editableAddress.IsVisible && editableAddress.IsEnabled && !session.ServerConfirmed, "edit school failed to reopen address entry");
            editableAddress.Text = "https://other-school.example";
            Assert(secret.Password.Length == 0 && code.Text.Length == 0, "changing school service retained pairing inputs");
            Checks.Add("Periodic reads preserve pairing drafts; switching classes, changing provider and leaving the form clear scoped inputs");
            state = state with { State = "APPROVED", Approval = new JsonObject {
                ["approvalId"] = Guid.NewGuid().ToString(), ["schoolName"] = "测试学校", ["screenBindingName"] = "测试大屏" } };
            session.RefreshAsync().GetAwaiter().GetResult(); window.UpdateLayout();
            var consent = (CheckBox)Find(view, "NpepBindingConfirmed");
            var confirm = (Button)Find(view, "NpepConfirm");
            Assert(((TextBlock)Find(view, "NpepBinding")).Text.Contains("测试学校") && consent.IsVisible && !confirm.IsEnabled,
                "approved pairing hid the ownership review or allowed unconfirmed binding");
            consent.IsChecked = true;
            Assert(confirm.IsEnabled, "reviewing the current binding did not enable the existing confirmation action");
            state = state with { State = "ACTIVE", Connection = "WAITING" };
            session.RefreshAsync().GetAwaiter().GetResult(); window.UpdateLayout();
            Assert(!((Expander)Find(view, "NpepBindingManagement")).IsExpanded && ((TextBlock)Find(view, "NpepReceipt")).Text.Contains("暂无"),
                "newly bound device exposed setup actions or fabricated a receipt");
            SizeFixtureWindow(window, new Size(840, 600));
            CheckPairingFeedback(window, view, scroll, "settings");
            window.Close();
        });
        Assert(requests.Count(r => r.Npep?.Action == "apply-class" && r.Npep.ScreenBindingId == "room-a") == 1 &&
            requests.All(r => r.Npep?.Action == "apply-class" || (r.Capability == "npep.status" && r.Npep is null)),
            "opening disclosures, editing inputs or changing pages issued an unexpected command");
        Checks.Add("Settings home entry shows status, receipt and guidance before scrolling; pairing and ownership consent stay inline until bound");
        RunClassCatalogueUiChecks();
        RunSchoolManagementChecks();
    }

    private static void CheckPairingFeedback(Window window, NpepConnectionControl view, ScrollViewer scroll, string surface)
    {
        const string expiry = "2031-04-07T19:30:00.000Z";
        NpepState Pending(string code, string id) => new(1, "PENDING", "WAITING", "等待学校管理员确认",
            Origin: "https://school.example", Pairing: new() { ["userCode"] = code, ["pairingId"] = id, ["expiresAt"] = expiry });
        var state = Pending("TEST2345", "first");
        var session = new NpepConnectionSession((request, _) =>
        {
            Assert(request.Capability == "npep.status" && request.Npep is null, "pairing feedback issued a command");
            return Task.FromResult(new HostResponse(1, request.RequestId, "Succeeded", null, "", Npep: state));
        });
        void Apply(NpepState next)
        {
            state = next;
            session.RefreshAsync().GetAwaiter().GetResult();
            window.UpdateLayout();
        }
        view.Bind(session);
        Apply(state);
        scroll.ScrollToTop();
        window.UpdateLayout();
        var copy = (Button)Find(view, "NpepCopyCode");
        var originalPosition = copy.TranslatePoint(new Point(), scroll);
        var feedback = view.CopyFeedback;
        bool busy = false;
        var writes = new List<string>();
        view.CopyPairingCode = text =>
        {
            writes.Add(text);
            if (busy) throw new System.Runtime.InteropServices.ExternalException("fixture: clipboard busy");
        };
        void CheckVisible(string name)
        {
            window.UpdateLayout();
            Assert((copy.TranslatePoint(new Point(), scroll) - originalPosition).Length < 1, "copy result moved the button");
            Snapshot(window, $"pairing-{surface}-{name}.png");
            var viewport = (FrameworkElement)scroll.Template.FindName("PART_ScrollContentPresenter", scroll);
            foreach (var item in new FrameworkElement[] { copy, feedback, (TextBlock)Find(view, "NpepPairingCode"),
                (TextBlock)Find(view, "NpepCodeExpiry") })
            {
                var bounds = item.TransformToAncestor(viewport).TransformBounds(new Rect(item.RenderSize));
                Assert(item.IsVisible && scroll.VerticalOffset == 0 && bounds.Top >= -1 && bounds.Bottom <= viewport.ActualHeight + 1 &&
                    bounds.Left >= -1 && bounds.Right <= viewport.ActualWidth + 1, $"{surface} {name} needs scrolling: {bounds} in {viewport.RenderSize}");
            }
        }

        view.LocalMessage.Text = "诊断摘要已保存到本机。";
        Press(copy);
        Apply(state with { Revision = 2 });
        Apply(state with { Revision = 3, Pairing = new() { ["pairingId"] = "first", ["userCode"] = "TEST2345",
            ["expiresAt"] = "2031-04-07T19:30:00+00:00" } });
        Assert(feedback.Text == "已复制", "a formatting-only timestamp change cleared the current result");
        Apply(Pending("TEST2345", "first"));
        Assert(feedback.Text == "已复制" && writes.SequenceEqual(["TEST2345"]) && view.LocalMessage.Text.Contains("已保存"),
            "a poll lost the result, rewrote the clipboard, or replaced diagnostics");
        Assert(((TextBlock)Find(view, "NpepCodeExpiry")).Text.Contains("本机 UTC") && session.TechnicalDetails.Contains(expiry) &&
            !session.TechnicalDetails.Contains("TEST2345"), "local deadline or technical timestamp missing, or code duplicated");
        CheckVisible("success");
        busy = true;
        Press(copy);
        Apply(state);
        Assert(feedback.Text.Contains("手动记录") && !feedback.Text.Contains("已复制"), "failed copy retained success");
        CheckVisible("busy");
        Apply(new(4, "UNPAIRED", "OFFLINE", "已取消"));
        Assert(feedback.Text.Length == 0, "cancel retained feedback");
        Apply(Pending("TEST6789", "second"));
        Assert(feedback.Text.Length == 0 && writes.Count == 2, "new application replayed the old copy");
        Snapshot(window, $"pairing-{surface}-new.png");
        busy = false;
        foreach (var next in new[] { Pending("TEST6789", "third"), Pending("TEST9999", "third"),
            Pending("TEST9999", "third") with { Origin = "https://other.example" } })
        {
            Press(copy);
            Assert(feedback.Text == "已复制", "current code could not be copied");
            Apply(next);
            Assert(feedback.Text.Length == 0, "a changed application inherited the previous result");
        }
        foreach (var closed in new[] { state with { Error = "PAIRING_EXPIRED" }, state with { Error = "PAIRING_CANCELLED" },
            state with { State = "APPROVED" }, state with { PairingSource = "REPLACEMENT" } })
        {
            Apply(Pending("TEST9999", "third"));
            Press(copy);
            int before = writes.Count;
            Apply(closed);
            copy.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Assert(!copy.IsVisible && feedback.Text.Length == 0 && writes.Count == before, "non-copyable application allowed stale copy");
        }
        Assert(session.Expiry.Contains("换机申请") && session.Expiry.Contains("本机 UTC"), "replacement deadline lost its context");
        Assert(((TextBlock)Find(view, "NpepRequestExpiry")).IsVisible, "replacement hid its deadline");
        Snapshot(window, $"pairing-{surface}-replacement.png");
        Apply(Pending("TEST6789", "fourth"));
        Press(copy);
        view.Bind(session);
        Assert(feedback.Text.Length == 0, "rebinding retained the old receipt");
        Checks.Add($"{surface}: inline pairing result fits first viewport, survives polls only for its own application, and stays separate from diagnostics. Clipboard simulated.");
    }

    private static Button OpenPauseAction(NpepConnectionControl view)
    {
        var management = (Expander)Find(view, "NpepBindingManagement");
        Assert(management.IsVisible && management.IsEnabled, "binding management cannot be opened");
        management.IsExpanded = true;
        view.UpdateLayout();
        var pause = (Button)Find(management, "NpepPause");
        Assert(pause.IsVisible, "pause/resume cannot be reached through binding management");
        return pause;
    }
    private static bool NoAvailableAction(NpepConnectionControl view, string id) => !FlowElements<Button>(view)
        .Any(button => AutomationProperties.GetAutomationId(button) == id && button.IsVisible && button.IsEnabled);

    private static void CheckSchoolFirstScreen(NpepConnectionControl view, ScrollViewer scroll, bool expectError = true)
    {
        Assert(scroll.VerticalOffset == 0, "school connection did not open at the top");
        var viewport = (FrameworkElement)scroll.Template.FindName("PART_ScrollContentPresenter", scroll);
        foreach (var id in new[] { "NpepStatusTitle", "NpepReceipt", "NpepError", "NpepNextAction" })
        {
            var element = (TextBlock)Find(view, id);
            if (id == "NpepError" && !expectError)
            {
                Assert(!element.IsVisible, "the previous connection error remained visible");
                continue;
            }
            var bounds = element.TransformToAncestor(viewport).TransformBounds(new Rect(element.RenderSize));
            Assert(element.IsVisible && !string.IsNullOrWhiteSpace(element.Text) && bounds.Top >= -1 &&
                bounds.Bottom <= viewport.ActualHeight + 1 && bounds.Left >= -1 && bounds.Right <= viewport.ActualWidth + 1,
                id + " was not readable in the first viewport");
        }
    }
}
