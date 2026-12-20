using System.IO;
using System.Text.Json;
using System.Windows;

namespace QuotaMonitor.Desktop;

public sealed class WidgetSettings
{
    public double? Left { get; set; }
    public double? Top { get; set; }
    public double Opacity { get; set; } = 1.0;
    public bool IsTopmost { get; set; } = false;
    public bool EnableCodex { get; set; } = true;
    public bool EnableAntigravity { get; set; } = true;
    public bool EnableClaudeCode { get; set; } = true;
    public bool AutoHideMissingCli { get; set; } = true;
}

public static class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string AppDataDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "QuotaMonitor");

    public static string SettingsFilePath => Path.Combine(AppDataDirectory, "settings.json");
    public static string NotificationStateFilePath => Path.Combine(AppDataDirectory, "notification-state.json");

    public static WidgetSettings Load()
    {
        try
        {
            if (File.Exists(SettingsFilePath))
            {
                var json = File.ReadAllText(SettingsFilePath);
                var settings = JsonSerializer.Deserialize<WidgetSettings>(json, JsonOptions);
                if (settings != null)
                {
                    settings.Opacity = Math.Clamp(settings.Opacity, 0.35, 1.0);
                    return settings;
                }
            }
        }
        catch
        {
            // Fallback to defaults.
        }

        return new WidgetSettings();
    }

    public static void Save(WidgetSettings settings)
    {
        try
        {
            Directory.CreateDirectory(AppDataDirectory);
            var tmp = SettingsFilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(settings, JsonOptions));
            File.Move(tmp, SettingsFilePath, overwrite: true);
        }
        catch
        {
            // Ignore persistence failures.
        }
    }

    /// <summary>
    /// Ensures the saved window coordinates lie inside the active virtual desktop bounds,
    /// preventing the widget from being stranded on a disconnected monitor.
    /// </summary>
    public static (double Left, double Top) EnsureOnVisibleScreen(double? savedLeft, double? savedTop, double width, double height)
    {
        var workArea = SystemParameters.WorkArea;
        if (!savedLeft.HasValue || !savedTop.HasValue ||
            double.IsNaN(savedLeft.Value) || double.IsNaN(savedTop.Value))
        {
            return (Math.Max(workArea.Left + 16, workArea.Right - width - 24), workArea.Top + 24);
        }

        var left = savedLeft.Value;
        var top = savedTop.Value;

        var virtualLeft = SystemParameters.VirtualScreenLeft;
        var virtualTop = SystemParameters.VirtualScreenTop;
        var virtualRight = virtualLeft + SystemParameters.VirtualScreenWidth;
        var virtualBottom = virtualTop + SystemParameters.VirtualScreenHeight;

        var visibleOnVirtual =
            left + 60 > virtualLeft &&
            left < virtualRight - 40 &&
            top + 40 > virtualTop &&
            top < virtualBottom - 40;

        if (!visibleOnVirtual)
        {
            return (Math.Max(workArea.Left + 16, workArea.Right - width - 24), workArea.Top + 24);
        }

        return (left, top);
    }
}
