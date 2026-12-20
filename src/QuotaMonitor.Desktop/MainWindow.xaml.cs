using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using QuotaMonitor.Core;
using QuotaMonitor.Providers;

namespace QuotaMonitor.Desktop;

public partial class MainWindow : Window
{
    private readonly MainWindowViewModel _viewModel;
    private readonly WidgetSettings _settings;
    private readonly DesktopWindowInterop _desktopInterop;
    private readonly WindowsNotificationService _notificationService;
    private readonly FireworksOverlay _fireworksOverlay;
    private readonly RefreshService _refreshService;
    private readonly DispatcherTimer _clockTimer;
    private bool _isShuttingDown;

    public MainWindow()
    {
        InitializeComponent();

        _settings = SettingsStore.Load();
        _viewModel = new MainWindowViewModel(SystemClock.Instance)
        {
            WindowOpacity = _settings.Opacity,
            IsTopmost = _settings.IsTopmost,
            EnableCodex = _settings.EnableCodex,
            EnableAntigravity = _settings.EnableAntigravity,
            EnableClaudeCode = _settings.EnableClaudeCode,
            AutoHideMissingCli = _settings.AutoHideMissingCli
        };
        DataContext = _viewModel;

        var (left, top) = SettingsStore.EnsureOnVisibleScreen(_settings.Left, _settings.Top, Width, 360);
        Left = left;
        Top = top;

        _desktopInterop = new DesktopWindowInterop(this);
        _fireworksOverlay = new FireworksOverlay(FireworksCanvas);

        _notificationService = new WindowsNotificationService(SystemClock.Instance);
        _notificationService.ShowWidgetRequested += () => Dispatcher.Invoke(RestoreWidgetToScreen);
        _notificationService.ToggleTopmostRequested += () => Dispatcher.Invoke(ToggleTopmost);
        _notificationService.RefreshNowRequested += () => _ = _refreshService!.RefreshAllNowAsync();
        _notificationService.ExitRequested += () => Dispatcher.Invoke(ShutdownApp);

        var dedupeStore = new FileNotificationStateStore(SettingsStore.NotificationStateFilePath);
        var evaluator = new ThresholdEvaluator(dedupeStore);

        var providers = new IQuotaProvider[]
        {
            new CodexProvider(),
            new AntigravityProvider(),
            new ClaudeCodeProvider()
        };

        _refreshService = new RefreshService(
            providers,
            evaluator,
            _notificationService,
            SystemClock.Instance,
            refreshInterval: TimeSpan.FromSeconds(60),
            requestTimeout: TimeSpan.FromSeconds(30));

        SyncProviderEnabledState();

        _refreshService.SnapshotUpdated += snapshot =>
        {
            Dispatcher.BeginInvoke(() => _viewModel.ApplySnapshot(snapshot));
        };

        _refreshService.QuotasReset += _ =>
        {
            Dispatcher.BeginInvoke(() => _fireworksOverlay.LaunchCelebration());
        };

        _clockTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(15)
        };
        _clockTimer.Tick += (_, _) =>
        {
            _refreshService.TickLocalClock();
            _viewModel.RefreshCountdowns();
        };

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        Closing += OnClosing;
        LocationChanged += OnLocationChanged;
        MouseEnter += (_, _) => _viewModel.IsPointerOver = true;
        MouseLeave += (_, _) => _viewModel.IsPointerOver = false;

        SystemEvents.PowerModeChanged += OnPowerModeChanged;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _desktopInterop.Attach(_viewModel.IsTopmost);
        _notificationService.Attach(_desktopInterop.WindowHandle);
        UpdateTopmostButtonStyle();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _clockTimer.Start();
        _refreshService.Start();
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
        {
            _ = _refreshService.RefreshAllNowAsync();
        }
    }

    private void Window_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed)
            return;

        // Let interactive controls (buttons, sliders, scrollbars) handle their own clicks.
        if (IsInteractiveControl(e.OriginalSource as DependencyObject))
            return;

        try
        {
            DragMove();
            SaveSettings();
            e.Handled = true;
        }
        catch
        {
        }
    }

    private static bool IsInteractiveControl(DependencyObject? source)
    {
        var current = source;
        while (current != null)
        {
            if (current is System.Windows.Controls.Primitives.ButtonBase
                or System.Windows.Controls.Slider
                or System.Windows.Controls.Primitives.Thumb
                or System.Windows.Controls.Primitives.ScrollBar)
            {
                return true;
            }

            current = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return false;
    }

    private void OnLocationChanged(object? sender, EventArgs e)
    {
        if (IsLoaded && !_isShuttingDown)
        {
            _settings.Left = Left;
            _settings.Top = Top;
        }
    }

    private void TopmostButton_Click(object sender, RoutedEventArgs e) => ToggleTopmost();

    private void ToggleTopmost()
    {
        _viewModel.IsTopmost = !_viewModel.IsTopmost;
        _desktopInterop.SetTopmostMode(_viewModel.IsTopmost);
        UpdateTopmostButtonStyle();
        SaveSettings();
    }

    private void UpdateTopmostButtonStyle()
    {
        if (_viewModel.IsTopmost)
        {
            TopmostButton.Background = new SolidColorBrush(Color.FromRgb(0x02, 0x84, 0xC7));
            TopmostButton.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0xFF, 0xFF));
        }
        else
        {
            TopmostButton.Background = new SolidColorBrush(Color.FromRgb(0xE2, 0xE8, 0xF0));
            TopmostButton.Foreground = new SolidColorBrush(Color.FromRgb(0x1E, 0x29, 0x3B));
        }
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.IsSettingsOpen = !_viewModel.IsSettingsOpen;
    }

    private void OpacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (IsLoaded)
        {
            SaveSettings();
        }
    }

    private void ProviderToggle_Click(object sender, RoutedEventArgs e)
    {
        SyncProviderEnabledState();
        SaveSettings();
    }

    private void SyncProviderEnabledState()
    {
        _refreshService.SetProviderEnabled(ProviderKind.Codex, _viewModel.EnableCodex);
        _refreshService.SetProviderEnabled(ProviderKind.Antigravity, _viewModel.EnableAntigravity);
        _refreshService.SetProviderEnabled(ProviderKind.ClaudeCode, _viewModel.EnableClaudeCode);
    }

    private void RefreshNowButton_Click(object sender, RoutedEventArgs e)
    {
        _ = _refreshService.RefreshAllNowAsync();
    }

    private void TestFireworksButton_Click(object sender, RoutedEventArgs e)
    {
        _fireworksOverlay.LaunchCelebration();
    }

    private void TestNotifyButton_Click(object sender, RoutedEventArgs e)
    {
        _notificationService.SendRaw(
            "AI 额度监视器 · 通知测试",
            "Windows 原生系统通知正常。额度降至 20% / 10% / 5% 时将自动提醒。",
            TrayNotificationLevel.Info);
    }

    private void ExitButton_Click(object sender, RoutedEventArgs e) => ShutdownApp();

    private void RestoreWidgetToScreen()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        var (left, top) = SettingsStore.EnsureOnVisibleScreen(Left, Top, ActualWidth > 0 ? ActualWidth : Width, ActualHeight > 0 ? ActualHeight : 360);
        Left = left;
        Top = top;
    }

    private void SaveSettings()
    {
        _settings.Left = Left;
        _settings.Top = Top;
        _settings.Opacity = _viewModel.WindowOpacity;
        _settings.IsTopmost = _viewModel.IsTopmost;
        _settings.EnableCodex = _viewModel.EnableCodex;
        _settings.EnableAntigravity = _viewModel.EnableAntigravity;
        _settings.EnableClaudeCode = _viewModel.EnableClaudeCode;
        _settings.AutoHideMissingCli = _viewModel.AutoHideMissingCli;
        SettingsStore.Save(_settings);
    }

    private void ShutdownApp()
    {
        _isShuttingDown = true;
        Close();
    }

    private async void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        SaveSettings();
        _clockTimer.Stop();
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _fireworksOverlay.Dispose();
        _desktopInterop.Dispose();
        _notificationService.Dispose();
        await _refreshService.DisposeAsync();
        Application.Current.Shutdown();
    }
}
