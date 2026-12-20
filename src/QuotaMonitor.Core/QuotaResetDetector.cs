namespace QuotaMonitor.Core;

/// <summary>
/// Detects real quota cycle resets for the same account while the app is running.
/// Avoids false positives on initial load, account switches, or minor reset timestamp drift.
/// </summary>
public sealed class QuotaResetDetector
{
    private static readonly TimeSpan ResetRollForwardThreshold = TimeSpan.FromMinutes(10);
    private const double SignificantRefillDeltaPct = 15.0;

    private readonly Dictionary<string, QuotaRecord> _lastByScope = new(StringComparer.Ordinal);
    private readonly Dictionary<ProviderKind, string?> _lastAccountByProvider = new();
    private readonly object _gate = new();

    public IReadOnlyList<QuotaRecord> DetectResets(ProviderSnapshot snapshot)
    {
        var resets = new List<QuotaRecord>();

        lock (_gate)
        {
            if (snapshot.OverallState is QuotaState.SignedOut or QuotaState.IdentityUnknown)
            {
                ClearProvider(snapshot.Provider);
                return resets;
            }

            if (snapshot.OverallState != QuotaState.Fresh || string.IsNullOrWhiteSpace(snapshot.AccountKey))
            {
                return resets;
            }

            // If account switched, clear previous account's baseline and do NOT fire reset effects.
            if (_lastAccountByProvider.TryGetValue(snapshot.Provider, out var prevAcct) &&
                !string.Equals(prevAcct, snapshot.AccountKey, StringComparison.Ordinal))
            {
                ClearProvider(snapshot.Provider);
            }

            _lastAccountByProvider[snapshot.Provider] = snapshot.AccountKey;

            foreach (var curr in snapshot.Records)
            {
                if (curr.State != QuotaState.Fresh || curr.MetricKind == QuotaMetricKind.Unlimited)
                    continue;

                var key = BuildScopeKey(curr);
                if (_lastByScope.TryGetValue(key, out var prev))
                {
                    if (IsResetTransition(prev, curr))
                    {
                        resets.Add(curr);
                    }
                }

                _lastByScope[key] = curr;
            }
        }

        return resets;
    }

    private void ClearProvider(ProviderKind provider)
    {
        var prefix = provider.ToString().ToLowerInvariant() + "|";
        var keysToRemove = _lastByScope.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList();
        foreach (var k in keysToRemove)
        {
            _lastByScope.Remove(k);
        }
        _lastAccountByProvider.Remove(provider);
    }

    private static bool IsResetTransition(QuotaRecord prev, QuotaRecord curr)
    {
        // 1. Explicit cycle ID changed.
        if (!string.IsNullOrWhiteSpace(prev.CycleId) &&
            !string.IsNullOrWhiteSpace(curr.CycleId) &&
            !string.Equals(prev.CycleId, curr.CycleId, StringComparison.Ordinal))
        {
            return true;
        }

        // 2. ResetAtUtc rolled forward significantly (> 10 minutes), ignoring minor server clock drift.
        if (prev.ResetAtUtc.HasValue && curr.ResetAtUtc.HasValue)
        {
            if (curr.ResetAtUtc.Value - prev.ResetAtUtc.Value > ResetRollForwardThreshold)
            {
                return true;
            }
        }

        // 3. Quota refilled significantly (e.g., 60% -> 100% or Antigravity resetting to 100% where reset_time becomes null).
        if (prev.RemainingPct.HasValue && curr.RemainingPct.HasValue)
        {
            if (curr.RemainingPct.Value - prev.RemainingPct.Value >= SignificantRefillDeltaPct)
            {
                return true;
            }

            // Transition from used (< 99.5%) with a known reset time to 100% with no reset time (full refresh).
            if (prev.RemainingPct.Value < 99.5 &&
                curr.RemainingPct.Value >= 99.5 &&
                prev.ResetAtUtc.HasValue &&
                !curr.ResetAtUtc.HasValue)
            {
                return true;
            }
        }

        return false;
    }

    private static string BuildScopeKey(QuotaRecord r) =>
        $"{r.Provider.ToString().ToLowerInvariant()}|{r.AccountKey}|{r.GroupKey}|{r.EffectiveWindowKey}";
}
