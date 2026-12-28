using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Xml.Linq;
using NPEduTools.App;
using NPEduTools.Contracts;
using NPEduTools.Core;

internal static partial class Program
{
    // Exercise the policy states without registering any Windows tasks.
    private static void RunManagedLoginCopyChecks()
    {
        CheckClassroomGuardStates();
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var window = IsolatedMainWindow("NPEduTools.Test.login-copy." + Guid.NewGuid().ToString("N"));
        Exercise(window, owner =>
        {
            owner.Width = 840;
            owner.Height = 600;
            window.HomePage.Visibility = Visibility.Collapsed;
            window.SettingsPage.Visibility = window.GeneralSettingsPanel.Visibility = Visibility.Visible;
            void Refresh(bool reachable, bool pending)
            {
                typeof(MainWindow).GetField("_managedStartupReachable", flags)!.SetValue(window, reachable);
                typeof(MainWindow).GetField("_managedStartup", flags)!.SetValue(window, (true, pending));
                typeof(MainWindow).GetMethod("RefreshLoginStartup", flags)!.Invoke(window, null);
                owner.UpdateLayout();
            }
            Refresh(true, true);
            Assert(window.LoginStartupMessage.Text.Contains("退出方式待确认") && !window.LoginStartupToggle.IsVisible,
                "pending policy implied a confirmed exit rule or a personal startup choice");
            Refresh(true, false);
            Assert(window.LoginStartupMessage.Text.Contains("由学校设置决定") && window.LoginGuardLink.IsVisible,
                "school policy omitted the link to task status");
            window.LoginStartupMessage.BringIntoView();
            Snapshot(owner, "startup-policy.png");
            CheckGuardNavigation(window);
            Refresh(false, false);
            Assert(window.LoginStartupMessage.Text.Contains("待核对") && !window.ManagedLoginTaskDetails.IsVisible,
                "offline startup kept the confirmed policy");
            Checks.Add("Managed, pending and offline startup copy with simulated policy and no Windows task changes");
            owner.Close();
        });
    }

    private static void RunManagedLoginTaskChecks()
    {
        string pipe = "NPEduTools.Test.managed-login." + Guid.NewGuid().ToString("N");
        string root = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        var tasks = new GuardTasks(root, pipe, null);
        var registeredRoles = new HashSet<string>();
        using var identity = WindowsIdentity.GetCurrent();
        var files = GuardFiles.ForPipe(pipe);
        var window = IsolatedMainWindow(pipe);
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Application.Current.Dispatcher));
        dynamic scheduler = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", throwOnError: true)!)!;
        dynamic? folder = null;
        try
        {
            scheduler.Connect();
            folder = scheduler.GetFolder("\\");
            Exercise(window, owner =>
            {
                TextBlock Text(string name) => (TextBlock)owner.FindName(name);
                FrameworkElement Element(string name) => (FrameworkElement)owner.FindName(name);
                owner.Width = 840;
                owner.Height = 600;
                Element("HomePage").Visibility = Visibility.Collapsed;
                Element("SettingsPage").Visibility = Visibility.Visible;
                Element("GeneralSettingsPanel").Visibility = Visibility.Visible;
                Click(window, "LoginGuardLink");
                owner.UpdateLayout();

                void Refresh(bool connected = true, bool managed = true)
                {
                    typeof(MainWindow).GetField("_nextManagedStartupCheck", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .SetValue(window, DateTimeOffset.MinValue);
                    using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                    using var server = connected ? new NamedPipeServerStream(pipe, PipeDirection.InOut, 1,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly) : null;
                    Task reply = server is null ? Task.CompletedTask : Task.Run(async () =>
                    {
                        await server.WaitForConnectionAsync(limit.Token);
                        var request = await Protocol.ReadAsync<HostRequest>(server, limit.Token);
                        Assert(request.Capability == "noise.management.status.classroom-policy", "unexpected check or write capability");
                        await Protocol.WriteAsync(server, new HostResponse(1, request.RequestId, "Succeeded", null, "fixture",
                            NoiseProtection: new(false, false, Guid.NewGuid(), null, ManagedBackground: managed)), limit.Token);
                    });
                    var poll = (Task)typeof(MainWindow).GetMethod("RefreshManagedStartupAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .Invoke(window, [limit.Token])!;
                    PumpUntil(() => poll.IsCompleted && reply.IsCompleted, "startup state reply did not finish");
                    poll.GetAwaiter().GetResult();
                    reply.GetAwaiter().GetResult();
                    owner.UpdateLayout();
                }

                void Register(string xml, string role = "Login")
                {
                    dynamic task = folder!.RegisterTask(tasks.Name(role), xml, 6, identity.User!.Value, null, 3, null);
                    registeredRoles.Add(role);
                    Marshal.FinalReleaseComObject(task);
                }

                Refresh();
                Assert(Text("LoginStartupMessage").Text.StartsWith("学校要求") &&
                    Text("ManagedLoginTaskRegistration").Text.Contains("缺失"), "managed policy was mistaken for a registered login task");
                Checks.Add("Managed policy with a missing Windows task is shown separately and cannot imply registration");
                Text("ManagedLoginTaskRegistration").BringIntoView();
                Snapshot(owner, "managed-login-missing-840-600.png");

                string definition = tasks.Definition("Login", highest: false);
                Register(definition);
                Refresh();
                Assert(Text("ManagedLoginTaskRegistration").Text.Contains("守护任务缺失") &&
                    Text("ManagedLoginTaskRun").Text.Contains("从未运行") && !tasks.ManagedStartupRegistered(),
                    "the login task alone was reported as ready or its real history was lost");
                Checks.Add("A lone login task exposes its history without claiming background startup is registered");

                var guard = XDocument.Parse(tasks.Definition("Guard", highest: false));
                var guardNamespace = guard.Root!.Name.Namespace;
                guard.Descendants(guardNamespace + "StartBoundary").Single().Value =
                    DateTime.UtcNow.AddDays(7).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);
                Register(guard.ToString(), "Guard");
                Register(tasks.Definition("App", highest: false), "App");
                var host = XDocument.Parse(tasks.Definition("Host", highest: false));
                var hostNamespace = host.Root!.Name.Namespace;
                host.Descendants(hostNamespace + "AllowStartOnDemand").Single().Value = "false";
                Register(host.ToString(), "Host");
                Refresh();
                Assert(Text("ManagedLoginTaskRegistration").Text.Contains("后台任务已禁用") && !tasks.ManagedStartupRegistered(),
                    "the host could not launch on demand but startup was reported ready");
                Register(tasks.Definition("Host", highest: false), "Host");
                Refresh();
                Assert(Text("ManagedLoginTaskRegistration").Text.Contains("守护登记缺失") && !tasks.ManagedStartupRegistered(),
                    "missing registration file was reported as ready");

                var registration = new GuardRegistration(Guid.NewGuid(), GuardProcess.Current(), null, root);
                files.Write("registration.json", registration);
                Refresh();
                Assert(Text("ManagedLoginTaskRegistration").Text.Contains("已登记") &&
                    Text("ManagedLoginTaskRun").Text.Contains("从未运行") && tasks.ManagedStartupRegistered(),
                    "the matching task group, registration file, or never-run status was not read");
                Checks.Add("Task Scheduler and the guard registration agree before reporting managed login readiness");
                string stopPath = Path.Combine(GuardFiles.DataDirectory(pipe), "guard", "stop.json");
                File.WriteAllText(stopPath, "{truncated");
                Refresh();
                Assert(Text("ManagedLoginTaskRegistration").Text.Contains("停机记录暂无法读取") && !tasks.ManagedStartupRegistered(),
                    "an unreadable stop record was treated as ready");
                File.Delete(stopPath);

                var disabled = XDocument.Parse(definition);
                var ns = disabled.Root!.Name.Namespace;
                disabled.Root.Element(ns + "Triggers")!.Element(ns + "LogonTrigger")!.Element(ns + "Enabled")!.Value = "false";
                Register(disabled.ToString());
                Refresh();
                Assert(Text("ManagedLoginTaskRegistration").Text.Contains("已禁用"), "disabled logon trigger was reported as registered");
                Checks.Add("Disabled logon trigger is classified independently from missing and matching");

                var conflicting = XDocument.Parse(definition);
                conflicting.Descendants(ns + "Arguments").Single().Value = "--fixture-not-the-installed-action";
                Register(conflicting.ToString());
                Refresh();
                Assert(Text("ManagedLoginTaskRegistration").Text.Contains("不匹配") &&
                    !Text("ManagedLoginTaskRun").Text.Contains("从未运行"), "foreign task was treated as ours or exposed its history");
                Checks.Add("A same-name task with a different action is reported as a conflict without borrowing its history");

                Register(definition);
                files.Stop(registration.Generation, "Maintenance");
                Refresh();
                Assert(Text("ManagedLoginTaskRegistration").Text.Contains("已登记") && Element("ManagedLoginTaskMaintenance").IsVisible,
                    "maintenance stop was hidden or conflated with a missing Windows task");
                Checks.Add("A current-generation maintenance stop stays visible alongside the known Windows registration");
                Snapshot(owner, "managed-login-maintenance-840-600.png");

                Refresh(connected: false);
                Assert(Text("LoginStartupMessage").Text.Contains("待核对") && !Element("ManagedLoginTaskDetails").IsVisible,
                    "offline page still advertised the previous managed status as current");
                Checks.Add("Lost Host withdraws the current claim, and reconnect restores it on the same window");
                Refresh();
                Assert(Element("ManagedLoginTaskDetails").IsVisible && Element("ManagedLoginTaskMaintenance").IsVisible,
                    "same-window reconnection did not restore current diagnostics");
                Refresh(managed: false);
                Click(window, "GuardBack");
                owner.UpdateLayout();
                Assert(!Element("ManagedLoginTaskDetails").IsVisible && Element("LoginStartupToggle").IsVisible,
                    "unmanaged mode still advertises school task diagnostics");
                Checks.Add("Unmanaged startup reuses its personal settings row and hides school diagnostics");
                owner.Close();
            });
        }
        finally
        {
            try { foreach (string role in registeredRoles) folder!.DeleteTask(tasks.Name(role), 0); }
            finally
            {
                if (folder is not null) Marshal.FinalReleaseComObject(folder);
                Marshal.FinalReleaseComObject(scheduler);
                foreach (string name in new[] { "stop.json", "registration.json" })
                {
                    var path = Path.Combine(GuardFiles.DataDirectory(pipe), "guard", name);
                    if (File.Exists(path)) File.Delete(path);
                }
                window.Close();
                SynchronizationContext.SetSynchronizationContext(previous);
            }
        }
    }
}
