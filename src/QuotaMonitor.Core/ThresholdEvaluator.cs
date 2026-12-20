using System.Text.Json;

namespace QuotaMonitor.Core;

public sealed class CycleDedupeEntry
{
    public string CycleKey { get; set; } = string.Empty;
    public DateTimeOffset? ResetAtUtc { get; set; }
    public HashSet<int> NotifiedThresholds { get; set; } = new();
}

public sealed class NotificationStateData
{
    public Dictionary<string, CycleDedupeEntry> Entries { get; set; } = new(StringComparer.Ordinal);
}

public interface INotificationStateStore
{
    NotificationStateData Load();
    void Save(NotificationStateData data);
}

public sealed class InMemoryNotificationStateStore : INotificationStateStore
{
    private NotificationStateData _data = new();

    public NotificationStateData Load()
    {
        var copy = new NotificationStateData();
        foreach (var kv in _data.Entries)
        {
            copy.Entries[kv.Key] = new CycleDedupeEntry
            {
                CycleKey = kv.Value.CycleKey,
                ResetAtUtc = kv.Value.ResetAtUtc,
                NotifiedThresholds = new HashSet<int>(kv.Value.NotifiedThresholds)
            };
        }
        return copy;
    }

    public void Save(NotificationStateData data)
    {
        var copy = new NotificationStateData();
        foreach (var kv in data.Entries)
        {
            copy.Entries[kv.Key] = new CycleDedupeEntry
            {
                CycleKey = kv.Value.CycleKey,
                ResetAtUtc = kv.Value.ResetAtUtc,
                NotifiedThresholds = new HashSet<int>(kv.Value.NotifiedThresholds)
            };
        }
        _data = copy;
    }
}

public sealed class FileNotificationStateStore : INotificationStateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _filePath;

    public FileNotificationStateStore(string filePath)
    {
        _filePath = filePath;
    }

    public NotificationStateData Load()
    {
        try
        {
            if (!File.Exists(_filePath))
                return new NotificationStateData();

            var json = File.ReadAllText(_filePath);
            return JsonSerializer.Deserialize<NotificationStateData>(json, JsonOptions) ?? new NotificationStateData();
        }
        catch
        {
            return new NotificationStateData();
        }
    }

    public void Save(NotificationStateData data)
    {
        try
        {
            var dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var tmp = _filePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(data, JsonOptions));
            File.Move(tmp, _filePath, overwrite: true);
        }
        catch
        {
            // Ignore disk write failures so monitoring keeps working.
        }
    }
}

/// <summary>
/// Evaluates low-quota thresholds (20%, 10%, 5%) with per-account, per-group, per-window, per-cycle deduplication.
/// </summary>
public sealed class ThresholdEvaluator
{
    public static readonly int[] ThresholdsDescending = { 20, 10, 5 };
    private static readonly TimeSpan ResetDriftTolerance = TimeSpan.FromMinutes(5);

    private readonly INotificationStateStore _store;
    private readonly object _gate = new();
    private NotificationStateData _state;

    public ThresholdEvaluator(INotificationStateStore store)
    {
        _store = store;
        _state = _store.Load();
    }

    public IReadOnlyList<QuotaAlert> Evaluate(IEnumerable<QuotaRecord> records)
    {
        var alerts = new List<QuotaAlert>();
        var dirty = false;

        lock (_gate)
        {
            foreach (var record in records)
            {
                // Never alert when stale, pending reset, identity unknown, signed out, unavailable, unlimited, or percentage unknown.
                if (record.State != QuotaState.Fresh)
                    continue;
                if (record.MetricKind == QuotaMetricKind.Unlimited)
                    continue;
                if (string.IsNullOrWhiteSpace(record.AccountKey))
                    continue;
                if (!record.RemainingPct.HasValue || double.IsNaN(record.RemainingPct.Value) || double.IsInfinity(record.RemainingPct.Value))
                    continue;

                var pct = Math.Clamp(record.RemainingPct.Value, 0.0, 100.0);
                var scopeKey = BuildScopeKey(record);

                if (!_state.Entries.TryGetValue(scopeKey, out var entry))
                {
                    entry = new CycleDedupeEntry
                    {
                        CycleKey = ResolveCycleKey(record, null),
                        ResetAtUtc = record.ResetAtUtc
                    };
                    _state.Entries[scopeKey] = entry;
                    dirty = true;
                }
                else
                {
                    var isNewCycle = IsNewCycle(entry, record);
                    if (isNewCycle)
                    {
                        entry.CycleKey = ResolveCycleKey(record, null);
                        entry.ResetAtUtc = record.ResetAtUtc;
                        entry.NotifiedThresholds.Clear();
                        dirty = true;
                    }
                    else if (record.ResetAtUtc.HasValue && entry.ResetAtUtc.HasValue)
                    {
                        // Keep the latest timestamp within drift tolerance without resetting notified thresholds.
                        entry.ResetAtUtc = record.ResetAtUtc;
                    }
                }

                // Determine all crossed thresholds not yet notified in this cycle.
                var newlyCrossed = new List<int>();
                foreach (var threshold in ThresholdsDescending)
                {
                    if (pct <= threshold && !entry.NotifiedThresholds.Contains(threshold))
                    {
                        newlyCrossed.Add(threshold);
                    }
                }

                if (newlyCrossed.Count > 0)
                {
                    // Emit only the single most urgent threshold, while marking all crossed thresholds as notified.
                    var mostUrgent = newlyCrossed.Min();
                    foreach (var t in newlyCrossed)
                    {
                        entry.NotifiedThresholds.Add(t);
                    }
                    dirty = true;

                    alerts.Add(new QuotaAlert
                    {
                        Provider = record.Provider,
                        AccountKey = record.AccountKey!,
                        GroupKey = record.GroupKey,
                        GroupName = record.GroupName,
                        WindowMinutes = record.WindowMinutes,
                        WindowLabel = QuotaFormatting.FormatWindowLabel(record),
                        ThresholdPct = mostUrgent,
                        RemainingPct = pct,
                        ResetAtUtc = record.ResetAtUtc,
                        CycleKey = entry.CycleKey
                    });
                }
            }

            if (dirty)
            {
                _store.Save(_state);
            }
        }

        return alerts;
    }

    private static string BuildScopeKey(QuotaRecord record) =>
        $"{record.Provider.ToString().ToLowerInvariant()}|{record.AccountKey}|{record.GroupKey}|{record.EffectiveWindowKey}";

    private static bool IsNewCycle(CycleDedupeEntry existing, QuotaRecord current)
    {
        if (!string.IsNullOrWhiteSpace(current.CycleId))
        {
            return !string.Equals(existing.CycleKey, current.CycleId, StringComparison.Ordinal);
        }

        if (current.ResetAtUtc.HasValue && existing.ResetAtUtc.HasValue)
        {
            var delta = (current.ResetAtUtc.Value - existing.ResetAtUtc.Value).Duration();
            return delta > ResetDriftTolerance;
        }

        // Transitioning from unknown reset time to a known reset time (or vice versa):
        if (current.ResetAtUtc.HasValue != existing.ResetAtUtc.HasValue)
        {
            return true;
        }

        return false;
    }

    private static string ResolveCycleKey(QuotaRecord record, CycleDedupeEntry? existing)
    {
        if (!string.IsNullOrWhiteSpace(record.CycleId))
            return record.CycleId!;
        if (record.ResetAtUtc.HasValue)
            return record.ResetAtUtc.Value.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ");
        return existing?.CycleKey ?? "unknown-cycle";
    }
}
