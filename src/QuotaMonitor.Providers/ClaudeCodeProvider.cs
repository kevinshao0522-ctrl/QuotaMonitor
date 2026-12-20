using System.Net;
using System.Net.Http.Headers;
using QuotaMonitor.Core;

namespace QuotaMonitor.Providers;

/// <summary>
/// Queries Claude Code subscription usage across all tiers (Pro, Max 5x/20x, Ultra, Team, Enterprise)
/// by reusing the local Claude Code OAuth session (~/.claude/.credentials.json) in memory only.
/// </summary>
public sealed class ClaudeCodeProvider : IQuotaProvider
{
    private static readonly Uri UsageEndpoint = new("https://api.anthropic.com/api/oauth/usage");
    private static readonly HttpClient SharedHttp = new() { Timeout = TimeSpan.FromSeconds(20) };

    private readonly string? _overrideCredentialsPath;
    private readonly string? _overrideCliPath;
    private readonly IClock _clock;

    public ProviderKind Provider => ProviderKind.ClaudeCode;

    public ClaudeCodeProvider(
        string? overrideCredentialsPath = null,
        string? overrideCliPath = null,
        IClock? clock = null)
    {
        _overrideCredentialsPath = overrideCredentialsPath;
        _overrideCliPath = overrideCliPath;
        _clock = clock ?? SystemClock.Instance;
    }

    public async Task<ProviderFetchOutcome> FetchAsync(CancellationToken cancellationToken)
    {
        var credsPath = ExecutableLocator.FindClaudeCredentialsPath(_overrideCredentialsPath);
        var cliPath = ExecutableLocator.FindClaude(_overrideCliPath);

        if (credsPath == null && cliPath == null)
        {
            // Check if user is running purely on ANTHROPIC_API_KEY without Claude Code subscription login.
            if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY")))
            {
                return new ProviderFetchOutcome
                {
                    Provider = ProviderKind.ClaudeCode,
                    Status = ProviderFetchStatus.SignedOut,
                    ErrorMessage = "当前为 API Key 模式（非订阅额度）"
                };
            }

            return new ProviderFetchOutcome
            {
                Provider = ProviderKind.ClaudeCode,
                Status = ProviderFetchStatus.CliMissing,
                ErrorMessage = "未找到 Claude Code CLI 或本地登录凭据，请安装并执行 claude login"
            };
        }

        if (credsPath == null)
        {
            if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY")))
            {
                return new ProviderFetchOutcome
                {
                    Provider = ProviderKind.ClaudeCode,
                    Status = ProviderFetchStatus.SignedOut,
                    ErrorMessage = "当前为 API Key 模式，请使用订阅账号执行 claude login"
                };
            }

            return new ProviderFetchOutcome
            {
                Provider = ProviderKind.ClaudeCode,
                Status = ProviderFetchStatus.SignedOut,
                ErrorMessage = "Claude Code 未登录，请在终端执行 claude login"
            };
        }

        ClaudeCredentialsInfo creds;
        try
        {
            var json = await File.ReadAllTextAsync(credsPath, cancellationToken).ConfigureAwait(false);
            creds = ClaudeCodeParser.ParseCredentialsJson(json, _clock.UtcNow);
        }
        catch (Exception ex)
        {
            return new ProviderFetchOutcome
            {
                Provider = ProviderKind.ClaudeCode,
                Status = ProviderFetchStatus.TransientError,
                ErrorMessage = $"读取 Claude 登录状态失败：{ex.Message}"
            };
        }

        if (string.IsNullOrWhiteSpace(creds.AccessToken))
        {
            return new ProviderFetchOutcome
            {
                Provider = ProviderKind.ClaudeCode,
                Status = ProviderFetchStatus.SignedOut,
                ErrorMessage = "Claude Code 未登录，请在终端执行 claude login"
            };
        }

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, UsageEndpoint);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", creds.AccessToken);
            req.Headers.Add("anthropic-beta", "oauth-2025-04-20");
            req.Headers.UserAgent.ParseAdd("claude-code/2.1.0");
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var resp = await SharedHttp.SendAsync(req, cancellationToken).ConfigureAwait(false);

            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return new ProviderFetchOutcome
                {
                    Provider = ProviderKind.ClaudeCode,
                    Status = ProviderFetchStatus.SignedOut,
                    PlanLabel = creds.PlanLabel,
                    ErrorMessage = "Claude Code 登录态已过期，请在终端重新登录"
                };
            }

            if (resp.StatusCode == HttpStatusCode.TooManyRequests)
            {
                TimeSpan? retryAfter = resp.Headers.RetryAfter?.Delta;
                return new ProviderFetchOutcome
                {
                    Provider = ProviderKind.ClaudeCode,
                    Status = ProviderFetchStatus.TransientError,
                    AccountKey = creds.AccountKey,
                    PlanLabel = creds.PlanLabel,
                    RetryAfter = retryAfter ?? TimeSpan.FromMinutes(2),
                    ErrorMessage = "Claude 接口限流，稍后自动重试"
                };
            }

            if (!resp.IsSuccessStatusCode)
            {
                return new ProviderFetchOutcome
                {
                    Provider = ProviderKind.ClaudeCode,
                    Status = ProviderFetchStatus.TransientError,
                    AccountKey = creds.AccountKey,
                    PlanLabel = creds.PlanLabel,
                    ErrorMessage = $"Claude 接口返回 HTTP {(int)resp.StatusCode}"
                };
            }

            var body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return ClaudeCodeParser.ParseUsageJson(body, creds.AccountKey, creds.PlanLabel, _clock.UtcNow);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new ProviderFetchOutcome
            {
                Provider = ProviderKind.ClaudeCode,
                Status = ProviderFetchStatus.TransientError,
                AccountKey = creds.AccountKey,
                PlanLabel = creds.PlanLabel,
                ErrorMessage = $"Claude 读取异常：{ex.Message}"
            };
        }
    }
}
