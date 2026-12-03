using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace ProxiFyreWorkbench.App.Infrastructure;

/// <summary>
/// 零第三方依赖的轻量级 Win32 系统托盘图标管理器（基于 Shell_NotifyIconW），支持最小化驻留托盘与左/右键交互。
/// </summary>
public sealed class NativeTrayIcon : IDisposable
{
    private const int WM_APP_TRAY = 0x8000 + 188;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_RBUTTONUP = 0x0205;

    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;
    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;

    private HwndSource? _hwndSource;
    private IntPtr _hIcon;
    private bool _added;
    private bool _disposed;

    public event Action? RestoreRequested;
    public event Action? ContextMenuRequested;

    public void Attach(Window ownerWindow, string tooltipText)
    {
        if (!OperatingSystem.IsWindows() || _added)
        {
            return;
        }

        try
        {
            var hwnd = new WindowInteropHelper(ownerWindow).Handle;
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            _hwndSource = HwndSource.FromHwnd(hwnd);
            _hwndSource?.AddHook(WndProc);

            var exePath = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(exePath))
            {
                _hIcon = ExtractIconW(IntPtr.Zero, exePath, 0);
            }

            if (_hIcon == IntPtr.Zero)
            {
                _hIcon = LoadIconW(IntPtr.Zero, new IntPtr(32512)); // IDI_APPLICATION
            }

            var data = new NOTIFYICONDATAW
            {
                cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
                hWnd = hwnd,
                uID = 1,
                uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
                uCallbackMessage = WM_APP_TRAY,
                hIcon = _hIcon,
                szTip = TruncateTip(tooltipText)
            };

            _added = Shell_NotifyIconW(NIM_ADD, ref data);
        }
        catch
        {
            // 无桌面会话环境（如 CI 自动化截图）安全跳过托盘创建
        }
    }

    public void UpdateTooltip(string tooltipText)
    {
        if (!_added || _hwndSource == null)
        {
            return;
        }

        try
        {
            var data = new NOTIFYICONDATAW
            {
                cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
                hWnd = _hwndSource.Handle,
                uID = 1,
                uFlags = NIF_TIP,
                szTip = TruncateTip(tooltipText)
            };
            Shell_NotifyIconW(NIM_MODIFY, ref data);
        }
        catch
        {
            // 忽略异常
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_APP_TRAY)
        {
            var mouseMsg = (int)(lParam.ToInt64() & 0xFFFF);
            if (mouseMsg is WM_LBUTTONUP or WM_LBUTTONDBLCLK)
            {
                RestoreRequested?.Invoke();
                handled = true;
            }
            else if (mouseMsg == WM_RBUTTONUP)
            {
                ContextMenuRequested?.Invoke();
                handled = true;
            }
        }

        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        if (_added && _hwndSource != null)
        {
            try
            {
                var data = new NOTIFYICONDATAW
                {
                    cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
                    hWnd = _hwndSource.Handle,
                    uID = 1
                };
                Shell_NotifyIconW(NIM_DELETE, ref data);
                _hwndSource.RemoveHook(WndProc);
            }
            catch
            {
                // 忽略清理异常
            }
            _added = false;
        }

        if (_hIcon != IntPtr.Zero)
        {
            DestroyIcon(_hIcon);
            _hIcon = IntPtr.Zero;
        }

        _disposed = true;
    }

    private static string TruncateTip(string tip)
        => tip.Length <= 120 ? tip : tip[..120];

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr ExtractIconW(IntPtr hInst, string lpszExeFileName, uint nIconIndex);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadIconW(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
