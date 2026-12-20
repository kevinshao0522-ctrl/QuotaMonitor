using System.Diagnostics;
using System.Text;
using System.Text.Json;
using QuotaMonitor.Core;

namespace QuotaMonitor.Providers;

public sealed class CodexProvider : IQuotaProvider
{
    private readonly string? _overrideExePath;
    private readonly IClock _clock;

    public ProviderKind Provider => ProviderKind.Codex;

    public CodexProvider(string? overrideExePath = null, IClock? clock = null)
    {
        _overrideExePath = overrideExePath;
        _clock = clock ?? SystemClock.Instance;
    }

    public async Task<ProviderFetchOutcome> FetchAsync(CancellationToken cancellationToken)
    {
        var exePath = ExecutableLocator.FindCodex(_overrideExePath);
        if (exePath == null)
        {
            return new ProviderFetchOutcome
            {
                Provider = ProviderKind.Codex,
                Status = ProviderFetchStatus.CliMissing,
                ErrorMessage = "未找到 codex CLI，请安装 Codex 客户端或将其加入 PATH"
            };
        }

        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            Arguments = "app-server --stdio",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false)
        };

        using var process = new Process { StartInfo = psi };
        try
        {
            if (!process.Start())
            {
                return new ProviderFetchOutcome
                {
                    Provider = ProviderKind.Codex,
                    Status = ProviderFetchStatus.TransientError,
                    ErrorMessage = "无法启动 codex app-server 进程"
                };
            }

            // 1. initialize
            await SendJsonAsync(process.StandardInput, new
            {
                jsonrpc = "2.0",
                id = 1,
                method = "initialize",
                @params = new
                {
                    clientInfo = new { name = "quota-monitor", version = "1.0.0" },
                    capabilities = new { }
                }
            }, cancellationToken).ConfigureAwait(false);

            await ReadUntilResponseIdAsync(process.StandardOutput, 1, cancellationToken).ConfigureAwait(false);

            // 2. initialized notification
            await SendJsonAsync(process.StandardInput, new
            {
                jsonrpc = "2.0",
                method = "initialized",
                @params = new { }
            }, cancellationToken).ConfigureAwait(false);

            // 3. account/read
            await SendJsonAsync(process.StandardInput, new
            {
                jsonrpc = "2.0",
                id = 2,
                method = "account/read",
                @params = new { }
            }, cancellationToken).ConfigureAwait(false);

            var accountLine = await ReadUntilResponseIdAsync(process.StandardOutput, 2, cancellationToken).ConfigureAwait(false);
            var accountInfo = CodexParser.ParseAccountRead(accountLine);
            if (accountInfo.IsSignedOut)
            {
                return new ProviderFetchOutcome
                {
                    Provider = ProviderKind.Codex,
                    Status = ProviderFetchStatus.SignedOut,
                    ErrorMessage = "Codex 未登录，请在 Codex 客户端或 CLI 登录"
                };
            }

            // 4. account/rateLimits/read
            await SendJsonAsync(process.StandardInput, new
            {
                jsonrpc = "2.0",
                id = 3,
                method = "account/rateLimits/read",
                @params = new { }
            }, cancellationToken).ConfigureAwait(false);

            var rateLimitsLine = await ReadUntilResponseIdAsync(process.StandardOutput, 3, cancellationToken).ConfigureAwait(false);
            return CodexParser.ParseRateLimitsRead(rateLimitsLine, accountInfo, _clock.UtcNow);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new ProviderFetchOutcome
            {
                Provider = ProviderKind.Codex,
                Status = ProviderFetchStatus.TransientError,
                ErrorMessage = $"Codex 读取失败：{ex.Message}"
            };
        }
        finally
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }

    private static async Task SendJsonAsync(StreamWriter stdin, object payload, CancellationToken ct)
    {
        var line = JsonSerializer.Serialize(payload);
        await stdin.WriteLineAsync(line.AsMemory(), ct).ConfigureAwait(false);
        await stdin.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task<string> ReadUntilResponseIdAsync(StreamReader stdout, int targetId, CancellationToken ct)
    {
        while (true)
        {
            var line = await stdout.ReadLineAsync(ct).ConfigureAwait(false);
            if (line == null)
                throw new IOException($"codex app-server 提前关闭，未收到请求 {targetId} 的响应");

            if (string.IsNullOrWhiteSpace(line))
                continue;

            try
            {
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.TryGetProperty("id", out var idProp) &&
                    idProp.ValueKind == JsonValueKind.Number &&
                    idProp.TryGetInt32(out var id) &&
                    id == targetId)
                {
                    return line;
                }
                // Otherwise it's an async notification or another message; continue reading.
            }
            catch (JsonException)
            {
                // Ignore non-JSON diagnostic lines if any.
            }
        }
    }
}
