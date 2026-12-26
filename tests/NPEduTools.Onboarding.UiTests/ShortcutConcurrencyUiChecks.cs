using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using NPEduTools.App;

internal static partial class Program
{
    private static void RunShortcutConcurrencyChecks()
    {
        const BindingFlags members = BindingFlags.Instance | BindingFlags.NonPublic;
        string pipe = "NPEduTools.Test.shortcut-concurrency." + Guid.NewGuid().ToString("N");
        string path = Path.Combine(_output, pipe + ".shortcuts.json");
        ShortcutEntry slow = new(Guid.NewGuid(), "慢资料", "file", Path.Combine(_output, "慢资料.txt"));
        ShortcutEntry fast = new(Guid.NewGuid(), "本地资料", "file", Path.Combine(_output, "本地资料.txt"));
        ShortcutEntry manager = new(Guid.NewGuid(), "管理页资料", "file", Path.Combine(_output, "管理页资料.txt"));
        ShortcutEntry alias = slow with { Id = Guid.NewGuid(), Name = "同一份慢资料", Target = Path.Combine(_output, ".", "慢资料.txt") };
        ShortcutEntry missingHome = slow with { Id = Guid.NewGuid(), Target = Path.Combine(_output, "另一份慢资料.txt") };
        var queue = Enumerable.Range(1, 4).Select(index => new ShortcutEntry(Guid.NewGuid(), $"并发资料 {index}",
            "file", Path.Combine(_output, $"并发资料-{index}.txt"))).ToArray();
        new ShortcutCatalog(path).Save([slow, fast, manager, alias, missingHome, .. queue]);

        var main = IsolatedMainWindow(pipe);
        var rail = new QuickAccessWindow(pipe, () => { }, () => { }, () => { }, () => { },
            entry => Invoke("OpenShortcutFromRail", entry), () => { }, () => { });
        var slowShell = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = queue.Take(3).ToDictionary(entry => entry.Id,
            _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        var attempts = new List<Guid>();
        var quickField = typeof(MainWindow).GetField("_quick", members)!;
        var oldContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(main.Dispatcher));
        try
        {
            quickField.SetValue(main, rail);
            var retryShell = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Func<ShortcutEntry, Task> start = entry =>
            {
                attempts.Add(entry.Id);
                if (entry.Id == missingHome.Id) return attempts.Count(id => id == entry.Id) == 1
                    ? Task.FromException(new FileNotFoundException("Missing home item")) : retryShell.Task;
                return entry.Id == slow.Id ? slowShell.Task : blocked.GetValueOrDefault(entry.Id)?.Task ?? Task.CompletedTask;
            };
            typeof(MainWindow).GetField("_startShortcut", members)!.SetValue(main, start);
            typeof(MainWindow).GetField("_shortcutStore", members)!.SetValue(main, new ShortcutCatalog(path));
            Invoke("ReloadShortcuts");
            var home = (FrameworkElement)main.FindName("HomePage");
            var homeItems = (ItemsControl)main.FindName("HomeShortcutItems");
            var list = (ListBox)main.FindName("ShortcutList");
            var add = (Button)main.FindName("AddShortcutButton");
            var railItems = (ItemsControl)rail.FindName("ShortcutItems");
            var railStatus = (TextBlock)rail.FindName("ShortcutStatus");
            var homeStatus = (TextBlock)main.FindName("HomeShortcutMessage");
            var managerStatus = (TextBlock)main.FindName("ShortcutMessage");

            Invoke("OpenShortcutFromRail", slow);
            Assert(attempts.SequenceEqual([slow.Id]), "one Shell call should own the original shortcut");
            Assert(homeItems.IsEnabled && list.IsEnabled && add.IsEnabled && railItems.IsEnabled,
                "one pending Shell call disabled the home, rail or manager");
            Assert(railStatus.Text.Contains(slow.Name) && !homeStatus.Text.Contains(slow.Name),
                "the pending Shell indication must stay in the originating rail");
            Checks.Add("One pending Shell launch leaves the other launcher controls and catalog editing enabled.");

            Invoke("OpenShortcutFromRail", slow);
            OpenFromMain(slow);
            Assert(attempts.SequenceEqual([slow.Id]), "another surface started the same pending Shell call");
            OpenFromMain(fast);
            OpenFromMain(fast);
            Assert(attempts.SequenceEqual([slow.Id, fast.Id]) && homeStatus.Text.Contains(fast.Name) &&
                railStatus.Text.Contains(slow.Name), "a distinct local shortcut was blocked, repeated or replaced the rail status");
            OpenFromMain(alias);
            Assert(attempts.Count == 2 && homeStatus.Text.Contains(alias.Name) && homeStatus.Text.Contains(fast.Name),
                "a shortcut with the same normalized target was sent to the Shell again or erased the previous result");

            home.Visibility = Visibility.Collapsed;
            OpenFromMain(manager);
            Assert(attempts.SequenceEqual([slow.Id, fast.Id, manager.Id]) && managerStatus.Text.Contains(manager.Name),
                "an independent manager shortcut did not reach the Shell or show its own result");
            Checks.Add("The same pending item is fenced across surfaces. Home and manager can open independent shortcuts.");

            slowShell.SetException(new FileNotFoundException("Controlled Shell failure"));
            PumpUntil(() => railStatus.Text.Contains("暂时无法读取文件"), "the slow Shell failure never reached the originating rail");
            Assert(railStatus.Text.StartsWith("暂时无法读取文件", StringComparison.Ordinal) &&
                ((TextBlock)rail.FindName("ShortcutFileStem")).Text == slow.Name &&
                ((TextBlock)rail.FindName("ShortcutFileTail")).Text == ".txt" && Button(rail, "ShortcutRepair").IsEnabled &&
                homeStatus.Text.Contains(fast.Name) && !homeStatus.Text.Contains(alias.Name) &&
                managerStatus.Text.Contains(manager.Name) && attempts.Count == 3,
                "the late failure replaced another surface's result or changed the repair action");
            Checks.Add("A delayed missing-file result stays in the original rail with its repair action. An alias shares the same in-flight call and clears its temporary notice on completion.");

            foreach (var item in queue) OpenFromMain(item);
            Assert(attempts.Skip(3).SequenceEqual(queue.Take(3).Select(item => item.Id)) &&
                managerStatus.Text.Contains(queue[3].Name) && managerStatus.Text.Contains("尚未打开"),
                "the fourth Shell call reached Windows or was silently discarded");
            PumpUntil(() => managerStatus.Text.Contains("仍在等待 Windows"), "a long Shell wait did not show the explicit pending hint", 7);
            OpenFromMain(queue[0]);
            OpenFromMain(queue[3]);
            Assert(attempts.Count == 6, "timed-out calls released their fences before Windows returned");
            blocked[queue[0].Id].SetException(new FileNotFoundException("An older Shell call completed late"));
            PumpUntil(() => managerStatus.Text.Contains("2 个快捷项"), "an actual reply did not free its Shell slot");
            Assert(managerStatus.Text.Contains(queue[3].Name) && !managerStatus.Text.Contains("无法读取"),
                "an older Shell result replaced a later request's status in the same surface");
            OpenFromMain(queue[3]);
            Assert(attempts.Last() == queue[3].Id && managerStatus.Text.Contains("交给 Windows"),
                "a released slot did not permit the next explicit click");
            Checks.Add("Three real in-flight slots hold through a long wait. The fourth click is refused, a late result cannot replace it, and a slot reopens only after a real completion.");

            home.Visibility = Visibility.Visible;
            OpenFromMain(missingHome);
            var homeRepair = (Button)main.FindName("HomeRepairShortcutButton");
            var managerRepair = (Button)main.FindName("RepairShortcutButton");
            Assert(homeStatus.Text.Contains("暂时无法读取文件") && homeRepair.Visibility == Visibility.Visible && homeRepair.IsEnabled &&
                (homeRepair.DataContext as ShortcutEntry)?.Id == missingHome.Id && managerRepair.Visibility == Visibility.Collapsed,
                "home repair became unavailable or targeted another identically named item");
            Checks.Add("The home failure exposes an independent edit action bound to the failed entry ID, even with an identically named rail failure.");

            var homeRetry = Button(main, "HomeRetryShortcutButton");
            var railRetry = Button(rail, "ShortcutRetry");
            Assert(homeRetry.Visibility == Visibility.Visible && railRetry.Visibility == Visibility.Visible &&
                Equals(homeRepair.Content, "重新选择文件"), "missing files did not offer retry and reselect");
            Click(main, "HomeRetryShortcutButton");
            Click(main, "HomeRetryShortcutButton");
            Invoke("OpenShortcutFromRail", missingHome);
            Assert(attempts.Count(id => id == missingHome.Id) == 2 && attempts.Last() == missingHome.Id &&
                homeRetry.Visibility == Visibility.Collapsed, "immediate retry was lost, retargeted or duplicated");
            retryShell.SetResult();
            PumpUntil(() => homeStatus.Text.Contains("交给 Windows"), "retry did not settle");
            Assert(railRetry.Visibility == Visibility.Visible, "same-named file lost its independent recovery");
            Checks.Add("Immediate explicit retry bypasses the double-tap delay once and still fences duplicate calls across surfaces.");

            Func<ShortcutEntry, Task> fail = entry =>
            {
                attempts.Add(entry.Id);
                return Task.FromException(new Win32Exception(entry.Id == slow.Id ? 1223 : 1155));
            };
            typeof(MainWindow).GetField("_startShortcut", members)!.SetValue(main, fail);
            Click(rail, "ShortcutRetry");
            Assert(attempts.Last() == slow.Id && railStatus.Text.StartsWith("已取消打开") &&
                railStatus.Foreground == railStatus.FindResource("TeacherMutedBrush") &&
                railRetry.Visibility == Visibility.Collapsed && Button(rail, "ShortcutRepair").Visibility == Visibility.Collapsed,
                "cancelled rail retry reported an error or offered an edit");
            OpenFromMain(fast);
            Assert(homeStatus.Text.Contains("请先为这类文件设置默认应用") &&
                homeRepair.Visibility == Visibility.Collapsed && homeRetry.Visibility == Visibility.Collapsed,
                "missing file association suggested editing the target");
            Checks.Add("Windows cancellation is neutral. A missing association directs the teacher to default apps without a path edit.");
        }
        finally
        {
            slowShell.TrySetResult();
            foreach (var wait in blocked.Values) wait.TrySetResult();
            quickField.SetValue(main, null);
            main.Close();
            rail.Shutdown();
            SynchronizationContext.SetSynchronizationContext(oldContext);
            File.Delete(path);
        }

        void Invoke(string name, params object[] args) =>
            typeof(MainWindow).GetMethod(name, members)!.Invoke(main, args);
        void OpenFromMain(ShortcutEntry item) =>
            Invoke("OpenShortcutClicked", new Button { DataContext = item }, new RoutedEventArgs());
    }
}
