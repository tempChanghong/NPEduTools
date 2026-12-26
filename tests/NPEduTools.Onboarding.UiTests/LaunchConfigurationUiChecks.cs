using System.IO.Pipes;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using NPEduTools.App;
using NPEduTools.Contracts;

internal static partial class Program
{
    private static Task LaunchConfigurationTask(MainWindow window, string method) =>
        (Task)typeof(MainWindow).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, null)!;
    private static void LaunchConfigurationSnapshot(MainWindow window, LaunchData data) =>
        typeof(MainWindow).GetMethod("ShowLaunchData", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(window, [new HostResponse(Protocol.Version, Guid.NewGuid(), "Succeeded", null, "隔离读取", Launch: data)]);
    private static void RunLaunchConfigurationChecks()
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Application.Current.Dispatcher));
        try
        {
            foreach (string scenario in new[] { "save-lost", "save-edit", "save-conflict", "reload-conflict", "reload-save", "reload-error-save", "reload-reload", "poll-reload", "poll-error" })
                RunLaunchConfigurationCheck(scenario);
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }
    private static void RunLaunchConfigurationCheck(string scenario)
    {
        string pipe = "NPEduTools.Test.launch-config." + Guid.NewGuid().ToString("N");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        NamedPipeServerStream Server() => new(pipe, PipeDirection.InOut, 4,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        async Task<HostRequest> Read(NamedPipeServerStream server, string capability)
        {
            await server.WaitForConnectionAsync(deadline.Token);
            var request = await Protocol.ReadAsync<HostRequest>(server, deadline.Token);
            Assert(request.Capability == capability && Protocol.Validate(request) is null, $"{scenario}: expected {capability}, received {request.Capability}");
            return request;
        }
        var oldData = new LaunchData(new(1, @"C:\Old\ClassIsland.exe"), null);
        var now = DateTimeOffset.UtcNow;
        var freshData = new LaunchData(new(2, @"C:\New\ClassIsland.exe"),
            new(Guid.NewGuid(), @"C:\New\ClassIsland.exe", now, now, "Succeeded", null, "隔离新连接记录"));
        void Reply(NamedPipeServerStream server, HostRequest request, LaunchData data, string message)
        {
            var write = Protocol.WriteAsync(server, new HostResponse(Protocol.Version, request.RequestId, "Succeeded", null, message, Launch: data), deadline.Token);
            PumpUntil(() => write.IsCompleted, "configuration response did not finish"); write.GetAwaiter().GetResult();
        }
        var window = IsolatedMainWindow(pipe);
        var lifetime = (CancellationTokenSource)typeof(MainWindow).GetField("_lifetime", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
        Task? poll = null;
        try
        {
            Exercise(window, owner =>
            {
                try
                {
                    LaunchConfigurationSnapshot(window, oldData);
                    using var oldServer = Server();
                    bool polling = scenario is "poll-reload" or "poll-error";
                    Task<HostRequest>? oldRead = null; Task? oldTask = null;
                    if (scenario is not ("save-lost" or "save-edit" or "save-conflict" or "reload-conflict"))
                    {
                        oldRead = Read(oldServer, polling ? "classisland.execution.get" : "classisland.config.get");
                        oldTask = polling ? poll = (Task)typeof(MainWindow).GetMethod("ManagementLoopAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, [lifetime.Token])!
                            : LaunchConfigurationTask(window, "ReloadConfigurationAsync");
                        PumpUntil(() => oldRead.IsCompleted, "older configuration query did not arrive"); oldRead.GetAwaiter().GetResult();
                    }
                    else oldServer.Dispose();
                    var input = (TextBox)window.FindName("ExecutablePathBox");
                    var messageBlock = (TextBlock)window.FindName("ConfigurationMessage");
                    if (scenario == "reload-conflict")
                    {
                        input.Text = @"C:\My\ClassIsland.exe";
                        LaunchConfigurationSnapshot(window, freshData);
                    }
                    bool saving = scenario is "save-conflict" or "save-edit" or "reload-save" or "reload-error-save" or "save-lost";
                    using var freshServer = Server();
                    if (saving)
                    {
                        ((TextBox)window.FindName("ExecutablePathBox")).Text = freshData.Settings.ExecutablePath;
                        async Task ServeSave()
                        {
                            var protection = await Read(freshServer, "noise.management.status");
                            await Protocol.WriteAsync(freshServer, new HostResponse(Protocol.Version, protection.RequestId, "Succeeded", null,
                                "隔离无定时保护", NoiseProtection: new(false, false, Guid.NewGuid(), null)), deadline.Token);
                            freshServer.Disconnect();
                            var save = await Read(freshServer, "classisland.config.set");
                            Assert(save.ExecutablePath == freshData.Settings.ExecutablePath && save.ExpectedRevision == 1 && save.NoiseAuthorization is null,
                                "save does not use the selected path and original revision");
                            if (scenario == "save-edit")
                            {
                                Assert(!Button(window, "RestoreExecutableButton").IsEnabled, "restore enabled with a pending write");
                                input.Text = oldData.Settings.ExecutablePath;
                            }
                            if (scenario == "save-lost") freshServer.Disconnect();
                            else if (scenario == "save-conflict")
                                await Protocol.WriteAsync(freshServer, new HostResponse(Protocol.Version, save.RequestId, "Rejected",
                                    "ConfigurationConflict", "隔离后台切换", Launch: new(new(0, @"C:\Other\ClassIsland.exe"), null)), deadline.Token);
                            else await Protocol.WriteAsync(freshServer, new HostResponse(Protocol.Version, save.RequestId, "Succeeded", null,
                                "隔离保存成功", Launch: freshData), deadline.Token);
                        }
                        var serveSave = ServeSave(); var saveTask = LaunchConfigurationTask(window, "SavePathAsync");
                        PumpUntil(() => saveTask.IsCompleted && serveSave.IsCompleted, "configuration save did not finish");
                        saveTask.GetAwaiter().GetResult(); serveSave.GetAwaiter().GetResult();
                    }
                    else
                    {
                        var freshRead = Read(freshServer, "classisland.config.get");
                        var reload = LaunchConfigurationTask(window, "ReloadConfigurationAsync");
                        PumpUntil(() => freshRead.IsCompleted, "newer configuration query did not arrive");
                        Reply(freshServer, freshRead.GetAwaiter().GetResult(), freshData, "隔离新读取");
                        PumpUntil(() => reload.IsCompleted, "newer configuration query did not complete"); reload.GetAwaiter().GetResult();
                    }
                    if (scenario == "save-edit")
                    {
                        Assert(input.Text == oldData.Settings.ExecutablePath && messageBlock.Text.Contains("仍需保存") &&
                            Button(window, "SaveExecutableButton").IsEnabled, "receipt erased the next edit or described it as saved");
                        Click(window, "RestoreExecutableButton");
                        Assert(input.Text == freshData.Settings.ExecutablePath, "restore did not use the confirmed save");
                    }
                    else if (scenario == "save-conflict")
                    {
                        Assert(input.Text == freshData.Settings.ExecutablePath && !Button(window, "SaveExecutableButton").IsEnabled &&
                            Button(window, "KeepPathDraftButton").Visibility == Visibility.Visible, "conflicting save was silently accepted");
                        Click(window, "RestoreExecutableButton");
                        Assert(input.Text == @"C:\Other\ClassIsland.exe", "wrong location after Host replacement");
                    }
                    else if (scenario == "reload-conflict")
                    {
                        Assert(!Button(window, "SaveExecutableButton").IsEnabled && input.Text == @"C:\My\ClassIsland.exe" &&
                            Button(window, "KeepPathDraftButton").Visibility == Visibility.Visible, "reload silently rebased a conflict");
                        LaunchConfigurationSnapshot(window, freshData with { StorageWarning = "隔离存储警告" });
                        Click(window, "RestoreExecutableButton");
                        Assert(!Button(window, "AdminRefresh").IsEnabled && !Button(window, "StartButton").IsEnabled,
                            "uncertain program location allowed admin actions or launch");
                        input.Text = oldData.Settings.ExecutablePath;
                        Assert(messageBlock.Text == "隔离存储警告" && !Button(window, "SaveExecutableButton").IsEnabled,
                            "restore or typing cleared a storage warning");
                        LaunchConfigurationSnapshot(window, freshData);
                        Assert(messageBlock.Text != "隔离存储警告", "healthy same-revision read kept stale storage warning");
                    }
                    else if (scenario != "save-lost")
                    {
                        Assert(!((TextBlock)window.FindName("ClassIslandPathDraft")).IsVisible &&
                            ((TextBlock)window.FindName("ClassIslandProgramStatus")).Text.StartsWith("已保存的位置"),
                            "confirmed save or reload failed to check the new location");
                        string message = ((TextBlock)window.FindName("ConfigurationMessage")).Text;
                        string history = ((TextBlock)window.FindName("LaunchResultText")).Text;
                        bool startAvailable = Button(window, "StartButton").IsEnabled;
                        freshServer.Dispose();
                        using var nextServer = Server();
                        async Task<HostRequest> ReadNextPoll()
                        {
                            // The management loop checks startup policy between two execution queries.
                            var policy = await Read(nextServer, "noise.management.status.classroom-policy");
                            await Protocol.WriteAsync(nextServer, new HostResponse(Protocol.Version, policy.RequestId, "Succeeded", null,
                                "隔离课堂策略", NoiseProtection: new(false, false, Guid.NewGuid(), null)), deadline.Token);
                            nextServer.Disconnect();
                            return await Read(nextServer, "classisland.execution.get");
                        }
                        var nextRead = polling ? ReadNextPoll() : null;
                        if (scenario is "reload-error-save" or "poll-error") oldServer.Disconnect();
                        else Reply(oldServer, oldRead!.GetAwaiter().GetResult(), oldData, "隔离旧读取");
                        PumpUntil(() => polling ? nextRead!.IsCompleted : oldTask!.IsCompleted, "older query did not finish");
                        if (!polling) oldTask!.GetAwaiter().GetResult();
                        Assert(((TextBox)window.FindName("ExecutablePathBox")).Text == freshData.Settings.ExecutablePath &&
                            (string?)typeof(MainWindow).GetField("_savedPath", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window) == freshData.Settings.ExecutablePath &&
                            (long)typeof(MainWindow).GetField("_configurationRevision", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)! == 2,
                            "older configuration query overwrote the newly saved or reread path and revision");
                        Assert(((TextBlock)window.FindName("ConfigurationMessage")).Text == message && ((TextBlock)window.FindName("LaunchResultText")).Text == history && Button(window, "StartButton").IsEnabled == startAvailable,
                            "older configuration response or error overwrote the newer feedback or history");
                        if (polling)
                        {
                            Reply(nextServer, nextRead!.GetAwaiter().GetResult(), freshData with { Execution = freshData.Execution! with { Message = "隔离最新记录" } }, "隔离最新查询");
                            PumpUntil(() => ((TextBlock)window.FindName("LaunchResultText")).Text == "隔离最新记录", "fresh management query was ignored");
                        }
                    }
                    else
                    {
                        Assert(((TextBlock)window.FindName("ConfigurationMessage")).Text.Contains("未能确认"), "lost save was reported as successful");
                        input.Text = oldData.Settings.ExecutablePath;
                        input.Text = freshData.Settings.ExecutablePath;
                        Assert(messageBlock.Text.Contains("未能确认") && !Button(window, "SaveExecutableButton").IsEnabled,
                            "editing after a lost receipt hid the warning or enabled replay");
                        freshServer.Dispose();
                        using var recoveryServer = Server();
                        var read = Read(recoveryServer, "classisland.execution.get");
                        poll = (Task)typeof(MainWindow).GetMethod("ManagementLoopAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, [lifetime.Token])!;
                        PumpUntil(() => read.IsCompleted, "lost save did not query the actual state");
                        Reply(recoveryServer, read.GetAwaiter().GetResult(), freshData, "隔离保存后的状态");
                        PumpUntil(() => ((TextBlock)window.FindName("LaunchResultText")).Text == freshData.Execution!.Message, "recovery state did not arrive");
                        Assert((string?)typeof(MainWindow).GetField("_savedPath", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window) == freshData.Settings.ExecutablePath &&
                            (long)typeof(MainWindow).GetField("_configurationRevision", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)! == 2,
                            "fresh management status did not reconcile an uncertain save");
                    }
                    Checks.Add($"ClassIsland {scenario}: older requests cannot replace current configuration; recovery uses reads without replay");
                }
                finally { window.Close(); }
            });
        }
        finally
        {
            window.Close();
            if (poll is not null) { PumpUntil(() => poll.IsCompleted, "management poll did not stop with its window"); poll.GetAwaiter().GetResult(); }
        }
    }
}
