namespace NPEduTools.Core;

/// <summary>Shared by the draft preview and the Host at the moment it accepts a reservation.</summary>
public static class ManualStudyTiming
{
    public static readonly TimeSpan Limit = TimeSpan.FromHours(3);

    public static string? Validate(DateTimeOffset now, DateTimeOffset? scheduled, DateTimeOffset? end, int? hideSeconds)
    {
        var start = scheduled ?? now;
        if (start.Offset != TimeSpan.Zero || end is { Offset: var offset } && offset != TimeSpan.Zero)
            return "时间格式无效，请重新选择日期和时间。";
        if (start - now < TimeSpan.FromSeconds(-5)) return "开始时间已过，请选择新的开始时间。";
        if (start - now > TimeSpan.FromDays(366)) return "只能预约未来 366 天内的自习。";
        if (end is null && DateTimeOffset.MaxValue - start < Limit) return "无法计算最晚结束时间，请调整开始日期。";
        if (end <= start) return scheduled.HasValue ? "结束时间须晚于开始时间，请核对结束日期。" : "结束时间已过，请选择新的结束时间。";
        if (end <= now) return "结束时间已过，请选择新的结束时间。";
        if (end - start > Limit) return "自习最长 3 小时，请缩短时段。";
        if (hideSeconds is < 1 or > 10800) return "无操作返回时间需在 1–180 分钟内。";
        return null;
    }
}
