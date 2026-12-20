using QuotaMonitor.Core;
using QuotaMonitor.Providers;
using Xunit;

namespace QuotaMonitor.Tests;

public sealed class FakeClock : IClock
{
    public DateTimeOffset UtcNow { get; set; }
    public TimeZoneInfo LocalTimeZone { get; set; } = TimeZoneInfo.CreateCustomTimeZone("UTC+8", TimeSpan.FromHours(8), "UTC+8", "UTC+8");

    public FakeClock(DateTimeOffset initialUtc)
    {
        UtcNow = initialUtc;
    }

    public void Advance(TimeSpan delta) => UtcNow = UtcNow.Add(delta);
}

public sealed class RecordingNotificationSender : INotificationSender
{
    public List<QuotaAlert> Sent { get; } = new();
    public void Send(QuotaAlert alert) => Sent.Add(alert);
}

public sealed class StubProvider : IQuotaProvider
{
    private readonly Func<CancellationToken, Task<ProviderFetchOutcome>> _handler;
    public ProviderKind Provider { get; }
    public int CallCount { get; private set; }

    public StubProvider(ProviderKind provider, Func<CancellationToken, Task<ProviderFetchOutcome>> handler)
    {
        Provider = provider;
        _handler = handler;
    }

    public Task<ProviderFetchOutcome> FetchAsync(CancellationToken cancellationToken)
    {
        CallCount++;
        return _handler(cancellationToken);
    }
}

public class QuotaMonitorTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 19, 7, 30, 0, TimeSpan.Zero);

    [Fact]
    public void T01_CodexParser_MapsWindowsByDuration_EvenWhenPrimarySecondarySwapped()
    {
        var accountJson = """
        {
          "id": 2,
          "result": {
            "account": { "type": "chatgpt", "email": "sanitized-user-a@example.invalid", "planType": "plus" },
            "userId": "user-a-id"
          }
        }
        """;

        // Intentionally swap primary (10080) and secondary (300), and add an unrelated limit pool.
        var swappedRateLimitsJson = """
        {
          "id": 3,
          "result": {
            "rateLimitsByLimitId": {
              "other_feature": {
                "limitId": "other_feature",
                "primary": { "usedPercent": 99, "windowDurationMins": 300, "resetsAt": 1797677888 }
              },
              "codex": {
                "limitId": "codex",
                "planType": "plus",
                "primary": { "usedPercent": 35, "windowDurationMins": 10080, "resetsAt": 1797987708 },
                "secondary": { "usedPercent": 78, "windowDurationMins": 300, "resetsAt": 1797677888 }
              }
            }
          }
        }
        """;

        var acc = CodexParser.ParseAccountRead(accountJson);
        Assert.False(acc.IsSignedOut);
        Assert.Equal("Plus", acc.PlanLabel);
        Assert.NotNull(acc.AccountKey);

        var outcome = CodexParser.ParseRateLimitsRead(swappedRateLimitsJson, acc, BaseTime);
        Assert.Equal(ProviderFetchStatus.Success, outcome.Status);
        Assert.Equal(2, outcome.Records.Count);

        var fiveHour = Assert.Single(outcome.Records, r => r.WindowMinutes == QuotaWindowMinutes.FiveHour);
        var weekly = Assert.Single(outcome.Records, r => r.WindowMinutes == QuotaWindowMinutes.Weekly);

        Assert.Equal(22.0, fiveHour.RemainingPct);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1797677888), fiveHour.ResetAtUtc);
        Assert.Equal(65.0, weekly.RemainingPct);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1797987708), weekly.ResetAtUtc);
    }

    [Fact]
    public void T02_AntigravityParser_DynamicGroups_NoDuplicates_AndGroupChangesReflected()
    {
        var login = AntigravityParser.ParseLoginStatus(0, "Signed in as user-a@example.invalid (Google OAuth).", "");
        Assert.False(login.IsSignedOut);
        Assert.False(login.IsIdentityUnknown);
        Assert.NotNull(login.AccountKey);

        var usageJson3Groups = """
        {
          "status": "SUCCESS",
          "command": {
            "name": "usage",
            "data": {
              "groups": [
                {
                  "name": "Group Alpha",
                  "description": "Models: Model A1, Model A2",
                  "buckets": [
                    { "id": "alpha-weekly", "window": "weekly", "remaining_fraction": 0.89, "reset_time": "2026-12-21T05:51:00Z" },
                    { "id": "alpha-5h", "window": "5h", "remaining_fraction": 0.73, "reset_time": "2026-12-19T09:05:05Z" },
                    { "id": "alpha-5h", "window": "5h", "remaining_fraction": 0.73, "reset_time": "2026-12-19T09:05:05Z" }
                  ]
                },
                {
                  "name": "Group Beta",
                  "description": "Models: Model B1",
                  "buckets": [
                    { "id": "beta-weekly", "window": "weekly", "remaining_fraction": 1.0 },
                    { "id": "beta-5h", "window": "5h", "remaining_fraction": 0.50, "reset_time": "2026-12-19T10:00:00Z" }
                  ]
                },
                {
                  "name": "Group Gamma",
                  "description": "Count-only group",
                  "buckets": [
                    { "id": "gamma-5h", "window": "5h", "remaining_count": 12, "unit": "次" }
                  ]
                }
              ]
            }
          }
        }
        """;

        var outcome = AntigravityParser.ParseUsageJson(usageJson3Groups, login.AccountKey, BaseTime);
        Assert.Equal(ProviderFetchStatus.Success, outcome.Status);
        // 2 (Alpha deduped) + 2 (Beta) + 1 (Gamma) = 5 records
        Assert.Equal(5, outcome.Records.Count);
        Assert.Equal(3, outcome.Records.Select(r => r.GroupKey).Distinct().Count());

        var betaWeekly = Assert.Single(outcome.Records, r => r.GroupKey == "beta" && r.WindowMinutes == QuotaWindowMinutes.Weekly);
        Assert.Equal(100.0, betaWeekly.RemainingPct);
        Assert.Null(betaWeekly.ResetAtUtc);
        Assert.Equal("重置时间未知", QuotaFormatting.FormatCountdown(betaWeekly.ResetAtUtc, BaseTime));

        var gamma = Assert.Single(outcome.Records, r => r.GroupKey == "gamma");
        Assert.Null(gamma.RemainingPct);
        Assert.Equal(12, gamma.RemainingCount);
        Assert.Equal("12 次", QuotaFormatting.FormatRemainingDisplay(gamma));
    }

    [Fact]
    public void T03_AccountSwitch_DiscardsLateResponseFromOldAccount_AndSignOutClearsState()
    {
        var coord = new ProviderStateCoordinator(ProviderKind.Codex);
        var accountA = IdentityHasher.ComputeAccountKey(ProviderKind.Codex, "acct-a")!;
        var accountB = IdentityHasher.ComputeAccountKey(ProviderKind.Codex, "acct-b")!;

        // 1. Account A initial load
        var gen0 = coord.CaptureGeneration();
        var (snapA, accA) = coord.ApplyOutcome(gen0, MakeSuccess(ProviderKind.Codex, accountA, 80, BaseTime.AddHours(2)), BaseTime);
        Assert.True(accA);
        Assert.Equal(accountA, snapA.AccountKey);

        // 2. Capture generation while A is active (simulates in-flight request for A)
        var lateRequestGenForA = coord.CaptureGeneration();

        // 3. Switch to Account B succeeds first -> generation increments
        var (snapB, accB) = coord.ApplyOutcome(lateRequestGenForA, MakeSuccess(ProviderKind.Codex, accountB, 55, BaseTime.AddHours(3)), BaseTime.AddSeconds(10));
        Assert.True(accB);
        Assert.Equal(accountB, snapB.AccountKey);
        Assert.Equal(55, snapB.Records[0].RemainingPct);
        Assert.True(snapB.AccountGeneration > lateRequestGenForA);

        // 4. Late response from Account A arrives -> must be discarded!
        var (snapAfterLate, acceptedLate) = coord.ApplyOutcome(lateRequestGenForA, MakeSuccess(ProviderKind.Codex, accountA, 5, BaseTime.AddHours(1)), BaseTime.AddSeconds(12));
        Assert.False(acceptedLate);
        Assert.Equal(accountB, snapAfterLate.AccountKey);
        Assert.Equal(55, snapAfterLate.Records[0].RemainingPct);

        // 5. Sign out clears all records
        var genB = coord.CaptureGeneration();
        var (snapOut, accOut) = coord.ApplyOutcome(genB, new ProviderFetchOutcome
        {
            Provider = ProviderKind.Codex,
            Status = ProviderFetchStatus.SignedOut
        }, BaseTime.AddSeconds(20));
        Assert.True(accOut);
        Assert.Equal(QuotaState.SignedOut, snapOut.OverallState);
        Assert.Null(snapOut.AccountKey);
        Assert.Empty(snapOut.Records);
    }

    [Fact]
    public async Task T05_RefreshService_PreventsRequestStacking_AndHandlesTimeout()
    {
        var clock = new FakeClock(BaseTime);
        var tcs = new TaskCompletionSource<ProviderFetchOutcome>();
        var stub = new StubProvider(ProviderKind.Codex, async ct =>
        {
            using var reg = ct.Register(() => tcs.TrySetCanceled(ct));
            return await tcs.Task;
        });

        var evaluator = new ThresholdEvaluator(new InMemoryNotificationStateStore());
        var sender = new RecordingNotificationSender();
        await using var service = new RefreshService(
            new[] { stub },
            evaluator,
            sender,
            clock,
            refreshInterval: TimeSpan.FromSeconds(60),
            requestTimeout: TimeSpan.FromMilliseconds(150));

        // Fire two concurrent refreshes; second must be skipped (no stacking).
        var first = service.RefreshOnceAsync(ProviderKind.Codex);
        var second = service.RefreshOnceAsync(ProviderKind.Codex);
        await Task.WhenAll(first, second);

        Assert.Equal(1, stub.CallCount);
        Assert.Equal(QuotaState.Unavailable, service.GetSnapshot(ProviderKind.Codex).OverallState);
    }

    [Fact]
    public void T06_ThresholdEvaluator_StepDown_RestartDedupe_AndZeroPercent()
    {
        var store = new InMemoryNotificationStateStore();
        var evaluator1 = new ThresholdEvaluator(store);
        var acct = IdentityHasher.ComputeAccountKey(ProviderKind.Codex, "acct-t06")!;
        var reset = BaseTime.AddHours(4);

        // 23% -> no alert
        Assert.Empty(evaluator1.Evaluate(new[] { MakeRecord(ProviderKind.Codex, acct, 23, reset) }));

        // 20% -> 20% alert
        var a20 = Assert.Single(evaluator1.Evaluate(new[] { MakeRecord(ProviderKind.Codex, acct, 20, reset) }));
        Assert.Equal(20, a20.ThresholdPct);

        // 19% -> no duplicate
        Assert.Empty(evaluator1.Evaluate(new[] { MakeRecord(ProviderKind.Codex, acct, 19, reset) }));

        // Simulate app restart with persisted store + minor 2-minute reset timestamp drift
        var evaluator2 = new ThresholdEvaluator(store);
        Assert.Empty(evaluator2.Evaluate(new[] { MakeRecord(ProviderKind.Codex, acct, 19, reset.AddMinutes(2)) }));

        // 10% -> 10% alert
        var a10 = Assert.Single(evaluator2.Evaluate(new[] { MakeRecord(ProviderKind.Codex, acct, 10, reset.AddMinutes(2)) }));
        Assert.Equal(10, a10.ThresholdPct);

        // 5% -> 5% alert
        var a5 = Assert.Single(evaluator2.Evaluate(new[] { MakeRecord(ProviderKind.Codex, acct, 5, reset.AddMinutes(2)) }));
        Assert.Equal(5, a5.ThresholdPct);

        // 0% -> no duplicate alert, and display shows "0%"
        var rec0 = MakeRecord(ProviderKind.Codex, acct, 0, reset.AddMinutes(2));
        Assert.Empty(evaluator2.Evaluate(new[] { rec0 }));
        Assert.Equal("0%", QuotaFormatting.FormatRemainingDisplay(rec0));
    }

    [Fact]
    public void T07_ThresholdEvaluator_MultiTierJump_OnlyMostUrgent_AndResetsOnNewCycle()
    {
        var store = new InMemoryNotificationStateStore();
        var evaluator = new ThresholdEvaluator(store);
        var acct = IdentityHasher.ComputeAccountKey(ProviderKind.Antigravity, "acct-t07")!;
        var cycle1Reset = BaseTime.AddHours(3);

        // 23% -> no alert
        Assert.Empty(evaluator.Evaluate(new[] { MakeRecord(ProviderKind.Antigravity, acct, 23, cycle1Reset) }));

        // Jump 23% -> 4%: emit ONLY 5% alert, and suppress 20% & 10% in same cycle
        var alert5 = Assert.Single(evaluator.Evaluate(new[] { MakeRecord(ProviderKind.Antigravity, acct, 4, cycle1Reset) }));
        Assert.Equal(5, alert5.ThresholdPct);

        // Still in cycle 1 at 9% -> suppressed
        Assert.Empty(evaluator.Evaluate(new[] { MakeRecord(ProviderKind.Antigravity, acct, 9, cycle1Reset) }));

        // Stale or unknown records must never fire alerts
        var staleRec = MakeRecord(ProviderKind.Antigravity, acct, 2, cycle1Reset.AddHours(5)) with { State = QuotaState.Stale };
        Assert.Empty(evaluator.Evaluate(new[] { staleRec }));

        // New cycle confirmed (reset shifted by +5h) and drops to 20% -> allowed to alert again!
        var cycle2Reset = cycle1Reset.AddHours(5);
        var alert20NewCycle = Assert.Single(evaluator.Evaluate(new[] { MakeRecord(ProviderKind.Antigravity, acct, 20, cycle2Reset) }));
        Assert.Equal(20, alert20NewCycle.ThresholdPct);
    }

    [Fact]
    public void T08_T09_StalePreservation_PendingReset_AndMissingFieldsNeverFakeZero()
    {
        var coord = new ProviderStateCoordinator(ProviderKind.Codex);
        var acct = IdentityHasher.ComputeAccountKey(ProviderKind.Codex, "acct-t08")!;
        var reset = BaseTime.AddMinutes(30);

        // T09: First failure -> Unavailable ("暂无数据")
        var gen0 = coord.CaptureGeneration();
        var (firstFail, _) = coord.ApplyOutcome(gen0, new ProviderFetchOutcome
        {
            Provider = ProviderKind.Codex,
            Status = ProviderFetchStatus.TransientError,
            ErrorMessage = "暂无数据"
        }, BaseTime);
        Assert.Equal(QuotaState.Unavailable, firstFail.OverallState);
        Assert.Empty(firstFail.Records);

        // Success
        var (okSnap, _) = coord.ApplyOutcome(coord.CaptureGeneration(), MakeSuccess(ProviderKind.Codex, acct, 42, reset), BaseTime);
        Assert.Equal(QuotaState.Fresh, okSnap.OverallState);

        // T08: Network failure -> keeps old value, marks Stale, preserves LastSuccessUtc
        var (staleSnap, _) = coord.ApplyOutcome(coord.CaptureGeneration(), new ProviderFetchOutcome
        {
            Provider = ProviderKind.Codex,
            Status = ProviderFetchStatus.TransientError,
            ErrorMessage = "网络异常"
        }, BaseTime.AddMinutes(10));
        Assert.Equal(QuotaState.Stale, staleSnap.OverallState);
        Assert.Equal(BaseTime, staleSnap.LastSuccessUtc);
        Assert.Equal(42, staleSnap.Records[0].RemainingPct);

        // Cross reset time while still offline -> countdown shows "待确认", still stale (does NOT fake 100%)
        Assert.Equal("待确认", QuotaFormatting.FormatCountdown(staleSnap.Records[0].ResetAtUtc, reset.AddMinutes(5)));
        Assert.Equal(QuotaState.Stale, staleSnap.OverallState);

        // Recovery clears stale marker
        var (recovered, _) = coord.ApplyOutcome(coord.CaptureGeneration(), MakeSuccess(ProviderKind.Codex, acct, 100, reset.AddHours(5)), reset.AddMinutes(6));
        Assert.Equal(QuotaState.Fresh, recovered.OverallState);
        Assert.Equal(100, recovered.Records[0].RemainingPct);

        // T09: Missing/out-of-bounds usedPercent in Codex never becomes 0%
        var badJson = """
        {
          "id": 3,
          "result": {
            "rateLimits": {
              "primary": { "usedPercent": 150, "windowDurationMins": 300 },
              "secondary": { "windowDurationMins": 10080 }
            }
          }
        }
        """;
        var parsed = CodexParser.ParseRateLimitsRead(badJson, new CodexAccountInfo(false, acct, "Plus"), BaseTime);
        Assert.All(parsed.Records, r =>
        {
            Assert.Null(r.RemainingPct);
            Assert.Equal("未知", QuotaFormatting.FormatRemainingDisplay(r));
        });
    }

    [Fact]
    public void T06_FileNotificationStateStore_PersistsDeduplicationAcrossProcessRestarts()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"qm-dedupe-test-{Guid.NewGuid():N}.json");
        try
        {
            var acct = IdentityHasher.ComputeAccountKey(ProviderKind.Codex, "acct-disk")!;
            var reset = BaseTime.AddHours(4);

            var eval1 = new ThresholdEvaluator(new FileNotificationStateStore(tempFile));
            var first = Assert.Single(eval1.Evaluate(new[] { MakeRecord(ProviderKind.Codex, acct, 18, reset) }));
            Assert.Equal(20, first.ThresholdPct);

            // Reload from disk in a brand-new evaluator instance (simulates process restart).
            var eval2 = new ThresholdEvaluator(new FileNotificationStateStore(tempFile));
            Assert.Empty(eval2.Evaluate(new[] { MakeRecord(ProviderKind.Codex, acct, 17, reset) }));

            var second = Assert.Single(eval2.Evaluate(new[] { MakeRecord(ProviderKind.Codex, acct, 10, reset) }));
            Assert.Equal(10, second.ThresholdPct);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public void R6_SeverityColorBoundaries_MatchSpec()
    {
        Assert.Equal(QuotaSeverity.Unknown, QuotaFormatting.GetSeverity((double?)null));
        Assert.Equal(QuotaSeverity.Normal, QuotaFormatting.GetSeverity(50.1));
        Assert.Equal(QuotaSeverity.Warning, QuotaFormatting.GetSeverity(50.0));
        Assert.Equal(QuotaSeverity.Warning, QuotaFormatting.GetSeverity(20.1));
        Assert.Equal(QuotaSeverity.High, QuotaFormatting.GetSeverity(20.0));
        Assert.Equal(QuotaSeverity.High, QuotaFormatting.GetSeverity(10.1));
        Assert.Equal(QuotaSeverity.Critical, QuotaFormatting.GetSeverity(10.0));
        Assert.Equal(QuotaSeverity.Critical, QuotaFormatting.GetSeverity(0.0));
    }

    [Fact]
    public void QuotaResetDetector_FiresOnRealReset_IgnoresFirstLoadDriftAndAccountSwitch()
    {
        var detector = new QuotaResetDetector();
        var acctA = IdentityHasher.ComputeAccountKey(ProviderKind.Codex, "acct-fw-a")!;
        var acctB = IdentityHasher.ComputeAccountKey(ProviderKind.Codex, "acct-fw-b")!;
        var reset1 = BaseTime.AddHours(2);

        // 1. First load -> never fires
        var snap1 = new ProviderSnapshot
        {
            Provider = ProviderKind.Codex,
            AccountKey = acctA,
            OverallState = QuotaState.Fresh,
            Records = new[] { MakeRecord(ProviderKind.Codex, acctA, 40, reset1) }
        };
        Assert.Empty(detector.DetectResets(snap1));

        // 2. Minor clock drift (+2 min) and normal usage drop (40% -> 35%) -> never fires
        var snap2 = snap1 with { Records = new[] { MakeRecord(ProviderKind.Codex, acctA, 35, reset1.AddMinutes(2)) } };
        Assert.Empty(detector.DetectResets(snap2));

        // 3. Real cycle reset (+5h and refilled to 100%) -> fires once!
        var snap3 = snap1 with { Records = new[] { MakeRecord(ProviderKind.Codex, acctA, 100, reset1.AddHours(5)) } };
        var fired = Assert.Single(detector.DetectResets(snap3));
        Assert.Equal(100, fired.RemainingPct);

        // 4. Subsequent poll in same cycle -> does not fire again
        Assert.Empty(detector.DetectResets(snap3));

        // 5. Switch to account B with 100% and later reset -> must NOT fire on account switch!
        var snapB = new ProviderSnapshot
        {
            Provider = ProviderKind.Codex,
            AccountKey = acctB,
            OverallState = QuotaState.Fresh,
            Records = new[] { MakeRecord(ProviderKind.Codex, acctB, 100, reset1.AddHours(10)) }
        };
        Assert.Empty(detector.DetectResets(snapB));
    }

    [Fact]
    public void V2_Codex_AllTiers_ProWeeklyOnly_And_EnterpriseUnlimited()
    {
        var proAcctJson = """
        {
          "id": 2,
          "result": {
            "account": { "type": "chatgpt", "email": "pro@example.invalid", "planType": "pro", "workspaceName": null },
            "userId": "user-pro"
          }
        }
        """;
        var proLimitsJson = """
        {
          "id": 3,
          "result": {
            "rateLimits": {
              "limitId": "codex",
              "planType": "pro",
              "primary": { "usedPercent": 12, "windowDurationMins": 10080, "resetsAt": 1797987708 },
              "secondary": null
            }
          }
        }
        """;

        var proAcc = CodexParser.ParseAccountRead(proAcctJson);
        Assert.Equal("Pro", proAcc.PlanLabel);
        var proOutcome = CodexParser.ParseRateLimitsRead(proLimitsJson, proAcc, BaseTime);
        // Pro without 5h limit emits ONLY the weekly bar (no fake 5h "未知" row!).
        var onlyWeekly = Assert.Single(proOutcome.Records);
        Assert.Equal(QuotaWindowMinutes.Weekly, onlyWeekly.WindowMinutes);
        Assert.Equal(88.0, onlyWeekly.RemainingPct);

        // Enterprise unlimited credits
        var entAcc = new CodexAccountInfo(false, IdentityHasher.ComputeAccountKey(ProviderKind.Codex, "ent"), "Enterprise", "Acme Corp");
        var entLimitsJson = """
        {
          "id": 3,
          "result": {
            "rateLimits": {
              "limitId": "codex",
              "planType": "enterprise",
              "credits": { "hasCredits": true, "unlimited": true, "balance": "0" }
            }
          }
        }
        """;
        var entOutcome = CodexParser.ParseRateLimitsRead(entLimitsJson, entAcc, BaseTime);
        var unlim = Assert.Single(entOutcome.Records);
        Assert.Equal(QuotaMetricKind.Unlimited, unlim.MetricKind);
        Assert.Equal("无限", QuotaFormatting.FormatRemainingDisplay(unlim));
        Assert.Equal("Acme Corp", entOutcome.WorkspaceName);
    }

    [Fact]
    public void V2_Antigravity_FreeWeeklyOnly_DoesNotHardcodeProLabel()
    {
        var freeJson = """
        {
          "status": "SUCCESS",
          "command": {
            "name": "usage",
            "data": {
              "plan": "free",
              "groups": [
                {
                  "name": "Gemini Models",
                  "buckets": [
                    { "id": "gemini-weekly", "window": "weekly", "remaining_fraction": 0.65, "reset_time": "2026-12-25T00:00:00Z" }
                  ]
                }
              ]
            }
          }
        }
        """;
        var acct = IdentityHasher.ComputeAccountKey(ProviderKind.Antigravity, "free-user")!;
        var outcome = AntigravityParser.ParseUsageJson(freeJson, acct, BaseTime);
        Assert.Equal("Free", outcome.PlanLabel);
        var onlyWeekly = Assert.Single(outcome.Records);
        Assert.Equal(QuotaWindowMinutes.Weekly, onlyWeekly.WindowMinutes);
        Assert.Equal(65.0, onlyWeekly.RemainingPct);
    }

    [Fact]
    public void V2_ClaudeCode_AllTiers_MaxWithSubBuckets_And_UltraWithout5h()
    {
        var maxCredsJson = """
        {
          "claudeAiOauth": {
            "accessToken": "unit-test-placeholder-only",
            "subscriptionType": "max",
            "rateLimitTier": "default_claude_max_20x",
            "accountUuid": "acct-uuid-max"
          }
        }
        """;
        var maxCreds = ClaudeCodeParser.ParseCredentialsJson(maxCredsJson, BaseTime);
        Assert.Equal("Max 20x", maxCreds.PlanLabel);
        Assert.NotNull(maxCreds.AccountKey);

        var maxUsageJson = """
        {
          "five_hour": { "utilization": 33.0, "resets_at": "2026-12-19T12:00:00Z" },
          "seven_day": { "utilization": 15.0, "resets_at": "2026-12-26T00:00:00Z" },
          "seven_day_sonnet": { "utilization": 82.0, "resets_at": "2026-12-26T00:00:00Z" },
          "seven_day_opus": null,
          "extra_usage": { "is_enabled": true, "monthly_limit": 100.0, "used_credits": 25.0, "utilization": 25.0 }
        }
        """;
        var maxOutcome = ClaudeCodeParser.ParseUsageJson(maxUsageJson, maxCreds.AccountKey, maxCreds.PlanLabel, BaseTime);
        Assert.Equal(4, maxOutcome.Records.Count);
        Assert.Contains(maxOutcome.Records, r => r.EffectiveWindowKey == "5h" && r.RemainingPct == 67.0);
        Assert.Contains(maxOutcome.Records, r => r.EffectiveWindowKey == "weekly" && r.RemainingPct == 85.0);
        Assert.Contains(maxOutcome.Records, r => r.EffectiveWindowKey == "weekly_sonnet" && r.RemainingPct == 18.0 && QuotaFormatting.FormatWindowLabel(r) == "Sonnet 每周");
        Assert.Contains(maxOutcome.Records, r => r.EffectiveWindowKey == "monthly_extra" && r.RemainingPct == 75.0 && QuotaFormatting.FormatWindowLabel(r) == "额外额度");

        // Claude Ultra: five_hour is null -> emits ONLY weekly bar!
        var ultraUsageJson = """
        {
          "five_hour": null,
          "seven_day": { "utilization": 10.0, "resets_at": "2026-12-26T00:00:00Z" },
          "extra_usage": { "is_enabled": false }
        }
        """;
        var ultraOutcome = ClaudeCodeParser.ParseUsageJson(ultraUsageJson, maxCreds.AccountKey, "Ultra", BaseTime);
        var ultraOnly = Assert.Single(ultraOutcome.Records);
        Assert.Equal("weekly", ultraOnly.EffectiveWindowKey);
        Assert.Equal(90.0, ultraOnly.RemainingPct);

        // ThresholdEvaluator keeps weekly vs weekly_sonnet completely independent!
        var evaluator = new ThresholdEvaluator(new InMemoryNotificationStateStore());
        var alerts = evaluator.Evaluate(maxOutcome.Records);
        var sonnetAlert = Assert.Single(alerts);
        Assert.Equal("Sonnet 每周", sonnetAlert.WindowLabel);
        Assert.Equal(20, sonnetAlert.ThresholdPct);
    }

    private static ProviderFetchOutcome MakeSuccess(ProviderKind provider, string accountKey, double remainingPct, DateTimeOffset resetUtc) =>
        new()
        {
            Provider = provider,
            Status = ProviderFetchStatus.Success,
            AccountKey = accountKey,
            PlanLabel = provider == ProviderKind.Codex ? "Plus" : "Google AI Pro",
            Records = new[] { MakeRecord(provider, accountKey, remainingPct, resetUtc) }
        };

    private static QuotaRecord MakeRecord(ProviderKind provider, string accountKey, double remainingPct, DateTimeOffset resetUtc) =>
        new()
        {
            Provider = provider,
            AccountKey = accountKey,
            GroupKey = provider == ProviderKind.Codex ? "codex" : "gemini",
            GroupName = provider == ProviderKind.Codex ? "Codex" : "Gemini Models",
            WindowMinutes = QuotaWindowMinutes.FiveHour,
            RemainingPct = remainingPct,
            ResetAtUtc = resetUtc,
            LastSuccessUtc = BaseTime,
            State = QuotaState.Fresh
        };
}
