using System.Text.Json;
using QuotaMonitor.Core;

namespace QuotaMonitor.Providers;

public sealed record ClaudeCredentialsInfo(
    string? AccessToken,
    string? AccountKey,
    string? PlanLabel,
    bool IsExpired);

public static class ClaudeCodeParser
{
    public static ClaudeCredentialsInfo ParseCredentialsJson(string json, DateTimeOffset nowUtc)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (!root.TryGetProperty("claudeAiOauth", out var oauth) || oauth.ValueKind != JsonValueKind.Object)
        {
            return new ClaudeCredentialsInfo(null, null, null, IsExpired: false);
        }

        var accessToken = TryGetString(oauth, "accessToken");
        var subscriptionType = TryGetString(oauth, "subscriptionType");
        var rateLimitTier = TryGetString(oauth, "rateLimitTier");

        var isExpired = false;
        if (oauth.TryGetProperty("expiresAt", out var expProp) &&
            expProp.ValueKind == JsonValueKind.Number &&
            expProp.TryGetInt64(out var expMs) && expMs > 0)
        {
            var expUtc = DateTimeOffset.FromUnixTimeMilliseconds(expMs);
            isExpired = expUtc <= nowUtc;
        }

        // Derive an irreversible anonymous accountKey from stable account metadata (or refreshToken/accessToken hash if absent).
        // Raw tokens/emails are NEVER stored or logged.
        var rawIdentity = TryGetString(oauth, "accountUuid")
                          ?? TryGetString(oauth, "email")
                          ?? TryGetString(oauth, "organizationUuid")
                          ?? TryGetString(oauth, "refreshToken")
                          ?? accessToken;

        var accountKey = IdentityHasher.ComputeAccountKey(ProviderKind.ClaudeCode, rawIdentity);
        var planLabel = FormatPlanLabel(subscriptionType, rateLimitTier);

        return new ClaudeCredentialsInfo(accessToken, accountKey, planLabel, isExpired);
    }

    public static ProviderFetchOutcome ParseUsageJson(
        string json,
        string? accountKey,
        string? planLabel,
        DateTimeOffset nowUtc)
    {
        if (string.IsNullOrWhiteSpace(accountKey))
        {
            return new ProviderFetchOutcome
            {
                Provider = ProviderKind.ClaudeCode,
                Status = ProviderFetchStatus.IdentityUnknown,
                PlanLabel = planLabel,
                ErrorMessage = "无法识别 Claude Code 当前账号标识"
            };
        }

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var records = new List<QuotaRecord>();

        // 1. 5-hour session window (omitted/null on tiers like Claude Ultra without a 5h limit).
        TryAddWindow(records, root, "five_hour", "5h", QuotaWindowMinutes.FiveHour, null, accountKey, nowUtc);

        // 2. 7-day overall weekly window (Pro, Max 5x/20x, Ultra, Team, Seat-based Enterprise).
        TryAddWindow(records, root, "seven_day", "weekly", QuotaWindowMinutes.Weekly, null, accountKey, nowUtc);

        // 3. Optional model-specific weekly sub-buckets (only shown when returned non-null by official API).
        TryAddWindow(records, root, "seven_day_sonnet", "weekly_sonnet", QuotaWindowMinutes.Weekly, "Sonnet 每周", accountKey, nowUtc);
        TryAddWindow(records, root, "seven_day_opus", "weekly_opus", QuotaWindowMinutes.Weekly, "Opus 每周", accountKey, nowUtc);

        // 4. Optional Extra Usage / Usage Credits (Pro/Team/Enterprise overage or usage-based plans).
        if (root.TryGetProperty("extra_usage", out var extra) && extra.ValueKind == JsonValueKind.Object)
        {
            var isEnabled = extra.TryGetProperty("is_enabled", out var enProp) && enProp.ValueKind == JsonValueKind.True;
            if (isEnabled)
            {
                double? remainingPct = ParseRemainingFromUtilization(extra);
                if (!remainingPct.HasValue &&
                    TryGetDouble(extra, "used_credits", out var used) &&
                    TryGetDouble(extra, "monthly_limit", out var limit) &&
                    limit > 0 && used >= 0)
                {
                    remainingPct = Math.Clamp((1.0 - used / limit) * 100.0, 0.0, 100.0);
                }

                records.Add(new QuotaRecord
                {
                    Provider = ProviderKind.ClaudeCode,
                    AccountKey = accountKey,
                    GroupKey = "claude_code",
                    GroupName = "Claude Code",
                    WindowMinutes = QuotaWindowMinutes.Monthly,
                    WindowKey = "monthly_extra",
                    WindowLabelOverride = "额外额度",
                    MetricKind = QuotaMetricKind.Credits,
                    RemainingPct = remainingPct,
                    ResetAtUtc = ParseIsoUtc(extra, "resets_at"),
                    LastSuccessUtc = nowUtc,
                    State = remainingPct.HasValue ? QuotaState.Fresh : QuotaState.Unavailable
                });
            }
        }

        return new ProviderFetchOutcome
        {
            Provider = ProviderKind.ClaudeCode,
            Status = ProviderFetchStatus.Success,
            AccountKey = accountKey,
            PlanLabel = planLabel,
            Records = records
        };
    }

    private static void TryAddWindow(
        List<QuotaRecord> records,
        JsonElement root,
        string jsonProp,
        string windowKey,
        int windowMinutes,
        string? labelOverride,
        string accountKey,
        DateTimeOffset nowUtc)
    {
        if (!root.TryGetProperty(jsonProp, out var win) || win.ValueKind != JsonValueKind.Object)
            return;

        var remainingPct = ParseRemainingFromUtilization(win);
        var resetAtUtc = ParseIsoUtc(win, "resets_at");

        records.Add(new QuotaRecord
        {
            Provider = ProviderKind.ClaudeCode,
            AccountKey = accountKey,
            GroupKey = "claude_code",
            GroupName = "Claude Code",
            WindowMinutes = windowMinutes,
            WindowKey = windowKey,
            WindowLabelOverride = labelOverride,
            MetricKind = QuotaMetricKind.Percentage,
            RemainingPct = remainingPct,
            ResetAtUtc = resetAtUtc,
            LastSuccessUtc = nowUtc,
            State = remainingPct.HasValue ? QuotaState.Fresh : QuotaState.Unavailable
        });
    }

    private static double? ParseRemainingFromUtilization(JsonElement obj)
    {
        if (!TryGetDouble(obj, "utilization", out var used))
            return null;

        if (double.IsNaN(used) || double.IsInfinity(used) || used < 0.0 || used > 100.0)
            return null;

        return Math.Clamp(100.0 - used, 0.0, 100.0);
    }

    public static string? FormatPlanLabel(string? subscriptionType, string? rateLimitTier)
    {
        var tier = (rateLimitTier ?? string.Empty).Trim().ToLowerInvariant();
        if (tier.Contains("max_20x") || tier.Contains("20x"))
            return "Max 20x";
        if (tier.Contains("max_5x") || tier.Contains("5x"))
            return "Max 5x";
        if (tier.Contains("ultra"))
            return "Ultra";

        var sub = (subscriptionType ?? string.Empty).Trim().ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(sub))
        {
            return sub switch
            {
                "pro" => "Pro",
                "max" => "Max",
                "ultra" => "Ultra",
                "team" => "Team",
                "enterprise" => "Enterprise",
                "free" => "Free",
                _ => subscriptionType!.Trim()
            };
        }

        if (tier.Contains("pro")) return "Pro";
        if (tier.Contains("max")) return "Max";
        if (tier.Contains("team")) return "Team";
        if (tier.Contains("enterprise")) return "Enterprise";

        return null;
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

    private static bool TryGetDouble(JsonElement obj, string propName, out double value)
    {
        value = 0;
        if (obj.TryGetProperty(propName, out var prop) && prop.ValueKind == JsonValueKind.Number)
        {
            return prop.TryGetDouble(out value);
        }
        return false;
    }
}
