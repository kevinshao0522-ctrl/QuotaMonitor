using System.Diagnostics;
using System.Text;
using QuotaMonitor.Core;

namespace QuotaMonitor.Providers;

public sealed class AntigravityProvider : IQuotaProvider
{
    private readonly string? _overrideExePath;
    private readonly IClock _clock;

    public ProviderKind Provider => ProviderKind.Antigravity;

    public AntigravityProvider(string? overrideExePath = null, IClock? clock = null)
    {
        _overrideExePath = overrideExePath;
        _clock = clock ?? SystemClock.Instance;
    }

    public async Task<ProviderFetchOutcome> FetchAsync(CancellationToken cancellationToken)
    {
        var exePath = ExecutableLocator.FindAgy(_overrideExePath);
        if (exePath == null)
        {
            return new ProviderFetchOutcome
            {
                Provider = ProviderKind.Antigravity,
                Status = ProviderFetchStatus.CliMissing,
                ErrorMessage = "未找到 agy CLI（≥v1.5.22），请按官方文档安装后重试"
            };
        }

        try
        {
            // 1. Verify current signed-in account identity (R3).
            var (loginCode, loginOut, loginErr) = await RunCliAsync(exePath, "login --status", cancellationToken).ConfigureAwait(false);
            var loginInfo = AntigravityParser.ParseLoginStatus(loginCode, loginOut, loginErr);

            if (loginInfo.IsSignedOut)
            {
                return new ProviderFetchOutcome
                {
                    Provider = ProviderKind.Antigravity,
                    Status = ProviderFetchStatus.SignedOut,
                    ErrorMessage = "Antigravity 未登录，请先在 Antigravity 客户端或 agy login 登录"
                };
            }

            if (loginInfo.IsIdentityUnknown || string.IsNullOrWhiteSpace(loginInfo.AccountKey))
            {
                return new ProviderFetchOutcome
                {
                    Provider = ProviderKind.Antigravity,
                    Status = ProviderFetchStatus.IdentityUnknown,
                    ErrorMessage = "无法区分当前 Antigravity 登录账号"
                };
            }

            // 2. Query official usage JSON.
            var (usageCode, usageOut, usageErr) = await RunCliAsync(exePath, "usage --json", cancellationToken).ConfigureAwait(false);
            if (usageCode != 0)
            {
                var errText = string.IsNullOrWhiteSpace(usageErr) ? $"agy usage 退出码 {usageCode}" : usageErr.Trim();
                if (errText.Contains("not signed in", StringComparison.OrdinalIgnoreCase) ||
                    errText.Contains("unauthorized", StringComparison.OrdinalIgnoreCase))
                {
                    return new ProviderFetchOutcome
                    {
                        Provider = ProviderKind.Antigravity,
                        Status = ProviderFetchStatus.SignedOut,
                        ErrorMessage = "Antigravity 登录态已失效，请重新登录"
                    };
                }

                return new ProviderFetchOutcome
                {
                    Provider = ProviderKind.Antigravity,
                    Status = ProviderFetchStatus.TransientError,
                    AccountKey = loginInfo.AccountKey,
                    ErrorMessage = $"Antigravity 读取失败：{errText}"
                };
            }

            return AntigravityParser.ParseUsageJson(usageOut, loginInfo.AccountKey, _clock.UtcNow);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new ProviderFetchOutcome
            {
                Provider = ProviderKind.Antigravity,
                Status = ProviderFetchStatus.TransientError,
                ErrorMessage = $"Antigravity 读取异常：{ex.Message}"
            };
        }
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunCliAsync(
        string exePath,
        string arguments,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false)
        };

        using var process = new Process { StartInfo = psi };
        if (!process.Start())
            throw new InvalidOperationException($"无法启动 {Path.GetFileName(exePath)}");

        try
        {
            var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct).ConfigureAwait(false);

            return (process.ExitCode, await stdoutTask.ConfigureAwait(false), await stderrTask.ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch
            {
            }
            throw;
        }
    }
}
