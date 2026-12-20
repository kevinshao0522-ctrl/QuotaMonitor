using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace QuotaMonitor.Desktop;

/// <summary>
/// Manages Windows desktop-layer pinning, Windows 11 native rounded corners (DWM),
/// and lightweight Win32 layered opacity without WPF AllowsTransparency overhead.
/// </summary>
public sealed class DesktopWindowInterop : IDisposable
{
    private const int GWL_EXSTYLE = -20;
    private const int GWLP_HWNDPARENT = -8;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_LAYERED = 0x00080000;
    private const uint LWA_ALPHA = 0x00000002;

    private const int WM_WINDOWPOSCHANGING = 0x0046;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_NOZORDER = 0x0004;

    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWCP_ROUND = 2;

    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private static readonly IntPtr HWND_NOTOPMOST = new(-2);
    private static readonly IntPtr HWND_BOTTOM = new(1);

    private readonly Window _window;
    private HwndSource? _hwndSource;
    private IntPtr _hwnd;
    private bool _isTopmost;

    public DesktopWindowInterop(Window window)
    {
        _window = window;
    }

    public IntPtr WindowHandle => _hwnd;

    public void Attach(bool initialTopmost)
    {
        _hwnd = new WindowInteropHelper(_window).Handle;
        if (_hwnd == IntPtr.Zero)
            return;

        // Hide from Alt+Tab and taskbar via WS_EX_TOOLWINDOW.
        var exStyle = GetWindowLongPtr(_hwnd, GWL_EXSTYLE).ToInt64();
        exStyle |= WS_EX_TOOLWINDOW;
        SetWindowLongPtr(_hwnd, GWL_EXSTYLE, new IntPtr(exStyle));

        _hwndSource = HwndSource.FromHwnd(_hwnd);
        _hwndSource?.AddHook(WndProc);

        SetTopmostMode(initialTopmost);
    }

    public void SetWindowOpacity(double opacity)
    {
        if (_hwnd == IntPtr.Zero)
            return;

        var clamped = Math.Clamp(opacity, 0.35, 1.0);
        var exStyle = GetWindowLongPtr(_hwnd, GWL_EXSTYLE).ToInt64();

        if (clamped >= 0.999)
        {
            // At 100% opacity, clear WS_EX_LAYERED completely so DWM doesn't keep an extra layered backing surface.
            if ((exStyle & WS_EX_LAYERED) != 0)
            {
                SetWindowLongPtr(_hwnd, GWL_EXSTYLE, new IntPtr(exStyle & ~WS_EX_LAYERED));
            }
        }
        else
        {
            if ((exStyle & WS_EX_LAYERED) == 0)
            {
                SetWindowLongPtr(_hwnd, GWL_EXSTYLE, new IntPtr(exStyle | WS_EX_LAYERED));
            }

            var alpha = (byte)Math.Clamp((int)Math.Round(clamped * 255.0), 89, 255);
            SetLayeredWindowAttributes(_hwnd, 0, alpha, LWA_ALPHA);
        }
    }

    public void SetTopmostMode(bool topmost)
    {
        _isTopmost = topmost;
        if (_hwnd == IntPtr.Zero)
            return;

        if (topmost)
        {
            SetWindowLongPtr(_hwnd, GWLP_HWNDPARENT, IntPtr.Zero);
            _window.Topmost = true;
            SetWindowPos(_hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }
        else
        {
            _window.Topmost = false;
            SetWindowPos(_hwnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);

            var desktopHost = FindDesktopOwnerWindow();
            if (desktopHost != IntPtr.Zero)
            {
                SetWindowLongPtr(_hwnd, GWLP_HWNDPARENT, desktopHost);
            }

            SetWindowPos(_hwnd, HWND_BOTTOM, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_WINDOWPOSCHANGING && !_isTopmost)
        {
            var pos = Marshal.PtrToStructure<WINDOWPOS>(lParam);
            if ((pos.flags & SWP_NOZORDER) == 0)
            {
                pos.hwndInsertAfter = HWND_BOTTOM;
                Marshal.StructureToPtr(pos, lParam, false);
            }
        }

        return IntPtr.Zero;
    }

    private static IntPtr FindDesktopOwnerWindow()
    {
        var progman = FindWindow("Progman", null);
        if (progman != IntPtr.Zero)
        {
            var defView = FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (defView != IntPtr.Zero)
                return progman;
        }

        IntPtr foundHost = IntPtr.Zero;
        EnumWindows((topHandle, _) =>
        {
            var shellView = FindWindowEx(topHandle, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (shellView != IntPtr.Zero)
            {
                foundHost = topHandle;
                return false;
            }
            return true;
        }, IntPtr.Zero);

        return foundHost != IntPtr.Zero ? foundHost : progman;
    }

    public void Dispose()
    {
        _hwndSource?.RemoveHook(WndProc);
        _hwndSource = null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPOS
    {
        public IntPtr hwnd;
        public IntPtr hwndInsertAfter;
        public int x;
        public int y;
        public int cx;
        public int cy;
        public uint flags;
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string lpClassName, string? lpWindowName);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr hwndParent, IntPtr hwndChildAfter, string lpszClass, string? lpszWindow);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLong")]
    private static extern IntPtr GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowLong")]
    private static extern IntPtr SetWindowLong32(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    private static IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex) =>
        IntPtr.Size == 8 ? GetWindowLongPtr64(hWnd, nIndex) : GetWindowLong32(hWnd, nIndex);

    private static IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong) =>
        IntPtr.Size == 8 ? SetWindowLongPtr64(hWnd, nIndex, dwNewLong) : SetWindowLong32(hWnd, nIndex, dwNewLong);
}
