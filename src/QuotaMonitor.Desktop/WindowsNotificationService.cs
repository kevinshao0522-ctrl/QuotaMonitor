using System.Runtime.InteropServices;
using System.Windows.Interop;
using QuotaMonitor.Core;

namespace QuotaMonitor.Desktop;

public enum TrayNotificationLevel
{
    Info = 1,
    Warning = 2,
    Error = 3
}

/// <summary>
/// Pure Win32 Shell_NotifyIconW tray icon, context menu, and native Windows Action Center Toast notifications.
/// Eliminates System.Windows.Forms and System.Drawing dependencies to reduce RAM and footprint.
/// </summary>
public sealed class WindowsNotificationService : INotificationSender, IDisposable
{
    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;
    private const uint NIM_SETVERSION = 0x00000004;

    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;
    private const uint NIF_INFO = 0x00000010;

    private const uint NOTIFYICON_VERSION_4 = 4;
    private const int WM_TRAYICON = 0x8000 + 101;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_CONTEXTMENU = 0x007B;

    private const uint MF_STRING = 0x00000000;
    private const uint MF_SEPARATOR = 0x00000800;
    private const uint TPM_RETURNCMD = 0x0100;
    private const uint TPM_NONOTIFY = 0x0080;

    private const uint CMD_SHOW = 1;
    private const uint CMD_TOGGLE_TOPMOST = 2;
    private const uint CMD_REFRESH = 3;
    private const uint CMD_EXIT = 4;

    private static readonly IntPtr IDI_APPLICATION = new(32512);

    private readonly IClock _clock;
    private HwndSource? _hwndSource;
    private IntPtr _hwnd;
    private bool _iconAdded;
    private uint _taskbarCreatedMsg;

    public event Action? ShowWidgetRequested;
    public event Action? ToggleTopmostRequested;
    public event Action? RefreshNowRequested;
    public event Action? ExitRequested;

    public WindowsNotificationService(IClock? clock = null)
    {
        _clock = clock ?? SystemClock.Instance;
    }

    public void Attach(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || _iconAdded)
            return;

        _hwnd = hwnd;
        _taskbarCreatedMsg = RegisterWindowMessage("TaskbarCreated");
        _hwndSource = HwndSource.FromHwnd(_hwnd);
        _hwndSource?.AddHook(WndProc);

        AddTrayIcon();
    }

    private void AddTrayIcon()
    {
        if (_hwnd == IntPtr.Zero)
            return;

        var data = CreateBaseData();
        data.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
        data.uCallbackMessage = WM_TRAYICON;
        data.hIcon = LoadIcon(IntPtr.Zero, IDI_APPLICATION);
        data.szTip = "AI 额度监视器";

        if (Shell_NotifyIcon(NIM_ADD, ref data))
        {
            _iconAdded = true;
            data.uTimeoutOrVersion = NOTIFYICON_VERSION_4;
            Shell_NotifyIcon(NIM_SETVERSION, ref data);
        }
    }

    public void Send(QuotaAlert alert)
    {
        var providerName = QuotaFormatting.GetProviderDisplayName(alert.Provider);
        var windowLabel = !string.IsNullOrWhiteSpace(alert.WindowLabel)
            ? alert.WindowLabel!
            : QuotaFormatting.FormatWindowLabel(alert.WindowMinutes);
        var pctText = $"{(int)Math.Round(Math.Clamp(alert.RemainingPct, 0.0, 100.0), MidpointRounding.AwayFromZero)}%";
        var resetText = alert.ResetAtUtc.HasValue
            ? $"预计 {TimeZoneInfo.ConvertTime(alert.ResetAtUtc.Value, _clock.LocalTimeZone):MM-dd HH:mm} 重置"
            : "重置时间未知";

        var title = $"{providerName} 额度不足（≤{alert.ThresholdPct}%）";
        var body = $"{alert.GroupName} · {windowLabel} 剩余 {pctText}\n{resetText}";
        var level = alert.ThresholdPct <= 5 ? TrayNotificationLevel.Error : TrayNotificationLevel.Warning;

        SendRaw(title, body, level);
    }

    public void SendRaw(string title, string body, TrayNotificationLevel level = TrayNotificationLevel.Info)
    {
        if (!_iconAdded || _hwnd == IntPtr.Zero)
            return;

        try
        {
            var data = CreateBaseData();
            data.uFlags = NIF_INFO;
            data.szInfoTitle = Truncate(title, 63);
            data.szInfo = Truncate(body, 255);
            data.dwInfoFlags = (uint)level;
            Shell_NotifyIcon(NIM_MODIFY, ref data);
        }
        catch
        {
            // Never crash if OS notifications are disabled or Explorer is restarting.
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_taskbarCreatedMsg != 0 && msg == (int)_taskbarCreatedMsg)
        {
            // Re-add tray icon if Explorer restarts.
            _iconAdded = false;
            AddTrayIcon();
            return IntPtr.Zero;
        }

        if (msg == WM_TRAYICON)
        {
            var evt = (int)(lParam.ToInt64() & 0xFFFF);
            if (evt == WM_LBUTTONDBLCLK)
            {
                ShowWidgetRequested?.Invoke();
                handled = true;
            }
            else if (evt == WM_RBUTTONUP || evt == WM_CONTEXTMENU)
            {
                ShowContextMenu();
                handled = true;
            }
        }

        return IntPtr.Zero;
    }

    private void ShowContextMenu()
    {
        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero)
            return;

        try
        {
            AppendMenu(menu, MF_STRING, CMD_SHOW, "显示小组件");
            AppendMenu(menu, MF_STRING, CMD_TOGGLE_TOPMOST, "切换置顶 / 桌面常驻");
            AppendMenu(menu, MF_STRING, CMD_REFRESH, "立即刷新");
            AppendMenu(menu, MF_SEPARATOR, 0, string.Empty);
            AppendMenu(menu, MF_STRING, CMD_EXIT, "退出");

            GetCursorPos(out var pt);
            SetForegroundWindow(_hwnd);
            var cmd = TrackPopupMenu(menu, TPM_RETURNCMD | TPM_NONOTIFY, pt.X, pt.Y, 0, _hwnd, IntPtr.Zero);

            switch (cmd)
            {
                case CMD_SHOW:
                    ShowWidgetRequested?.Invoke();
                    break;
                case CMD_TOGGLE_TOPMOST:
                    ToggleTopmostRequested?.Invoke();
                    break;
                case CMD_REFRESH:
                    RefreshNowRequested?.Invoke();
                    break;
                case CMD_EXIT:
                    ExitRequested?.Invoke();
                    break;
            }
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    private NOTIFYICONDATA CreateBaseData() => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
        hWnd = _hwnd,
        uID = 1,
        szTip = string.Empty,
        szInfo = string.Empty,
        szInfoTitle = string.Empty
    };

    private static string Truncate(string text, int maxLen) =>
        text.Length <= maxLen ? text : text[..maxLen];

    public void Dispose()
    {
        _hwndSource?.RemoveHook(WndProc);
        _hwndSource = null;

        if (_iconAdded && _hwnd != IntPtr.Zero)
        {
            try
            {
                var data = CreateBaseData();
                Shell_NotifyIcon(NIM_DELETE, ref data);
            }
            catch
            {
            }
            _iconAdded = false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(uint dwMessage, ref NOTIFYICONDATA lpData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string lpString);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadIcon(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenu(IntPtr hMenu, uint uFlags, uint uIDNewItem, string lpNewItem);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenu(IntPtr hMenu, uint uFlags, int x, int y, int nReserved, IntPtr hWnd, IntPtr prcRect);
}
