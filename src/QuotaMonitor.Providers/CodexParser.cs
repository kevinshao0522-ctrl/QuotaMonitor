using System.Text.Json;
using QuotaMonitor.Core;

namespace QuotaMonitor.Providers;

public sealed record CodexAccountInfo(
    bool IsSignedOut,
    string? AccountKey,
    string? PlanLabel,
    string? WorkspaceName = null);

public static class CodexParser
{
    public static CodexAccountInfo ParseAccountRead(string jsonLine)
    {
        using var doc = JsonDocument.Parse(jsonLine);
        var root = doc.RootElement;

        if (root.TryGetProperty("error", out _))
        {
            return new CodexAccountInfo(IsSignedOut: true, AccountKey: null, PlanLabel: null);
        }

        if (!root.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object)
        {
            return new CodexAccountInfo(IsSignedOut: false, AccountKey: null, PlanLabel: null);
        }

        if (!result.TryGetProperty("account", out var account) || account.ValueKind != JsonValueKind.Object)
        {
            return new CodexAccountInfo(IsSignedOut: true, AccountKey: null, PlanLabel: null);
        }

        string? planType = TryGetString(account, "planType");
        string? workspaceName = TryGetString(account, "workspaceName");
        string? rawIdentity = TryGetString(result, "userId")
                              ?? TryGetString(account, "email")
                              ?? (result.TryGetProperty("workspaceRouting", out var wr) && wr.ValueKind == JsonValueKind.Object
                                  ? TryGetString(wr, "chatgptAccountId")
                                  : null);

        var accountKey = IdentityHasher.ComputeAccountKey(ProviderKind.Codex, rawIdentity);
        return new CodexAccountInfo(
            IsSignedOut: false,
            AccountKey: accountKey,
            PlanLabel: FormatPlanLabel(planType),
            WorkspaceName: workspaceName);
    }

    public static ProviderFetchOutcome ParseRateLimitsRead(
        string jsonLine,
        CodexAccountInfo accountInfo,
        DateTimeOffset nowUtc)
    {
        using var doc = JsonDocument.Parse(jsonLine);
        var root = doc.RootElement;

        if (root.TryGetProperty("error", out var err))
        {
            var msg = TryGetString(err, "message") ?? "Codex 接口返回错误";
            return new ProviderFetchOutcome
            {
                Provider = ProviderKind.Codex,
                Status = ProviderFetchStatus.TransientError,
                AccountKey = accountInfo.AccountKey,
                PlanLabel = accountInfo.PlanLabel,
                WorkspaceName = accountInfo.WorkspaceName,
                ErrorMessage = msg
            };
        }

        if (!root.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object)
        {
            return new ProviderFetchOutcome
            {
                Provider = ProviderKind.Codex,
                Status = ProviderFetchStatus.TransientError,
                AccountKey = accountInfo.AccountKey,
                PlanLabel = accountInfo.PlanLabel,
                WorkspaceName = accountInfo.WorkspaceName,
                ErrorMessage = "Codex 返回格式异常"
            };
        }

        var accountKey = accountInfo.AccountKey
                         ?? IdentityHasher.ComputeAccountKey(ProviderKind.Codex, TryGetString(result, "accountId"));

        if (string.IsNullOrWhiteSpace(accountKey))
        {
            return new ProviderFetchOutcome
            {
                Provider = ProviderKind.Codex,
                Status = ProviderFetchStatus.IdentityUnknown,
                PlanLabel = accountInfo.PlanLabel,
                WorkspaceName = accountInfo.WorkspaceName,
                ErrorMessage = "无法识别 Codex 当前账号标识"
            };
        }

        // Prefer the explicit "codex" pool inside rateLimitsByLimitId so unrelated feature pools are never summed.
        JsonElement pool = default;
        var hasPool = false;

        if (result.TryGetProperty("rateLimitsByLimitId", out var byId) && byId.ValueKind == JsonValueKind.Object)
        {
            if (byId.TryGetProperty("codex", out var codexPool) && codexPool.ValueKind == JsonValueKind.Object)
            {
                pool = codexPool;
                hasPool = true;
            }
        }

        if (!hasPool && result.TryGetProperty("rateLimits", out var defaultPool) && defaultPool.ValueKind == JsonValueKind.Object)
        {
            pool = defaultPool;
            hasPool = true;
        }

        if (!hasPool)
        {
            return new ProviderFetchOutcome
            {
                Provider = ProviderKind.Codex,
                Status = ProviderFetchStatus.TransientError,
                AccountKey = accountKey,
                PlanLabel = accountInfo.PlanLabel,
                WorkspaceName = accountInfo.WorkspaceName,
                ErrorMessage = "Codex 未返回限额数据"
            };
        }

        var planLabel = accountInfo.PlanLabel ?? FormatPlanLabel(TryGetString(pool, "planType"));

        // Dynamically collect ONLY the windows actually returned by the user's tier (Free, Go, Plus, Pro, Team, Enterprise, Edu),
        // keyed by windowDurationMins without relying on primary/secondary order (T01).
        var windowsByDuration = new Dictionary<int, JsonElement>();
        foreach (var propName in new[] { "primary", "secondary", "tertiary" })
        {
            if (pool.TryGetProperty(propName, out var win) && win.ValueKind == JsonValueKind.Object)
            {
                if (TryGetInt(win, "windowDurationMins", out var mins) && mins > 0)
                {
                    windowsByDuration[mins] = win;
                }
            }
        }

        var records = new List<QuotaRecord>();
        foreach (var kv in windowsByDuration.OrderBy(k => k.Key))
        {
            var mins = kv.Key;
            var win = kv.Value;
            var remainingPct = ParseRemainingPct(win);
            var resetAtUtc = ParseUnixSecondsUtc(win, "resetsAt");
            var state = remainingPct.HasValue ? QuotaState.Fresh : QuotaState.Unavailable;

            records.Add(new QuotaRecord
            {
                Provider = ProviderKind.Codex,
                AccountKey = accountKey,
                GroupKey = "codex",
                GroupName = "Codex",
                WindowMinutes = mins,
                WindowKey = mins switch
                {
                    QuotaWindowMinutes.FiveHour => "5h",
                    QuotaWindowMinutes.Weekly => "weekly",
                    QuotaWindowMinutes.Monthly => "monthly",
                    _ => $"{mins}m"
                },
                MetricKind = QuotaMetricKind.Percentage,
                RemainingPct = remainingPct,
                ResetAtUtc = resetAtUtc,
                LastSuccessUtc = nowUtc,
                State = state
            });
        }

        // Handle credits / unlimited / enterprise spend-control tiers cleanly.
        if (pool.TryGetProperty("credits", out var credits) && credits.ValueKind == JsonValueKind.Object)
        {
            var isUnlimited = credits.TryGetProperty("unlimited", out var uProp) && uProp.ValueKind == JsonValueKind.True;
            var hasCredits = credits.TryGetProperty("hasCredits", out var hcProp) && hcProp.ValueKind == JsonValueKind.True;
            var balanceStr = TryGetString(credits, "balance");

            if (isUnlimited && records.Count == 0)
            {
                records.Add(new QuotaRecord
                {
                    Provider = ProviderKind.Codex,
                    AccountKey = accountKey,
                    GroupKey = "codex",
                    GroupName = "Codex",
                    WindowMinutes = 0,
                    WindowKey = "unlimited",
                    WindowLabelOverride = "订阅额度",
                    MetricKind = QuotaMetricKind.Unlimited,
                    RemainingPct = 100.0,
                    DisplayValueOverride = "无限",
                    LastSuccessUtc = nowUtc,
                    State = QuotaState.Fresh
                });
            }
            else if (hasCredits && !string.IsNullOrWhiteSpace(balanceStr) &&
                     double.TryParse(balanceStr, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var balVal) &&
                     balVal > 0)
            {
                records.Add(new QuotaRecord
                {
                    Provider = ProviderKind.Codex,
                    AccountKey = accountKey,
                    GroupKey = "codex",
                    GroupName = "Codex",
                    WindowMinutes = 0,
                    WindowKey = "credits",
                    WindowLabelOverride = "积分余额",
                    MetricKind = QuotaMetricKind.Credits,
                    RemainingPct = 100.0,
                    DisplayValueOverride = balanceStr,
                    LastSuccessUtc = nowUtc,
                    State = QuotaState.Fresh
                });
            }
        }

        if (records.Count == 0 &&
            pool.TryGetProperty("spendControlReached", out var scProp) &&
            scProp.ValueKind == JsonValueKind.True)
        {
            records.Add(new QuotaRecord
            {
                Provider = ProviderKind.Codex,
                AccountKey = accountKey,
                GroupKey = "codex",
                GroupName = "Codex",
                WindowMinutes = QuotaWindowMinutes.Monthly,
                WindowKey = "spend_control",
                WindowLabelOverride = "预算上限",
                MetricKind = QuotaMetricKind.Credits,
                RemainingPct = 0.0,
                DisplayValueOverride = "已达上限",
                LastSuccessUtc = nowUtc,
                State = QuotaState.Fresh
            });
        }

        return new ProviderFetchOutcome
        {
            Provider = ProviderKind.Codex,
            Status = ProviderFetchStatus.Success,
            AccountKey = accountKey,
            PlanLabel = planLabel,
            WorkspaceName = accountInfo.WorkspaceName,
            Records = records
        };
    }

    private static double? ParseRemainingPct(JsonElement window)
    {
        if (!window.TryGetProperty("usedPercent", out var usedProp))
            return null;

        if (usedProp.ValueKind != JsonValueKind.Number || !usedProp.TryGetDouble(out var used))
            return null;

        if (double.IsNaN(used) || double.IsInfinity(used) || used < 0.0 || used > 100.0)
            return null;

        return Math.Clamp(100.0 - used, 0.0, 100.0);
    }

    private static DateTimeOffset? ParseUnixSecondsUtc(JsonElement obj, string propName)
    {
        if (!obj.TryGetProperty(propName, out var prop))
            return null;

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var secs) && secs > 0)
        {
            try
            {
                return DateTimeOffset.FromUnixTimeSeconds(secs);
            }
            catch
            {
                return null;
            }
        }

        if (prop.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(prop.GetString(), out var parsed))
        {
            return parsed.ToUniversalTime();
        }

        return null;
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

    private static bool TryGetInt(JsonElement obj, string propName, out int value)
    {
        value = 0;
        if (obj.TryGetProperty(propName, out var prop) && prop.ValueKind == JsonValueKind.Number)
        {
            return prop.TryGetInt32(out value);
        }
        return false;
    }

    public static string? FormatPlanLabel(string? planType)
    {
        if (string.IsNullOrWhiteSpace(planType))
            return null;

        return planType.Trim().ToLowerInvariant() switch
        {
            "free" => "Free",
            "go" => "Go",
            "plus" => "Plus",
            "pro" => "Pro",
            "team" => "Team",
            "business" => "Business",
            "enterprise" => "Enterprise",
            "edu" or "education" => "Edu",
            _ => planType.Trim()
        };
    }
}
