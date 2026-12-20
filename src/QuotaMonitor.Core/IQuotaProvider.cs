namespace QuotaMonitor.Core;

public interface IQuotaProvider
{
    ProviderKind Provider { get; }
    Task<ProviderFetchOutcome> FetchAsync(CancellationToken cancellationToken);
}

public interface INotificationSender
{
    void Send(QuotaAlert alert);
}

public sealed record QuotaAlert
{
    public required ProviderKind Provider { get; init; }
    public required string AccountKey { get; init; }
    public required string GroupKey { get; init; }
    public required string GroupName { get; init; }
    public required int WindowMinutes { get; init; }
    public string? WindowLabel { get; init; }
    public required int ThresholdPct { get; init; }
    public required double RemainingPct { get; init; }
    public DateTimeOffset? ResetAtUtc { get; init; }
    public required string CycleKey { get; init; }
}
