namespace QuotaMonitor.Core;

public enum ProviderKind
{
    Codex,
    Antigravity,
    ClaudeCode
}

public enum QuotaState
{
    Fresh,
    Stale,
    Unavailable,
    SignedOut,
    IdentityUnknown,
    PendingReset
}

public enum QuotaSeverity
{
    Unknown,
    Normal,   // > 50%
    Warning,  // > 20% and <= 50%
    High,     // > 10% and <= 20%
    Critical  // <= 10%
}

public enum QuotaMetricKind
{
    Percentage,
    Count,
    Unlimited,
    Credits
}

public enum ProviderFetchStatus
{
    Success,
    SignedOut,
    IdentityUnknown,
    CliMissing,
    TransientError
}

public static class QuotaWindowMinutes
{
    public const int FiveHour = 300;
    public const int Weekly = 10080;
    public const int Monthly = 43200;
}

public sealed record QuotaRecord
{
    public required ProviderKind Provider { get; init; }
    public string? AccountKey { get; init; }
    public required string GroupKey { get; init; }
    public required string GroupName { get; init; }
    public string? GroupDescription { get; init; }
    public required int WindowMinutes { get; init; }
    public string? WindowKey { get; init; }
    public string? WindowLabelOverride { get; init; }
    public QuotaMetricKind MetricKind { get; init; } = QuotaMetricKind.Percentage;
    public double? RemainingPct { get; init; }
    public long? RemainingCount { get; init; }
    public string? RemainingCountUnit { get; init; }
    public string? DisplayValueOverride { get; init; }
    public DateTimeOffset? ResetAtUtc { get; init; }
    public DateTimeOffset? LastSuccessUtc { get; init; }
    public required QuotaState State { get; init; }
    public string? CycleId { get; init; }

    public string EffectiveWindowKey =>
        !string.IsNullOrWhiteSpace(WindowKey) ? WindowKey! : WindowMinutes.ToString();
}

public sealed record ProviderFetchOutcome
{
    public required ProviderKind Provider { get; init; }
    public required ProviderFetchStatus Status { get; init; }
    public string? AccountKey { get; init; }
    public string? PlanLabel { get; init; }
    public string? WorkspaceName { get; init; }
    public IReadOnlyList<QuotaRecord> Records { get; init; } = Array.Empty<QuotaRecord>();
    public string? ErrorMessage { get; init; }
    public TimeSpan? RetryAfter { get; init; }
}

public sealed record ProviderSnapshot
{
    public required ProviderKind Provider { get; init; }
    public string? AccountKey { get; init; }
    public string? PlanLabel { get; init; }
    public string? WorkspaceName { get; init; }
    public required QuotaState OverallState { get; init; }
    public bool IsCliMissing { get; init; }
    public DateTimeOffset? LastSuccessUtc { get; init; }
    public string? StatusMessage { get; init; }
    public IReadOnlyList<QuotaRecord> Records { get; init; } = Array.Empty<QuotaRecord>();
    public long AccountGeneration { get; init; }

    public static ProviderSnapshot CreateInitial(ProviderKind provider) => new()
    {
        Provider = provider,
        OverallState = QuotaState.Unavailable,
        StatusMessage = "正在读取...",
        Records = Array.Empty<QuotaRecord>(),
        AccountGeneration = 0
    };
}
