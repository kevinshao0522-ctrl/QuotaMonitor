namespace QuotaMonitor.Core;

public sealed class RefreshService : IAsyncDisposable
{
    private readonly Dictionary<ProviderKind, IQuotaProvider> _providers;
    private readonly Dictionary<ProviderKind, ProviderStateCoordinator> _coordinators;
    private readonly Dictionary<ProviderKind, SemaphoreSlim> _inFlightLocks;
    private readonly Dictionary<ProviderKind, bool> _enabledProviders;
    private readonly ThresholdEvaluator _thresholdEvaluator;
    private readonly QuotaResetDetector _resetDetector = new();
    private readonly INotificationSender _notificationSender;
    private readonly IClock _clock;
    private readonly TimeSpan _refreshInterval;
    private readonly TimeSpan _requestTimeout;

    private CancellationTokenSource? _loopCts;
    private readonly List<Task> _loopTasks = new();

    public event Action<ProviderSnapshot>? SnapshotUpdated;
    public event Action<IReadOnlyList<QuotaRecord>>? QuotasReset;

    public RefreshService(
        IEnumerable<IQuotaProvider> providers,
        ThresholdEvaluator thresholdEvaluator,
        INotificationSender notificationSender,
        IClock? clock = null,
        TimeSpan? refreshInterval = null,
        TimeSpan? requestTimeout = null)
    {
        _providers = providers.ToDictionary(p => p.Provider);
        _coordinators = _providers.Keys.ToDictionary(k => k, k => new ProviderStateCoordinator(k));
        _inFlightLocks = _providers.Keys.ToDictionary(k => k, _ => new SemaphoreSlim(1, 1));
        _enabledProviders = _providers.Keys.ToDictionary(k => k, _ => true);
        _thresholdEvaluator = thresholdEvaluator;
        _notificationSender = notificationSender;
        _clock = clock ?? SystemClock.Instance;
        _refreshInterval = refreshInterval ?? TimeSpan.FromSeconds(60);
        _requestTimeout = requestTimeout ?? TimeSpan.FromSeconds(25);
    }

    public ProviderSnapshot GetSnapshot(ProviderKind provider) => _coordinators[provider].Current;

    public void SetProviderEnabled(ProviderKind provider, bool enabled)
    {
        if (!_enabledProviders.ContainsKey(provider))
            return;

        var wasEnabled = _enabledProviders[provider];
        _enabledProviders[provider] = enabled;

        if (!wasEnabled && enabled && _loopCts != null)
        {
            _ = RefreshOnceAsync(provider, _loopCts.Token);
        }
    }

    public void Start()
    {
        if (_loopCts != null)
            return;

        _loopCts = new CancellationTokenSource();
        foreach (var provider in _providers.Keys)
        {
            _loopTasks.Add(RunProviderLoopAsync(provider, _loopCts.Token));
        }
    }

    public async Task RefreshOnceAsync(ProviderKind provider, CancellationToken cancellationToken = default)
    {
        if (!_providers.TryGetValue(provider, out var impl))
            return;
        if (_enabledProviders.TryGetValue(provider, out var isEnabled) && !isEnabled)
            return;

        var gate = _inFlightLocks[provider];
        // At most one in-flight request per provider (T05: no request stacking).
        if (!await gate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            return;

        try
        {
            var coordinator = _coordinators[provider];
            var generation = coordinator.CaptureGeneration();

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(_requestTimeout);

            ProviderFetchOutcome outcome;
            try
            {
                outcome = await impl.FetchAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                outcome = new ProviderFetchOutcome
                {
                    Provider = provider,
                    Status = ProviderFetchStatus.TransientError,
                    ErrorMessage = "请求超时，稍后自动重试"
                };
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                outcome = new ProviderFetchOutcome
                {
                    Provider = provider,
                    Status = ProviderFetchStatus.TransientError,
                    ErrorMessage = $"读取异常：{ex.Message}"
                };
            }

            var (snapshot, accepted) = coordinator.ApplyOutcome(generation, outcome, _clock.UtcNow);
            if (accepted)
            {
                var resets = _resetDetector.DetectResets(snapshot);
                SnapshotUpdated?.Invoke(snapshot);
                if (resets.Count > 0)
                {
                    QuotasReset?.Invoke(resets);
                }

                if (snapshot.OverallState == QuotaState.Fresh)
                {
                    var alerts = _thresholdEvaluator.Evaluate(snapshot.Records);
                    foreach (var alert in alerts)
                    {
                        try
                        {
                            _notificationSender.Send(alert);
                        }
                        catch
                        {
                            // Never crash refresh loop if Windows notifications are disabled or unavailable.
                        }
                    }
                }
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task RefreshAllNowAsync(CancellationToken cancellationToken = default)
    {
        var tasks = _providers.Keys.Select(p => RefreshOnceAsync(p, cancellationToken));
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    public void TickLocalClock()
    {
        var now = _clock.UtcNow;
        foreach (var coordinator in _coordinators.Values)
        {
            var before = coordinator.Current;
            var after = coordinator.EvaluateClockTick(now);
            if (!ReferenceEquals(before, after))
            {
                SnapshotUpdated?.Invoke(after);
            }
        }
    }

    private async Task RunProviderLoopAsync(ProviderKind provider, CancellationToken ct)
    {
        // Fetch immediately on startup.
        var nextDelay = await RefreshAndComputeDelayAsync(provider, ct).ConfigureAwait(false);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(nextDelay, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            nextDelay = await RefreshAndComputeDelayAsync(provider, ct).ConfigureAwait(false);
        }
    }

    private async Task<TimeSpan> RefreshAndComputeDelayAsync(ProviderKind provider, CancellationToken ct)
    {
        if (!_providers.TryGetValue(provider, out var impl))
            return _refreshInterval;
        if (_enabledProviders.TryGetValue(provider, out var isEnabled) && !isEnabled)
            return _refreshInterval;

        var gate = _inFlightLocks[provider];
        if (!await gate.WaitAsync(0, ct).ConfigureAwait(false))
            return _refreshInterval;

        TimeSpan? retryAfter = null;
        try
        {
            var coordinator = _coordinators[provider];
            var generation = coordinator.CaptureGeneration();

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(_requestTimeout);

            ProviderFetchOutcome outcome;
            try
            {
                outcome = await impl.FetchAsync(timeoutCts.Token).ConfigureAwait(false);
                retryAfter = outcome.RetryAfter;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                outcome = new ProviderFetchOutcome
                {
                    Provider = provider,
                    Status = ProviderFetchStatus.TransientError,
                    ErrorMessage = "请求超时，稍后自动重试"
                };
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                outcome = new ProviderFetchOutcome
                {
                    Provider = provider,
                    Status = ProviderFetchStatus.TransientError,
                    ErrorMessage = $"读取异常：{ex.Message}"
                };
            }

            var (snapshot, accepted) = coordinator.ApplyOutcome(generation, outcome, _clock.UtcNow);
            if (accepted)
            {
                var resets = _resetDetector.DetectResets(snapshot);
                SnapshotUpdated?.Invoke(snapshot);
                if (resets.Count > 0)
                {
                    QuotasReset?.Invoke(resets);
                }

                if (snapshot.OverallState == QuotaState.Fresh)
                {
                    var alerts = _thresholdEvaluator.Evaluate(snapshot.Records);
                    foreach (var alert in alerts)
                    {
                        try
                        {
                            _notificationSender.Send(alert);
                        }
                        catch
                        {
                            // Swallow OS notification errors cleanly.
                        }
                    }
                }
            }
        }
        finally
        {
            gate.Release();
        }

        if (retryAfter.HasValue && retryAfter.Value > _refreshInterval)
        {
            return retryAfter.Value;
        }

        return _refreshInterval;
    }

    public async ValueTask DisposeAsync()
    {
        if (_loopCts != null)
        {
            await _loopCts.CancelAsync().ConfigureAwait(false);
            try
            {
                await Task.WhenAll(_loopTasks).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            _loopCts.Dispose();
            _loopCts = null;
        }

        foreach (var gate in _inFlightLocks.Values)
        {
            gate.Dispose();
        }
    }
}
