using System.IO;
using System.Reflection;
using System.Windows;
using NPEduTools.App;
using NPEduTools.Contracts;
using NPEduTools.Core;

internal static partial class Program
{
    private static void CheckClassroomGuardStates()
    {
        string directory = Path.Combine(_output, "guard-" + Guid.NewGuid().ToString("N"));
        var files = new GuardFiles(directory);
        var now = DateTimeOffset.UtcNow;
        var id = Guid.NewGuid();
        var host = GuardProcess.Current();
        ClassroomGuardPresentation Read(bool maintenance = false) =>
            ClassroomGuardPresentation.Read(files, id, now, maintenance, false, false);
        ClassroomGuardPresentation Phase(string phase, int seconds = 0, Guid? generation = null)
        {
            files.Write("status.json", new GuardStatus(generation ?? id, phase, 7, "private", now.AddSeconds(seconds), 1));
            var view = Read();
            Assert(!view.ToString().Contains("private"), "raw guard message leaked into diagnostics");
            return view;
        }
        Assert(Phase("RecoveryFailed").Alert == null, "missing registration accepted");
        files.Write("registration.json", new GuardRegistration(id, host, null));
        Assert(Phase("RecoveryFailed", generation: Guid.NewGuid()).Alert == null &&
            Phase("RecoveryFailed", -5).Alert == null && Phase("RecoveryLimit", 1).Alert == null,
            "wrong generation, expired or future guard report created an alert");
        File.WriteAllText(Path.Combine(directory, "status.json"), "{");
        Assert(Read().Alert == null, "unreadable guard report created an alert");
        Assert(Phase("Stopped").Recovery.Contains("待核实") && Read(true).Recovery.Contains("维护") &&
            Phase("SessionEnding").Paused && Phase("Armed").Recovery.Contains("自习保护") &&
            Phase("Recovering").Alert == null && Phase("Unknown").Alert == null, "unexpected guard phase");
        Assert(Phase("RecoveryLimit").Alert != null && Phase("RecoveryFailed").Alert != null &&
            Read(true).Alert == null && Phase("Watching").Alert == null, "guard fault did not clear");
        Assert(ClassroomGuardPresentation.Read(files, id, now, false, false, true).Alert == null,
            "an older failed request masked a live report");
        files.Write("expected-exit.json", new GuardExpectedExit(id, host, null));
        files.Write("wake.json", new GuardWakePlan(id, host, now, [new(now.AddDays(1), now.AddDays(1).AddMinutes(30))]));
        Assert(!Read().Recovery.Contains("授权退出") && Read().Wake.Contains("核实"), "unverified host identified");
        files.Write("managed-background.json", new GuardManagedBackground(id, true));
        files.Write("lease.json", new GuardLease(id, host, 1, false));
        files.Write("expected-exit.json", new GuardExpectedExit(Guid.NewGuid(), host, null));
        Assert(Read().Wake.Contains("自习开始前"), "future wake plan omitted");
        files.Write("wake.json", new GuardWakePlan(id, host, now, [new(now, now.AddMinutes(30))]));
        Assert(Read().Recovery.Contains("常驻") && Phase("ScheduledWake").Wake.Contains("允许唤醒"), "wake and managed state");
        files.Write("expected-exit.json", new GuardExpectedExit(id, host, now.AddMinutes(10)));
        var exit = Phase("Watching");
        Assert(exit.Recovery.Contains("授权退出") && exit.Wake.Contains("跳过") && exit.Alert == null &&
            !exit.InMaintenance, "expected exit");
        files.Write("lease.json", new GuardLease(id, new GuardProcess(1, 1), 2, false));
        Assert(!Read().Recovery.Contains("授权退出") && Read().Wake.Contains("跳过"), "exit followed a different host");
        files.Write("expected-exit.json", new GuardExpectedExit(Guid.NewGuid(), host, now.AddMinutes(10)));
        Assert(Read().Wake.Contains("核实"), "stale host or old exit used for wake plan");
        files.Stop(id, "Maintenance");
        Assert(Phase("RecoveryFailed").Paused && Read().Alert == null && Read().InMaintenance &&
            ClassroomGuardPresentation.Read(files, id, now, false, true, true).Paused, "maintenance reported as incident");
        Checks.Add("Guard generation, freshness, recovery, expected exit, maintenance and wake eligibility");
    }

    private static void CheckGuardNavigation(MainWindow window)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        void TaskState(LoginTaskRegistration state, bool maintenance = false)
        {
            typeof(MainWindow).GetField("_managedLoginTask", flags)!.SetValue(window, new LoginTaskStatus(state, maintenance));
            typeof(MainWindow).GetMethod("RefreshLoginStartup", flags)!.Invoke(window, null);
        }
        void Open(string name)
        {
            Click(window, name);
            window.UpdateLayout();
        }
        var model = (StatusViewModel)window.DataContext;
        model.Disconnected("fixture");
        TaskState(LoginTaskRegistration.Registered);
        Open("LoginGuardLink");
        Assert(window.GuardSettingsPanel.IsVisible && window.SettingsHeading.Text == "课堂守护" &&
            Equals(window.GuardNav.Tag, "active") && window.SettingsNav.Tag == null && !window.SettingsCategoryTabs.IsVisible &&
            window.ManagedLoginTaskRegistration.Text.Contains("已登记") && window.GuardConnection.Text.Contains("未连接") &&
            !window.GuardDiagnostics.IsExpanded && !window.GuardReport.IsVisible, "guard navigation or disconnected host");
        Snapshot(window, "classroom-guard-840-600.png");
        model.Apply(new(1, Guid.NewGuid(), Guid.NewGuid(), 1, Guid.NewGuid(), DateTimeOffset.UtcNow, "Connecting", null, "", null));
        Assert(window.GuardConnection.Text.Contains("已连接"), "ClassIsland connection confused with local host");
        CheckGuardPermissionsAndDiagnostics(window, model, Open);
        Open("GuardBack");
        Assert(window.GeneralSettingsPanel.IsVisible && window.LoginGuardLink.IsVisible, "did not return to startup");
        Open("HomeNav");
        Assert(!window.HomeGuardAlert.IsVisible, "normal startup created a home alert");
        TaskState(LoginTaskRegistration.Missing, true);
        Open("GuardNav");
        Open("GuardMaintenanceTab");
        Assert(window.GuardMaintenance.Text.Contains("正在维护") && !window.GuardDiagnosticSummary().Contains("请检查登录"),
            "authorized maintenance reported as a failure");
        Open("HomeNav");
        Assert(!window.HomeGuardAlert.IsVisible, "maintenance triggered a home warning");
        TaskState(LoginTaskRegistration.Disabled);
        Open("GuardNav");
        Assert(!window.GuardBack.IsVisible, "sidebar retained contextual return");
        Open("HomeNav");
        Assert(window.HomeGuardAlert.IsVisible, "disabled task omitted");
        Open("HomeGuardAlert");
        Assert(window.GuardSettingsPanel.IsVisible && window.GuardBack.IsVisible, "home alert did not open guard");
        TaskState(LoginTaskRegistration.Registered);
        Open("GuardBack");
        Assert(window.HomePage.IsVisible && !window.HomeGuardAlert.IsVisible, "recovered task retained warning");
        Open("GuardNav");
        Open("SettingsNav");
        Assert(window.GeneralSettingsPanel.IsVisible && window.GuardNav.Tag == null, "settings did not reset");
        Checks.Add("Guard links, disconnected host, independent ClassIsland state and home warning recovery at 840x600");
        CheckWebsiteGuard(window, model);
    }

    private static void CheckGuardPermissionsAndDiagnostics(MainWindow window, StatusViewModel model, Action<string> open)
    {
        var policy = new ClassroomActionPolicyState("private", "password", "deny", "usb", "either", "both", "password");
        var state = new NoiseProtectionState(false, true, Guid.NewGuid(), null, Ticket: Guid.NewGuid(),
            ManagementSource: "School", ClassroomPolicy: policy);
        static string[] Rules(NoiseProtectionState value, int version = 7) =>
            GuardPermission.Describe(value, version).Select(row => row.Requirement).ToArray();
        var active = Rules(state with { Protected = true });
        Assert(active[0].Contains("请先") && active[4] == "本班管理口令", "active monitoring constraint omitted");
        var pending = Rules(state with { ManagedBackground = true, ManagedBackgroundPolicyPending = true, Configured = false });
        Assert(pending[1].Contains("请用教师 U 盘") && pending[2].Contains("不可用") && pending[5].Contains("待核实"),
            "unavailable password or pending exit policy");
        var defaults = Rules(new(true, true, Guid.NewGuid(), null));
        Assert(defaults[0] == "本机管理口令" && defaults[5] == defaults[0] &&
            defaults[1..4].All(value => value == "无需额外验证"), "default management prompt applied to manual actions");
        Assert(Rules(state with { ClassroomPolicy = policy with { OpenStudyBanjian = "both" } })[3].Contains("不允许") &&
            Rules(state with { ClassroomPolicy = policy with { Version = "" } })[0] == "待核实",
            "unsupported board rule or unknown version treated as permission");
        Checks.Add("Six action rules distinguish defaults, management scope, active monitoring, USB alternatives and managed exit");

        open("GuardPermissionTab");
        HostResponse reply = new(1, Guid.NewGuid(), "Succeeded", null, "private", NoiseProtection: state);
        var unsupported = reply with { Outcome = "Rejected", ErrorCode = "UnknownCapability", NoiseProtection = null };
        string[] VisibleRules() => window.GuardPermissions.Items.Cast<GuardPermission>().Select(row => row.Requirement).ToArray();
        void Read(Func<string, HostResponse> query)
        {
            window.RefreshGuardPermissionsAsync(default, (key, _) => Task.FromResult(query(key))).GetAwaiter().GetResult();
            window.UpdateLayout();
        }
        Read(key => key == ClassroomActionAccess.StudyBanjianStatusCapability ? reply : unsupported);
        var shown = VisibleRules();
        Assert(shown[0] == "教师 U 盘" && shown[1].Contains("任选") && shown[2].Contains("两项") &&
            shown[3] == "本班管理口令" && shown[4].Contains("当前没有") && shown[5].Contains("不允许"), "wrong action labels");
        Snapshot(window, "guard-permissions-840-600.png");
        var source = new TaskCompletionSource<HostResponse>();
        var late = window.RefreshGuardPermissionsAsync(default, (_, _) => source.Task);
        int attempts = 0;
        Read(_ => { attempts++; return reply with { Outcome = "Rejected" }; });
        source.SetResult(reply);
        PumpUntil(() => late.IsCompletedSuccessfully, "old permission query did not complete");
        Assert(attempts == 1 && VisibleRules().All(row => row == "待核实"), "rejection downgraded or stale permission reused");
        foreach (var (capability, version) in new[] { (ClassroomActionAccess.ManualRecordingStatusCapability, 5),
            (ClassroomActionAccess.ManualStudyStatusCapability, 4), (ClassroomActionAccess.SwitchStatusCapability, 2),
            (ClassroomActionAccess.StatusCapability, 1) })
        {
            Read(key => key == capability ? reply : unsupported);
            var legacy = VisibleRules();
            Assert((legacy[0] == "待核实") == (version < 2) && (legacy[1] == "待核实") == (version < 4) &&
                (legacy[2] == "待核实") == (version < 5) && legacy[3] == "待核实" && legacy[5].Contains("不允许"),
                "legacy query exposed unsupported rules");
        }
        Read(_ => unsupported);
        Read(_ => throw new Exception("repeated legacy permission probe"));
        Assert(window.GuardPermissionHint.Text.Contains("不支持"), "unsupported permission query not identified");
        Checks.Add("Older hosts show only supported actions and stale replies cannot revive previous rules");

        open("GuardMaintenanceTab");
        window.RefreshGuardPermissionsAsync(default, (_, _) => throw new Exception("queried hidden permissions"))
            .GetAwaiter().GetResult();
        var update = new SoftwareUpdateStatus("MANAGED", Guid.NewGuid(), true, "private", SchoolName: "private",
            DeviceName: "private", State: "FAILED", Reason: "https://private", TargetVersion: "private");
        window.RememberUpdateCheck(update);
        string originalRun = window.ManagedLoginTaskRun.Text;
        window.GuardLogin.Text = window.WebsiteDetails.Text = window.ManagedLoginTaskRun.Text = "private";
        string summary = window.GuardDiagnosticSummary();
        window.ManagedLoginTaskRun.Text = originalRun;
        Assert(summary.Contains("更新未完成") && !summary.Contains("private") && !summary.Contains(state.InstanceId.ToString()) &&
            !summary.Contains(state.Ticket.ToString()!), "diagnostic summary leaked raw inputs or omitted the update outcome");
        window.RememberUpdateCheck(update with { Reason = "STATE_UNKNOWN" });
        Assert(!window.GuardDiagnosticSummary().Contains("更新未完成"), "old failure replayed after school disconnect");
        window.RememberUpdateCheck(update with { State = "DEFERRED" });
        model.Disconnected("private");
        Assert(!window.GuardDiagnosticSummary().Contains("已推迟"), "previous connection's maintenance output retained");
        model.Apply(new(1, Guid.NewGuid(), Guid.NewGuid(), 1, Guid.NewGuid(), DateTimeOffset.UtcNow, "Connecting", null, "", null));
        window.RememberUpdateCheck(update);
        window.GuardDiagnostics.IsExpanded = true;
        window.UpdateLayout();
        Assert(window.GuardReport.IsVisible && window.WebsiteDetails.IsVisible && !window.GuardPermissionPanel.IsVisible &&
            !window.GuardMaintenance.Text.Contains("未连接"),
            "maintenance records not consolidated");
        Snapshot(window, "guard-maintenance-840-600.png");
        open("GuardPermissionTab");
        Read(key => key == ClassroomActionAccess.StudyBanjianStatusCapability ? reply : unsupported);
        Assert(VisibleRules()[0] == "教师 U 盘", "new connection retained previous host capability ceiling");
        source = new();
        late = window.RefreshGuardPermissionsAsync(default, (_, _) => source.Task);
        open("GuardRuntimeTab");
        source.SetResult(reply);
        PumpUntil(() => late.IsCompletedSuccessfully, "hidden permission query did not finish");
        Assert(VisibleRules().All(row => row == "待核实"), "old permission response retained after leaving the page");
        Checks.Add("Maintenance unifies recent records and copies only formatted statuses, never credentials, IDs or free text");
    }

    private static void CheckWebsiteGuard(MainWindow window, StatusViewModel model)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var lesson = new WebsitePolicySummary("WRITTEN_PENDING", "GRADE", "LESSON", false, "BLOCK",
            3, 1, 2, 2, 0, now, null, now.AddMinutes(-1));
        var conflict = lesson with { Result = "CONFLICT", Installed = 1 };
        var partial = lesson with { Phase = "BREAK", Confirmed = 1, ObservedUtc = now };
        static HostResponse Reply(WebsitePolicySummary? state) =>
            new(Protocol.Version, Guid.NewGuid(), "Succeeded", null, "", WebsiteSummary: state);
        void Show(WebsitePolicySummary? state)
        {
            window.RefreshWebsiteGuardAsync(default, _ => Task.FromResult(Reply(state))).GetAwaiter().GetResult();
            window.UpdateLayout();
        }
        void Open(string name)
        {
            Click(window, name);
            window.UpdateLayout();
        }
        Open("HomeNav");
        Show(lesson);
        Assert(!window.HomeGuardAlert.IsVisible, "pending browser observations raised a fault");
        Show(conflict);
        Assert(window.HomeGuardAlert.IsVisible && window.HomeGuardMessage.Text.Contains("冲突"), "missing conflict link");
        Open("HomeGuardAlert");
        Assert(window.GuardWebsitePanel.IsVisible && !window.GuardRuntimeCard.IsVisible && !window.GuardDiagnostics.IsVisible &&
            window.WebsiteWrite.Text.Contains("冲突") && !window.GuardDiagnostics.IsExpanded, "wrong guard section");
        Snapshot(window, "website-conflict.png");
        Show(partial);
        Assert(window.WebsiteFeedback.Text.Contains("另有 1 个待确认") && window.WebsitePeriod.Text.Contains("课间") &&
            window.WebsiteSource.Text.Contains("年级") && !window.WebsiteDetails.IsVisible, "partial proof misrepresented");
        Snapshot(window, "website-break.png");
        Show(partial with { Held = true, Confirmed = 2 });
        Assert(window.WebsitePeriod.Text.Contains("沿用") && window.WebsiteFeedback.Text.Contains("2 个网站均有"), "held phase");
        Show(partial with { Confirmed = 0, ObservedUtc = now.AddMinutes(-6) });
        Assert(window.WebsiteFeedback.Text.Contains("未收到新的"), "expired feedback presented as current");
        Show(lesson with { Phase = "UNAVAILABLE", Active = 3, Installed = 3 });
        Assert(window.WebsitePeriod.Text.Contains("预设限制") && window.WebsiteFeedback.Text.Contains("等待"), "fallback block");
        Show(lesson with { Phase = "UNAVAILABLE", Active = 1, Installed = 1, UnavailableBehavior = "ALLOW" });
        Assert(window.WebsitePeriod.Text.Contains("预设放行") && window.WebsitePeriod.Text.Contains("1 个网站全天"), "fallback allow");
        Show(lesson with { Result = "CLEARED_PENDING", Phase = "NO_ACTIVE_PERIOD", Always = 0, Active = 0, Installed = 0 });
        Assert(window.WebsitePeriod.Text.Contains("无课时段") && window.WebsiteWrite.Text.Contains("等待"), "clearing overstated");
        Show(lesson with { Result = "FAILED", Installed = 0 });
        Assert(window.WebsiteWrite.Text.Contains("失败"), "write failure");
        Show(new("NOT_RECEIVED"));
        Assert(window.WebsiteSource.Text.Contains("尚未收到"), "missing policy interpreted as no restrictions");
        Show(lesson with { Source = "CLASS", Phase = null, Always = 3, Active = 3, Installed = 3, ReceivedUtc = null });
        Assert(window.WebsiteSource.Text.Contains("本班") && window.WebsiteSource.Text.Contains("本机记录") &&
            window.WebsitePeriod.Text.Contains("全天"), "offline cache or legacy rule source lost");
        Show(null);
        Assert(window.WebsiteSource.Text == "暂未核实" && window.WebsiteDetails.Text.Contains("上次本机核对"), "missing summary");
        Open("GuardBack");
        Assert(window.HomePage.IsVisible && !window.HomeGuardAlert.IsVisible, "stale website warning");
        Checks.Add("Guard website section separates source, schedule, writes, partial and expired Edge feedback and legacy Host replies");

        var pending = new TaskCompletionSource<HostResponse>();
        var late = window.RefreshWebsiteGuardAsync(default, _ => pending.Task);
        Show(partial);
        pending.SetResult(Reply(conflict));
        PumpUntil(() => late.IsCompletedSuccessfully, "old website query did not finish");
        Assert(!window.HomeGuardAlert.IsVisible && window.WebsitePeriod.Text.Contains("课间"), "older reply replaced a newer rule");
        var binding = new NpepState(1, "ACTIVE", "ONLINE", "fixture",
            Approval: new System.Text.Json.Nodes.JsonObject { ["schoolId"] = "first" });
        var session = new NpepConnectionSession((_, _) => Task.FromResult(Reply(null) with { Npep = binding }));
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(MainWindow).GetField("_schoolConnection", flags)!.SetValue(window, session);
        typeof(MainWindow).GetMethod("InitializeNpepConnection", flags)!.Invoke(window, null);
        session.RefreshAsync().GetAwaiter().GetResult();
        Show(conflict);
        window.RememberUpdateCheck(new("MANAGED", Guid.NewGuid(), true, "private", State: "FAILED"));
        Open("GuardNav");
        Open("GuardPermissionTab");
        var policyReply = Reply(null) with { NoiseProtection = new(false, true, Guid.NewGuid(), null) };
        window.RefreshGuardPermissionsAsync(default, (_, _) => Task.FromResult(policyReply)).GetAwaiter().GetResult();
        var delayedPolicy = new TaskCompletionSource<HostResponse>();
        var oldRead = window.RefreshGuardPermissionsAsync(default, (_, _) => delayedPolicy.Task);
        pending = new();
        late = window.RefreshWebsiteGuardAsync(default, _ => pending.Task);
        binding = binding with { Approval = new System.Text.Json.Nodes.JsonObject { ["schoolId"] = "second" } };
        session.RefreshAsync().GetAwaiter().GetResult();
        delayedPolicy.SetResult(policyReply);
        PumpUntil(() => oldRead.IsCompletedSuccessfully, "previous school's policy query did not finish");
        Assert(window.GuardPermissions.Items.Cast<GuardPermission>().All(row => row.Requirement == "待核实") &&
            !window.GuardDiagnosticSummary().Contains("更新未完成"), "old school's permission or update record retained");
        Open("HomeNav");
        pending.SetResult(Reply(conflict));
        PumpUntil(() => late.IsCompletedSuccessfully, "old school reply did not finish");
        Assert(!window.HomeGuardAlert.IsVisible && window.WebsiteSource.Text == "暂未核实" &&
            !window.WebsiteDetails.Text.Contains("上次本机核对"), "old school's state leaked into a new binding");
        window.RefreshWebsiteGuardAsync(default, _ => Task.FromResult(Reply(null) with
            { Outcome = "Rejected", ErrorCode = "UnknownCapability" })).GetAwaiter().GetResult();
        window.RefreshWebsiteGuardAsync(default, _ => throw new Exception("repeated unsupported probe")).GetAwaiter().GetResult();
        Assert(window.WebsiteSource.Text == "暂未核实", "legacy host interpreted as unprotected");
        binding = binding with { State = "UNPAIRED", Approval = null };
        session.RefreshAsync().GetAwaiter().GetResult();
        Checks.Add("Switching schools clears previous diagnostics and invalidates pending reads. Unsupported queries are not repeated");
        Show(partial);
        pending = new();
        late = window.RefreshWebsiteGuardAsync(default, _ => pending.Task);
        model.Disconnected("fixture");
        pending.SetResult(Reply(conflict));
        PumpUntil(() => late.IsCompletedSuccessfully, "disconnected query did not finish");
        Assert(!window.HomeGuardAlert.IsVisible && window.WebsiteSource.Text == "暂未核实", "late reply after disconnect");
        Open("GuardNav");
        Assert(window.GuardRuntimeCard.IsVisible && !window.GuardWebsitePanel.IsVisible, "guard opened the wrong default section");
        Open("GuardWebsiteTab");
        Assert(window.GuardWebsitePanel.IsVisible && window.WebsiteDetails.Text.Contains("上次本机核对"), "offline timestamp lost");
        Open("GuardRuntimeTab");
        Open("SettingsNav");
        Checks.Add("A late reply cannot replace a newer rule or restore the website warning after disconnection");
    }
}
