using NPEduTools.Core;

namespace NPEduTools.App;

// Read-only projection. Neither the presence of a task nor a PID proves a live connection.
internal sealed record ClassroomGuardPresentation(string Recovery, string Wake, string Diagnostics,
    string? Alert = null, bool Paused = false, bool InMaintenance = false)
{
    private const string UnknownWake = "暂无法核实自习唤醒安排。";
    private const string NoReport = "暂无可核实的守护记录。";

    public static ClassroomGuardPresentation Read(GuardFiles files, Guid? generation, DateTimeOffset now,
        bool maintenance, bool startupFailed, bool requestFailed)
    {
        if (maintenance) return Maintenance();
        ClassroomGuardPresentation Unconfirmed(string detail)
        {
            if (startupFailed)
                return new("守护未能启动，请联系维护人员检查安装和启动任务。", UnknownWake, NoReport, "守护启动失败");
            if (requestFailed)
                return new("未能请求启动守护，将自动重试。若多次失败，请联系维护人员。", UnknownWake, NoReport, "守护恢复请求失败");
            return Unknown(detail);
        }
        if (generation is not { } id) return Unconfirmed("暂未核实当前守护登记。");
        if (files.Read<GuardRegistration>("registration.json")?.Generation != id)
            return Unknown("暂未核实当前守护登记。");

        var reason = files.Exists("stop.json") ? files.StopReason(id) : null;
        if (reason == "Maintenance") return Maintenance();
        if (reason == "WindowsSessionEnding" || files.Exists("session-query.json") && files.SessionEnding(id))
            return SessionEnding();
        if (reason == "GuardStorageUnavailable")
            return new("守护已停止，请联系维护人员检查本机存储。", UnknownWake, NoReport, "守护无法保存记录");
        if (reason != null || files.Exists("stop.json") && files.Stopped(id)) return Unknown("守护停机记录待核实。");
        var status = files.Read<GuardStatus>("status.json");
        if (status?.Generation != id || status.GuardPid <= 0 || status.Restarts < 0)
            return Unconfirmed("尚未收到当前守护的有效状态。");
        var age = now - status.UpdatedAt;
        if (age < TimeSpan.Zero || age >= TimeSpan.FromSeconds(5))
            return Unconfirmed("守护状态未及时更新，暂时无法确认。");
        if (status.Phase == "SessionEnding") return SessionEnding();
        if (status.Phase == "Stopped") return Unknown("守护已停止，原因待核实。");

        var lease = files.Read<GuardLease>("lease.json");
        var host = lease?.Generation == id ? lease.Host : null;
        var exit = files.Exists("expected-exit.json") ? files.Read<GuardExpectedExit>("expected-exit.json") : null;
        var plan = files.Read<GuardWakePlan>("wake.json");
        var managed = files.Read<GuardManagedBackground>("managed-background.json");
        // A replacement registration invalidates the entire group of reads.
        if (files.Read<GuardRegistration>("registration.json")?.Generation != id)
            return Unknown("守护登记已更新，正在核对。");
        var skipUntil = exit?.Generation == id ? exit.SkipUntilUtc : null;
        var expected = exit?.Generation == id && exit.Host == host;
        string wake = skipUntil is { } until && until > now ? $"本次已跳过自动唤醒，至 {until.ToLocalTime():MM/dd HH:mm}。"
            : DescribeWake(plan, id, host, now);
        string diagnostics = $"守护更新于 {status.UpdatedAt.ToLocalTime():MM/dd HH:mm:ss} · 本次运行累计请求恢复 {status.Restarts} 次";
        return status.Phase switch
        {
            "Watching" when expected => new("已授权退出后台，守护待命。", wake, diagnostics, Paused: true),
            "Watching" when host != null && managed?.Generation == id && managed.Enabled =>
                new("守护待命，学校要求后台常驻。", wake, diagnostics),
            "Watching" => new("守护待命。", wake, diagnostics),
            "Armed" => new("自习保护中，程序意外退出时会尝试恢复。", wake, diagnostics),
            "ScheduledWake" => new("已进入自习唤醒时段。", wake, diagnostics),
            "Recovering" => new("正在尝试恢复运行。", wake, diagnostics),
            "RecoveryFailed" => new("本次恢复失败，将自动重试。若多次失败，请联系维护人员。", wake, diagnostics, "自动恢复失败"),
            "RecoveryLimit" => new("连续恢复多次，暂停五分钟后再核验。请联系维护人员检查。", wake, diagnostics, "自动恢复暂缓"),
            _ => Unknown("当前守护状态待核实。")
        };
    }

    private static string DescribeWake(GuardWakePlan? plan, Guid id, GuardProcess? host, DateTimeOffset now)
    {
        if (plan?.Generation != id || plan.IssuedUtc > now.AddSeconds(5) || host != plan.Host)
            return UnknownWake;
        if (plan.Due(now) != null) return "当前安排允许唤醒程序。";
        var next = plan.Windows.Where(w => w.EndUtc > now).MinBy(w => w.StartUtc);
        return next == null ? "本机暂无后续唤醒安排。"
            : $"按本机记录，可在 {next.StartUtc.ToLocalTime():MM/dd HH:mm} 的自习开始前唤醒程序。";
    }

    private static ClassroomGuardPresentation Unknown(string text) => new(text, UnknownWake, NoReport);
    private static ClassroomGuardPresentation Maintenance() =>
        new("正在维护，完成后再检查运行状态。", "维护期间暂停唤醒。", NoReport, Paused: true, InMaintenance: true);
    private static ClassroomGuardPresentation SessionEnding() =>
        new("Windows 正在结束会话，暂不自动恢复。", "会话结束期间暂停唤醒。", NoReport, Paused: true);
}
