using System.IO;
using System.Reflection;
using System.Windows;
using NPEduTools.App;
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
        Assert(exit.Recovery.Contains("授权退出") && exit.Wake.Contains("跳过") && exit.Alert == null, "expected exit");
        files.Write("lease.json", new GuardLease(id, new GuardProcess(1, 1), 2, false));
        Assert(!Read().Recovery.Contains("授权退出") && Read().Wake.Contains("跳过"), "exit followed a different host");
        files.Write("expected-exit.json", new GuardExpectedExit(Guid.NewGuid(), host, now.AddMinutes(10)));
        Assert(Read().Wake.Contains("核实"), "stale host or old exit used for wake plan");
        files.Stop(id, "Maintenance");
        Assert(Phase("RecoveryFailed").Paused && Read().Alert == null &&
            ClassroomGuardPresentation.Read(files, id, now, false, true, true).Paused, "maintenance reported as incident");
        Checks.Add("Guard generation, freshness, recovery, expected exit, maintenance and wake eligibility");
    }

    private static void CheckGuardNavigation(MainWindow window)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        void TaskState(LoginTaskRegistration state)
        {
            typeof(MainWindow).GetField("_managedLoginTask", flags)!.SetValue(window, new LoginTaskStatus(state, false));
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
        Open("GuardBack");
        Assert(window.GeneralSettingsPanel.IsVisible && window.LoginGuardLink.IsVisible, "did not return to startup");
        Open("HomeNav");
        Assert(!window.HomeGuardAlert.IsVisible, "normal startup created a home alert");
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
    }
}
