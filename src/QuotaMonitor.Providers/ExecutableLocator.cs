namespace QuotaMonitor.Providers;

public static class ExecutableLocator
{
    public static string? FindCodex(string? overridePath = null)
    {
        if (!string.IsNullOrWhiteSpace(overridePath) && File.Exists(overridePath))
            return overridePath;

        var fromPath = FindOnPath("codex.exe", "codex.cmd", "codex");
        if (fromPath != null)
            return fromPath;

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

        var candidates = new[]
        {
            Path.Combine(userProfile, ".codex", ".sandbox-bin", "codex.exe"),
            Path.Combine(userProfile, ".codex", "plugins", ".plugin-appserver", "codex.exe"),
            Path.Combine(appData, "npm", "codex.cmd")
        };

        return candidates.FirstOrDefault(File.Exists);
    }

    public static string? FindAgy(string? overridePath = null)
    {
        if (!string.IsNullOrWhiteSpace(overridePath) && File.Exists(overridePath))
            return overridePath;

        var fromPath = FindOnPath("agy.exe", "agy.cmd", "agy");
        if (fromPath != null)
            return fromPath;

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var candidates = new[]
        {
            Path.Combine(localAppData, "agy", "bin", "agy.exe"),
            Path.Combine(localAppData, "Programs", "Antigravity", "bin", "agy.exe")
        };

        return candidates.FirstOrDefault(File.Exists);
    }

    public static string? FindClaude(string? overridePath = null)
    {
        if (!string.IsNullOrWhiteSpace(overridePath) && File.Exists(overridePath))
            return overridePath;

        var fromPath = FindOnPath("claude.exe", "claude.cmd", "claude");
        if (fromPath != null)
            return fromPath;

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        var candidates = new[]
        {
            Path.Combine(userProfile, ".claude", "local", "claude.exe"),
            Path.Combine(userProfile, ".local", "bin", "claude.exe"),
            Path.Combine(appData, "npm", "claude.cmd"),
            Path.Combine(localAppData, "Programs", "claude-code", "claude.exe")
        };

        return candidates.FirstOrDefault(File.Exists);
    }

    public static string? FindClaudeCredentialsPath(string? overridePath = null)
    {
        if (!string.IsNullOrWhiteSpace(overridePath) && File.Exists(overridePath))
            return overridePath;

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var defaultPath = Path.Combine(userProfile, ".claude", ".credentials.json");
        return File.Exists(defaultPath) ? defaultPath : null;
    }

    private static string? FindOnPath(params string[] fileNames)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
            return null;

        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = dir.Trim().Trim('"');
            if (string.IsNullOrWhiteSpace(trimmed))
                continue;

            foreach (var name in fileNames)
            {
                try
                {
                    var full = Path.Combine(trimmed, name);
                    if (File.Exists(full))
                        return full;
                }
                catch
                {
                }
            }
        }

        return null;
    }
}
