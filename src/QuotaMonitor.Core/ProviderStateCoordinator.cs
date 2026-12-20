namespace QuotaMonitor.Core;

/// <summary>
/// Thread-safe state machine for a single provider, enforcing R3 (account isolation & late response rejection)
/// and R7 (stale preservation, pending reset, unknown value safety).
/// </summary>
public sealed class ProviderStateCoordinator
{
    private readonly object _gate = new();
    private ProviderSnapshot _snapshot;

    public ProviderStateCoordinator(ProviderKind provider)
    {
        _snapshot = ProviderSnapshot.CreateInitial(provider);
    }

    public ProviderSnapshot Current
    {
        get
        {
            lock (_gate) return _snapshot;
        }
    }

    /// <summary>
    /// Captures the current account generation before issuing a provider request.
    /// </summary>
    public long CaptureGeneration()
    {
        lock (_gate) return _snapshot.AccountGeneration;
    }

    /// <summary>
    /// Forces an account/session reset (e.g., when a switch or sign-out is detected externally).
    /// Any in-flight requests from an earlier generation will be discarded.
    /// </summary>
    public ProviderSnapshot InvalidateAccount(QuotaState newState, string? statusMessage = null)
    {
        lock (_gate)
        {
            _snapshot = new ProviderSnapshot
            {
                Provider = _snapshot.Provider,
                AccountKey = null,
                PlanLabel = null,
                OverallState = newState,
                LastSuccessUtc = null,
                StatusMessage = statusMessage,
                Records = Array.Empty<QuotaRecord>(),
                AccountGeneration = _snapshot.AccountGeneration + 1
            };
            return _snapshot;
        }
    }

    /// <summary>
    /// Applies a fetch outcome if its generation still matches the active account generation.
    /// Returns (updatedSnapshot, accepted).
    /// </summary>
    public (ProviderSnapshot Snapshot, bool Accepted) ApplyOutcome(
        long requestGeneration,
        ProviderFetchOutcome outcome,
        DateTimeOffset nowUtc)
    {
        lock (_gate)
        {
            if (requestGeneration != _snapshot.AccountGeneration)
            {
                // Discard stale / late response from a superseded account generation (T03).
                return (_snapshot, false);
            }

            switch (outcome.Status)
            {
                case ProviderFetchStatus.SignedOut:
                    _snapshot = new ProviderSnapshot
                    {
                        Provider = _snapshot.Provider,
                        AccountKey = null,
                        PlanLabel = null,
                        OverallState = QuotaState.SignedOut,
                        LastSuccessUtc = null,
                        StatusMessage = outcome.ErrorMessage ?? "未登录，请在官方客户端或 CLI 登录",
                        Records = Array.Empty<QuotaRecord>(),
                        AccountGeneration = _snapshot.AccountGeneration + 1
                    };
                    return (_snapshot, true);

                case ProviderFetchStatus.IdentityUnknown:
                    // Explicit identity conflict/unknown takes precedence over cached snapshot fallback.
                    _snapshot = new ProviderSnapshot
                    {
                        Provider = _snapshot.Provider,
                        AccountKey = null,
                        PlanLabel = outcome.PlanLabel,
                        OverallState = QuotaState.IdentityUnknown,
                        LastSuccessUtc = null,
                        StatusMessage = outcome.ErrorMessage ?? "无法识别当前账号身份",
                        Records = Array.Empty<QuotaRecord>(),
                        AccountGeneration = _snapshot.AccountGeneration + 1
                    };
                    return (_snapshot, true);

                case ProviderFetchStatus.CliMissing:
                    _snapshot = new ProviderSnapshot
                    {
                        Provider = _snapshot.Provider,
                        AccountKey = null,
                        PlanLabel = null,
                        WorkspaceName = null,
                        OverallState = QuotaState.Unavailable,
                        IsCliMissing = true,
                        LastSuccessUtc = null,
                        StatusMessage = outcome.ErrorMessage ?? "未找到官方 CLI 工具",
                        Records = Array.Empty<QuotaRecord>(),
                        AccountGeneration = _snapshot.AccountGeneration + 1
                    };
                    return (_snapshot, true);

                case ProviderFetchStatus.TransientError:
                    if (_snapshot.Records.Count > 0 && !string.IsNullOrWhiteSpace(_snapshot.AccountKey))
                    {
                        // Preserve last successful snapshot for the SAME account and mark as Stale.
                        var staleRecords = _snapshot.Records
                            .Select(r => r with { State = QuotaState.Stale })
                            .ToArray();

                        _snapshot = _snapshot with
                        {
                            OverallState = QuotaState.Stale,
                            StatusMessage = outcome.ErrorMessage ?? "读取失败，已保留上次数据",
                            Records = staleRecords
                        };
                        return (_snapshot, true);
                    }

                    // First-ever failure: show unavailable ("暂无数据").
                    _snapshot = _snapshot with
                    {
                        OverallState = QuotaState.Unavailable,
                        StatusMessage = outcome.ErrorMessage ?? "暂无数据",
                        Records = Array.Empty<QuotaRecord>()
                    };
                    return (_snapshot, true);

                case ProviderFetchStatus.Success:
                    var accountSwitched = !string.IsNullOrWhiteSpace(_snapshot.AccountKey) &&
                                          !string.Equals(_snapshot.AccountKey, outcome.AccountKey, StringComparison.Ordinal);

                    var nextGeneration = accountSwitched
                        ? _snapshot.AccountGeneration + 1
                        : _snapshot.AccountGeneration;

                    var normalizedRecords = outcome.Records
                        .Select(r => NormalizeRecordState(r, outcome.AccountKey, nowUtc))
                        .ToArray();

                    _snapshot = new ProviderSnapshot
                    {
                        Provider = _snapshot.Provider,
                        AccountKey = outcome.AccountKey,
                        PlanLabel = outcome.PlanLabel ?? _snapshot.PlanLabel,
                        WorkspaceName = outcome.WorkspaceName,
                        OverallState = normalizedRecords.Length > 0 ? QuotaState.Fresh : QuotaState.Unavailable,
                        IsCliMissing = false,
                        LastSuccessUtc = nowUtc,
                        StatusMessage = normalizedRecords.Length > 0 ? null : "暂无数据",
                        Records = normalizedRecords,
                        AccountGeneration = nextGeneration
                    };
                    return (_snapshot, true);

                default:
                    return (_snapshot, false);
            }
        }
    }

    /// <summary>
    /// Updates local clock-derived PendingReset states without issuing network requests.
    /// Keeps Stale overall state if already stale.
    /// </summary>
    public ProviderSnapshot EvaluateClockTick(DateTimeOffset nowUtc)
    {
        lock (_gate)
        {
            if (_snapshot.Records.Count == 0)
                return _snapshot;

            var changed = false;
            var updated = new QuotaRecord[_snapshot.Records.Count];
            for (var i = 0; i < _snapshot.Records.Count; i++)
            {
                var r = _snapshot.Records[i];
                if (r.ResetAtUtc.HasValue && r.ResetAtUtc.Value <= nowUtc && r.State == QuotaState.Fresh)
                {
                    updated[i] = r with { State = QuotaState.PendingReset };
                    changed = true;
                }
                else
                {
                    updated[i] = r;
                }
            }

            if (changed)
            {
                _snapshot = _snapshot with { Records = updated };
            }

            return _snapshot;
        }
    }

    private static QuotaRecord NormalizeRecordState(QuotaRecord r, string? accountKey, DateTimeOffset nowUtc)
    {
        var state = r.State;
        if (state == QuotaState.Fresh && r.ResetAtUtc.HasValue && r.ResetAtUtc.Value <= nowUtc)
        {
            state = QuotaState.PendingReset;
        }

        return r with
        {
            AccountKey = accountKey ?? r.AccountKey,
            LastSuccessUtc = r.LastSuccessUtc ?? nowUtc,
            State = state
        };
    }
}
