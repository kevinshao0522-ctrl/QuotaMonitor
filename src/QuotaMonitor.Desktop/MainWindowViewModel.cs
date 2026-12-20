using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using QuotaMonitor.Core;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;

namespace QuotaMonitor.Desktop;

public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public sealed class QuotaRowViewModel : ObservableObject
{
    private static readonly Brush GreenBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x16, 0xA3, 0x4A)));
    private static readonly Brush YellowBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xCA, 0x8A, 0x04)));
    private static readonly Brush OrangeBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xEA, 0x58, 0x0C)));
    private static readonly Brush RedBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xDC, 0x26, 0x26)));
    private static readonly Brush UnknownBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B)));

    public string WindowLabel { get; }
    public string RemainingText { get; }
    public double ProgressValue { get; }
    public Brush BarBrush { get; }
    public QuotaMetricKind MetricKind { get; }
    public DateTimeOffset? ResetAtUtc { get; }
    public bool IsStale { get; }

    private string _countdownText;
    public string CountdownText
    {
        get => _countdownText;
        private set => SetProperty(ref _countdownText, value);
    }

    private string _resetTooltip;
    public string ResetTooltip
    {
        get => _resetTooltip;
        private set => SetProperty(ref _resetTooltip, value);
    }

    public QuotaRowViewModel(QuotaRecord record, IClock clock)
    {
        WindowLabel = QuotaFormatting.FormatWindowLabel(record);
        RemainingText = QuotaFormatting.FormatRemainingDisplay(record);
        MetricKind = record.MetricKind;
        ProgressValue = record.MetricKind == QuotaMetricKind.Unlimited
            ? 100.0
            : (record.RemainingPct.HasValue ? Math.Clamp(record.RemainingPct.Value, 0.0, 100.0) : 0.0);
        ResetAtUtc = record.ResetAtUtc;
        IsStale = record.State == QuotaState.Stale;
        _countdownText = QuotaFormatting.FormatCountdown(record.ResetAtUtc, clock.UtcNow);
        _resetTooltip = BuildHoverTooltip(record.MetricKind, record.ResetAtUtc, _countdownText, clock.LocalTimeZone);

        BarBrush = QuotaFormatting.GetSeverity(record) switch
        {
            QuotaSeverity.Normal => GreenBrush,
            QuotaSeverity.Warning => YellowBrush,
            QuotaSeverity.High => OrangeBrush,
            QuotaSeverity.Critical => RedBrush,
            _ => UnknownBrush
        };
    }

    public void RefreshCountdown(IClock clock)
    {
        CountdownText = QuotaFormatting.FormatCountdown(ResetAtUtc, clock.UtcNow);
        ResetTooltip = BuildHoverTooltip(MetricKind, ResetAtUtc, CountdownText, clock.LocalTimeZone);
    }

    private static string BuildHoverTooltip(
        QuotaMetricKind metricKind,
        DateTimeOffset? resetAtUtc,
        string countdown,
        TimeZoneInfo localTimeZone)
    {
        if (metricKind == QuotaMetricKind.Unlimited)
            return "当前套餐无固定窗口限额";

        if (!resetAtUtc.HasValue)
            return "重置时间未知";

        var exactLocal = QuotaFormatting.FormatLocalResetTooltip(resetAtUtc, localTimeZone);
        return $"重置倒计时：{countdown}\n{exactLocal}";
    }

    private static Brush Freeze(SolidColorBrush b)
    {
        b.Freeze();
        return b;
    }
}

public sealed class QuotaGroupViewModel : ObservableObject
{
    public string GroupName { get; }
    public string? GroupDescription { get; }
    public bool ShowGroupHeader { get; }
    public ObservableCollection<QuotaRowViewModel> Rows { get; }

    public QuotaGroupViewModel(string groupName, string? groupDescription, bool showGroupHeader, IEnumerable<QuotaRowViewModel> rows)
    {
        GroupName = groupName;
        GroupDescription = groupDescription;
        ShowGroupHeader = showGroupHeader;
        Rows = new ObservableCollection<QuotaRowViewModel>(rows);
    }

    public void RefreshCountdowns(IClock clock)
    {
        foreach (var row in Rows)
            row.RefreshCountdown(clock);
    }
}

public sealed class ProviderSectionViewModel : ObservableObject
{
    public ProviderKind Provider { get; }

    private string _headerTitle;
    public string HeaderTitle
    {
        get => _headerTitle;
        private set => SetProperty(ref _headerTitle, value);
    }

    private string? _headerTooltip;
    public string? HeaderTooltip
    {
        get => _headerTooltip;
        private set => SetProperty(ref _headerTooltip, value);
    }

    private string? _staleBadge;
    public string? StaleBadge
    {
        get => _staleBadge;
        private set
        {
            if (SetProperty(ref _staleBadge, value))
                OnPropertyChanged(nameof(HasStaleBadge));
        }
    }

    public bool HasStaleBadge => !string.IsNullOrWhiteSpace(StaleBadge);

    private string? _statusMessage;
    public string? StatusMessage
    {
        get => _statusMessage;
        private set
        {
            if (SetProperty(ref _statusMessage, value))
                OnPropertyChanged(nameof(ShowStatusBanner));
        }
    }

    public bool ShowStatusBanner => !string.IsNullOrWhiteSpace(StatusMessage) && Groups.Count == 0;

    private bool _isUserEnabled = true;
    public bool IsUserEnabled
    {
        get => _isUserEnabled;
        set
        {
            if (SetProperty(ref _isUserEnabled, value))
                OnPropertyChanged(nameof(IsCardVisible));
        }
    }

    private bool _isCliMissing;
    public bool IsCliMissing
    {
        get => _isCliMissing;
        private set
        {
            if (SetProperty(ref _isCliMissing, value))
                OnPropertyChanged(nameof(IsCardVisible));
        }
    }

    private bool _autoHideMissingCli = true;
    public bool AutoHideMissingCli
    {
        get => _autoHideMissingCli;
        set
        {
            if (SetProperty(ref _autoHideMissingCli, value))
                OnPropertyChanged(nameof(IsCardVisible));
        }
    }

    public bool IsCardVisible => IsUserEnabled && !(AutoHideMissingCli && IsCliMissing);

    public ObservableCollection<QuotaGroupViewModel> Groups { get; } = new();

    public ProviderSectionViewModel(ProviderKind provider)
    {
        Provider = provider;
        _headerTitle = QuotaFormatting.GetProviderDisplayName(provider);
        _statusMessage = "正在读取...";
    }

    public void ApplySnapshot(ProviderSnapshot snapshot, IClock clock)
    {
        var baseName = QuotaFormatting.GetProviderDisplayName(snapshot.Provider);
        HeaderTitle = string.IsNullOrWhiteSpace(snapshot.PlanLabel)
            ? baseName
            : $"{baseName} · {snapshot.PlanLabel}";

        HeaderTooltip = string.IsNullOrWhiteSpace(snapshot.WorkspaceName)
            ? null
            : $"工作区：{snapshot.WorkspaceName}";

        IsCliMissing = snapshot.IsCliMissing;

        if (snapshot.OverallState == QuotaState.Stale && snapshot.LastSuccessUtc.HasValue)
        {
            StaleBadge = $"已过期 · {QuotaFormatting.FormatLocalLastSuccess(snapshot.LastSuccessUtc, clock.LocalTimeZone)}";
        }
        else if (snapshot.OverallState == QuotaState.Stale)
        {
            StaleBadge = "已过期";
        }
        else
        {
            StaleBadge = null;
        }

        Groups.Clear();
        var grouped = snapshot.Records
            .GroupBy(r => r.GroupKey, StringComparer.OrdinalIgnoreCase);

        foreach (var grp in grouped)
        {
            var first = grp.First();
            var showHeader = snapshot.Provider == ProviderKind.Antigravity;
            var rows = grp.Select(r => new QuotaRowViewModel(r, clock));
            Groups.Add(new QuotaGroupViewModel(first.GroupName, first.GroupDescription, showHeader, rows));
        }

        StatusMessage = snapshot.StatusMessage;
        OnPropertyChanged(nameof(ShowStatusBanner));
    }

    public void RefreshCountdowns(IClock clock)
    {
        foreach (var g in Groups)
            g.RefreshCountdowns(clock);
    }
}

public sealed class MainWindowViewModel : ObservableObject
{
    private readonly IClock _clock;

    public ProviderSectionViewModel CodexSection { get; } = new(ProviderKind.Codex);
    public ProviderSectionViewModel AntigravitySection { get; } = new(ProviderKind.Antigravity);
    public ProviderSectionViewModel ClaudeCodeSection { get; } = new(ProviderKind.ClaudeCode);

    public IReadOnlyList<ProviderSectionViewModel> AllSections { get; }

    private bool _isTopmost;
    public bool IsTopmost
    {
        get => _isTopmost;
        set
        {
            if (SetProperty(ref _isTopmost, value))
            {
                OnPropertyChanged(nameof(TopmostButtonLabel));
                OnPropertyChanged(nameof(TopmostTooltip));
            }
        }
    }

    public string TopmostButtonLabel => IsTopmost ? "已置顶" : "置顶";
    public string TopmostTooltip => IsTopmost ? "取消置顶（当前：已置顶）" : "置顶窗口（当前：桌面常驻）";

    private double _windowOpacity = 1.0;
    public double WindowOpacity
    {
        get => _windowOpacity;
        set
        {
            var clamped = Math.Clamp(value, 0.35, 1.0);
            if (SetProperty(ref _windowOpacity, clamped))
                OnPropertyChanged(nameof(OpacityPercentText));
        }
    }

    public string OpacityPercentText => $"{(int)Math.Round(WindowOpacity * 100)}%";

    private bool _isSettingsOpen;
    public bool IsSettingsOpen
    {
        get => _isSettingsOpen;
        set
        {
            if (SetProperty(ref _isSettingsOpen, value))
                OnPropertyChanged(nameof(ShowHoverControls));
        }
    }

    private bool _isPointerOver;
    public bool IsPointerOver
    {
        get => _isPointerOver;
        set
        {
            if (SetProperty(ref _isPointerOver, value))
                OnPropertyChanged(nameof(ShowHoverControls));
        }
    }

    public bool ShowHoverControls => IsPointerOver || IsSettingsOpen;

    public bool EnableCodex
    {
        get => CodexSection.IsUserEnabled;
        set
        {
            if (CodexSection.IsUserEnabled != value)
            {
                CodexSection.IsUserEnabled = value;
                OnPropertyChanged();
            }
        }
    }

    public bool EnableAntigravity
    {
        get => AntigravitySection.IsUserEnabled;
        set
        {
            if (AntigravitySection.IsUserEnabled != value)
            {
                AntigravitySection.IsUserEnabled = value;
                OnPropertyChanged();
            }
        }
    }

    public bool EnableClaudeCode
    {
        get => ClaudeCodeSection.IsUserEnabled;
        set
        {
            if (ClaudeCodeSection.IsUserEnabled != value)
            {
                ClaudeCodeSection.IsUserEnabled = value;
                OnPropertyChanged();
            }
        }
    }

    private bool _autoHideMissingCli = true;
    public bool AutoHideMissingCli
    {
        get => _autoHideMissingCli;
        set
        {
            if (SetProperty(ref _autoHideMissingCli, value))
            {
                foreach (var s in AllSections)
                    s.AutoHideMissingCli = value;
            }
        }
    }

    public MainWindowViewModel(IClock? clock = null)
    {
        _clock = clock ?? SystemClock.Instance;
        AllSections = new[] { CodexSection, AntigravitySection, ClaudeCodeSection };
    }

    public void ApplySnapshot(ProviderSnapshot snapshot)
    {
        var section = snapshot.Provider switch
        {
            ProviderKind.Codex => CodexSection,
            ProviderKind.Antigravity => AntigravitySection,
            ProviderKind.ClaudeCode => ClaudeCodeSection,
            _ => null
        };
        section?.ApplySnapshot(snapshot, _clock);
    }

    public void RefreshCountdowns()
    {
        foreach (var s in AllSections)
            s.RefreshCountdowns(_clock);
    }
}
