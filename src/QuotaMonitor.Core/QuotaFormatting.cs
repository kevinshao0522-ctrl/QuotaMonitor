namespace QuotaMonitor.Core;

public static class QuotaFormatting
{
    public static QuotaSeverity GetSeverity(double? remainingPct)
    {
        if (!remainingPct.HasValue || double.IsNaN(remainingPct.Value) || double.IsInfinity(remainingPct.Value))
            return QuotaSeverity.Unknown;

        var v = remainingPct.Value;
        if (v > 50.0) return QuotaSeverity.Normal;
        if (v > 20.0) return QuotaSeverity.Warning;
        if (v > 10.0) return QuotaSeverity.High;
        return QuotaSeverity.Critical;
    }

    public static QuotaSeverity GetSeverity(QuotaRecord record)
    {
        if (record.MetricKind == QuotaMetricKind.Unlimited)
            return QuotaSeverity.Normal;

        return GetSeverity(record.RemainingPct);
    }

    public static string FormatWindowLabel(int windowMinutes) => windowMinutes switch
    {
        QuotaWindowMinutes.FiveHour => "5 小时",
        QuotaWindowMinutes.Weekly => "每周",
        QuotaWindowMinutes.Monthly => "每月",
        _ when windowMinutes > 0 && windowMinutes % 1440 == 0 => $"{windowMinutes / 1440} 天",
        _ when windowMinutes > 0 && windowMinutes % 60 == 0 => $"{windowMinutes / 60} 小时",
        > 0 => $"{windowMinutes} 分钟",
        _ => "额度"
    };

    public static string FormatWindowLabel(QuotaRecord record) =>
        !string.IsNullOrWhiteSpace(record.WindowLabelOverride)
            ? record.WindowLabelOverride!
            : FormatWindowLabel(record.WindowMinutes);

    public static string FormatRemainingDisplay(QuotaRecord record)
    {
        if (!string.IsNullOrWhiteSpace(record.DisplayValueOverride))
            return record.DisplayValueOverride!;

        if (record.MetricKind == QuotaMetricKind.Unlimited)
            return "无限";

        if (record.RemainingPct.HasValue)
        {
            var clamped = Math.Clamp(record.RemainingPct.Value, 0.0, 100.0);
            var rounded = (int)Math.Round(clamped, MidpointRounding.AwayFromZero);
            return $"{rounded}%";
        }

        if (record.RemainingCount.HasValue)
        {
            return string.IsNullOrWhiteSpace(record.RemainingCountUnit)
                ? $"{record.RemainingCount.Value} 次"
                : $"{record.RemainingCount.Value} {record.RemainingCountUnit}";
        }

        return "未知";
    }

    public static string FormatCountdown(DateTimeOffset? resetAtUtc, DateTimeOffset nowUtc)
    {
        if (!resetAtUtc.HasValue)
            return "重置时间未知";

        var remaining = resetAtUtc.Value - nowUtc;
        if (remaining <= TimeSpan.Zero)
            return "待确认";

        if (remaining.TotalDays >= 1.0)
        {
            var days = (int)remaining.TotalDays;
            var hours = remaining.Hours;
            return $"{days}天{hours:D2}小时";
        }

        if (remaining.TotalHours >= 1.0)
        {
            var hours = (int)remaining.TotalHours;
            var mins = remaining.Minutes;
            return $"{hours}小时{mins:D2}分";
        }

        if (remaining.TotalMinutes >= 1.0)
        {
            return $"{(int)remaining.TotalMinutes}分钟";
        }

        return "<1分钟";
    }

    public static string FormatLocalResetTooltip(DateTimeOffset? resetAtUtc, TimeZoneInfo localTimeZone)
    {
        if (!resetAtUtc.HasValue)
            return "重置时间未知";

        var local = TimeZoneInfo.ConvertTime(resetAtUtc.Value, localTimeZone);
        return $"预计重置：{local:yyyy-MM-dd HH:mm:ss}";
    }

    public static string FormatLocalLastSuccess(DateTimeOffset? lastSuccessUtc, TimeZoneInfo localTimeZone)
    {
        if (!lastSuccessUtc.HasValue)
            return string.Empty;

        var local = TimeZoneInfo.ConvertTime(lastSuccessUtc.Value, localTimeZone);
        return $"{local:HH:mm} 更新";
    }

    public static string GetProviderDisplayName(ProviderKind provider) => provider switch
    {
        ProviderKind.Codex => "Codex",
        ProviderKind.Antigravity => "Antigravity",
        ProviderKind.ClaudeCode => "Claude Code",
        _ => provider.ToString()
    };
}
