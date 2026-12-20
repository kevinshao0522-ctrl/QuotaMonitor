using System.Text.Json;
using System.Text.RegularExpressions;
using QuotaMonitor.Core;

namespace QuotaMonitor.Providers;

public sealed record AntigravityLoginInfo(
    bool IsSignedOut,
    bool IsIdentityUnknown,
    string? AccountKey);

public static partial class AntigravityParser
{
    [GeneratedRegex(@"Signed\s+in\s+as\s+([^\s\(\)]+)", RegexOptions.IgnoreCase)]
    private static partial Regex SignedInRegex();

    public static AntigravityLoginInfo ParseLoginStatus(int exitCode, string stdout, string stderr)
    {
        var combined = $"{stdout}\n{stderr}";
        if (combined.Contains("not signed in", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("not logged in", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("signed out", StringComparison.OrdinalIgnoreCase))
        {
            return new AntigravityLoginInfo(IsSignedOut: true, IsIdentityUnknown: false, AccountKey: null);
        }

        var match = SignedInRegex().Match(combined);
        if (match.Success)
        {
            var rawId = match.Groups[1].Value.Trim().TrimEnd('.', ',');
            var accountKey = IdentityHasher.ComputeAccountKey(ProviderKind.Antigravity, rawId);
            if (!string.IsNullOrWhiteSpace(accountKey))
            {
                return new AntigravityLoginInfo(IsSignedOut: false, IsIdentityUnknown: false, AccountKey: accountKey);
            }
        }

        if (exitCode != 0)
        {
            return new AntigravityLoginInfo(IsSignedOut: true, IsIdentityUnknown: false, AccountKey: null);
        }

        // Logged in reported without an identifiable account key: mark identity unknown (R3).
        return new AntigravityLoginInfo(IsSignedOut: false, IsIdentityUnknown: true, AccountKey: null);
    }

    public static ProviderFetchOutcome ParseUsageJson(
        string json,
        string? accountKey,
        DateTimeOffset nowUtc)
    {
        if (string.IsNullOrWhiteSpace(accountKey))
        {
            return new ProviderFetchOutcome
            {
                Provider = ProviderKind.Antigravity,
                Status = ProviderFetchStatus.IdentityUnknown,
                ErrorMessage = "无法识别 Antigravity 当前账号标识"
            };
        }

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (root.TryGetProperty("status", out var statusProp) &&
            statusProp.ValueKind == JsonValueKind.String &&
            !string.Equals(statusProp.GetString(), "SUCCESS", StringComparison.OrdinalIgnoreCase))
        {
            return new ProviderFetchOutcome
            {
                Provider = ProviderKind.Antigravity,
                Status = ProviderFetchStatus.TransientError,
                AccountKey = accountKey,
                ErrorMessage = $"Antigravity 返回状态异常：{statusProp.GetString()}"
            };
        }

        if (!root.TryGetProperty("command", out var cmd) ||
            cmd.ValueKind != JsonValueKind.Object ||
            !cmd.TryGetProperty("data", out var data) ||
            data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty("groups", out var groupsProp) ||
            groupsProp.ValueKind != JsonValueKind.Array)
        {
            return new ProviderFetchOutcome
            {
                Provider = ProviderKind.Antigravity,
                Status = ProviderFetchStatus.TransientError,
                AccountKey = accountKey,
                ErrorMessage = "Antigravity 返回数据缺少 groups 字段"
            };
        }

        var records = new List<QuotaRecord>();
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var group in groupsProp.EnumerateArray())
        {
            if (group.ValueKind != JsonValueKind.Object)
                continue;

            var groupName = TryGetString(group, "name") ?? "未知模型组";
            var groupDesc = TryGetString(group, "description");

            if (!group.TryGetProperty("buckets", out var bucketsProp) || bucketsProp.ValueKind != JsonValueKind.Array)
                continue;

            var parsedBuckets = new List<(int WindowMinutes, QuotaRecord Record)>();
            string? derivedGroupKey = null;

            foreach (var bucket in bucketsProp.EnumerateArray())
            {
                if (bucket.ValueKind != JsonValueKind.Object)
                    continue;

                var bucketId = TryGetString(bucket, "id");
                var windowStr = TryGetString(bucket, "window");
                var windowMins = ParseWindowMinutes(windowStr, bucketId);
                if (windowMins <= 0)
                    continue;

                derivedGroupKey ??= DeriveGroupKey(bucketId, groupName);

                var dedupeKey = $"{derivedGroupKey}|{windowMins}";
                if (!seenKeys.Add(dedupeKey))
                    continue;

                var remainingPct = ParseRemainingPct(bucket);
                var (remainingCount, unit) = ParseRemainingCount(bucket);
                var resetAtUtc = ParseIsoUtc(bucket, "reset_time");
                var cycleId = TryGetString(bucket, "cycle_id");

                var state = (remainingPct.HasValue || remainingCount.HasValue)
                    ? QuotaState.Fresh
                    : QuotaState.Unavailable;

                var metricKind = remainingPct.HasValue
                    ? QuotaMetricKind.Percentage
                    : (remainingCount.HasValue ? QuotaMetricKind.Count : QuotaMetricKind.Percentage);

                parsedBuckets.Add((windowMins, new QuotaRecord
                {
                    Provider = ProviderKind.Antigravity,
                    AccountKey = accountKey,
                    GroupKey = derivedGroupKey,
                    GroupName = groupName,
                    GroupDescription = groupDesc,
                    WindowMinutes = windowMins,
                    WindowKey = windowMins switch
                    {
                        QuotaWindowMinutes.FiveHour => "5h",
                        QuotaWindowMinutes.Weekly => "weekly",
                        QuotaWindowMinutes.Monthly => "monthly",
                        _ => $"{windowMins}m"
                    },
                    MetricKind = metricKind,
                    RemainingPct = remainingPct,
                    RemainingCount = remainingCount,
                    RemainingCountUnit = unit,
                    ResetAtUtc = resetAtUtc,
                    LastSuccessUtc = nowUtc,
                    State = state,
                    CycleId = cycleId
                }));
            }

            // Order 5h before weekly within each group for consistent display.
            foreach (var item in parsedBuckets.OrderBy(x => x.WindowMinutes))
            {
                records.Add(item.Record);
            }
        }

        // Dynamically detect plan/tier if provided by agy JSON; never hardcode "Google AI Pro"
        // so Free, AI Plus, AI Pro, AI Ultra, Team Standard/Premium, and Enterprise all display accurately.
        var planLabel = TryGetString(data, "plan")
                        ?? TryGetString(data, "plan_name")
                        ?? TryGetString(data, "tier");

        return new ProviderFetchOutcome
        {
            Provider = ProviderKind.Antigravity,
            Status = ProviderFetchStatus.Success,
            AccountKey = accountKey,
            PlanLabel = FormatAntigravityPlan(planLabel),
            Records = records
        };
    }

    private static string? FormatAntigravityPlan(string? rawPlan)
    {
        if (string.IsNullOrWhiteSpace(rawPlan))
            return null;

        return rawPlan.Trim().ToLowerInvariant() switch
        {
            "free" => "Free",
            "plus" or "google_ai_plus" => "AI Plus",
            "pro" or "google_ai_pro" => "Google AI Pro",
            "ultra" or "google_ai_ultra" => "Google AI Ultra",
            "team_standard" => "Team Standard",
            "team_premium" => "Team Premium",
            "enterprise" => "Enterprise",
            _ => rawPlan.Trim()
        };
    }

    private static string DeriveGroupKey(string? bucketId, string groupName)
    {
        if (!string.IsNullOrWhiteSpace(bucketId))
        {
            var trimmed = bucketId.Trim().ToLowerInvariant();
            foreach (var suffix in new[] { "-weekly", "-5h", "_weekly", "_5h" })
            {
                if (trimmed.EndsWith(suffix, StringComparison.Ordinal))
                {
                    var prefix = trimmed[..^suffix.Length];
                    if (!string.IsNullOrWhiteSpace(prefix))
                        return prefix;
                }
            }
        }

        return groupName.Trim().ToLowerInvariant();
    }

    private static int ParseWindowMinutes(string? windowStr, string? bucketId)
    {
        var w = (windowStr ?? string.Empty).Trim().ToLowerInvariant();
        if (w is "5h" or "5_hour" or "five_hour" or "300m" or "300")
            return QuotaWindowMinutes.FiveHour;
        if (w is "weekly" or "week" or "7d" or "10080m" or "10080")
            return QuotaWindowMinutes.Weekly;
        if (w is "monthly" or "month" or "30d" or "43200m" or "43200")
            return QuotaWindowMinutes.Monthly;

        var id = (bucketId ?? string.Empty).Trim().ToLowerInvariant();
        if (id.EndsWith("-5h") || id.EndsWith("_5h"))
            return QuotaWindowMinutes.FiveHour;
        if (id.EndsWith("-weekly") || id.EndsWith("_weekly"))
            return QuotaWindowMinutes.Weekly;
        if (id.EndsWith("-monthly") || id.EndsWith("_monthly"))
            return QuotaWindowMinutes.Monthly;

        return 0;
    }

    private static double? ParseRemainingPct(JsonElement bucket)
    {
        if (bucket.TryGetProperty("remaining_fraction", out var fracProp) &&
            fracProp.ValueKind == JsonValueKind.Number &&
            fracProp.TryGetDouble(out var frac) &&
            !double.IsNaN(frac) && !double.IsInfinity(frac) &&
            frac >= 0.0 && frac <= 1.0)
        {
            return Math.Clamp(frac * 100.0, 0.0, 100.0);
        }

        if (bucket.TryGetProperty("remaining_percent", out var pctProp) &&
            pctProp.ValueKind == JsonValueKind.Number &&
            pctProp.TryGetDouble(out var pct) &&
            !double.IsNaN(pct) && !double.IsInfinity(pct) &&
            pct >= 0.0 && pct <= 100.0)
        {
            return Math.Clamp(pct, 0.0, 100.0);
        }

        // Only compute percentage from count if both remaining and valid total > 0 are provided.
        if (bucket.TryGetProperty("remaining", out var remProp) &&
            bucket.TryGetProperty("total", out var totProp) &&
            remProp.ValueKind == JsonValueKind.Number &&
            totProp.ValueKind == JsonValueKind.Number &&
            remProp.TryGetDouble(out var rem) &&
            totProp.TryGetDouble(out var tot) &&
            tot > 0.0 && rem >= 0.0 && rem <= tot)
        {
            return Math.Clamp(rem / tot * 100.0, 0.0, 100.0);
        }

        return null;
    }

    private static (long? Count, string? Unit) ParseRemainingCount(JsonElement bucket)
    {
        if (bucket.TryGetProperty("remaining_count", out var cntProp) &&
            cntProp.ValueKind == JsonValueKind.Number &&
            cntProp.TryGetInt64(out var cnt) && cnt >= 0)
        {
            return (cnt, TryGetString(bucket, "unit"));
        }

        if (bucket.TryGetProperty("remaining", out var remProp) &&
            remProp.ValueKind == JsonValueKind.Number &&
            remProp.TryGetInt64(out var rem) && rem >= 0)
        {
            return (rem, TryGetString(bucket, "unit"));
        }

        return (null, null);
    }

    private static DateTimeOffset? ParseIsoUtc(JsonElement obj, string propName)
    {
        var s = TryGetString(obj, propName);
        if (string.IsNullOrWhiteSpace(s))
            return null;

        return DateTimeOffset.TryParse(s, out var parsed)
            ? parsed.ToUniversalTime()
            : null;
    }

    private static string? TryGetString(JsonElement obj, string propName)
    {
        if (obj.TryGetProperty(propName, out var prop) && prop.ValueKind == JsonValueKind.String)
        {
            var s = prop.GetString();
            return string.IsNullOrWhiteSpace(s) ? null : s;
        }
        return null;
    }
}
