using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;
using ProxiFyreWorkbench.Core.Models;

namespace ProxiFyreWorkbench.App.Infrastructure;

/// <summary>
/// 语义状态色调枚举（通过 XAML DataTrigger 绑定 DynamicResource，确保浅色/深色实时无闪烁切换）。
/// </summary>
public enum BadgeTone
{
    Neutral,
    RuleActive,
    Ready,
    Warning,
    Danger
}

/// <summary>
/// 管理应用浅色与深色两套主题字典及 Windows 11 DWM 原生圆角与沉浸式标题栏属性。
/// </summary>
public static class ThemeManager
{
    private static readonly Uri LightThemeUri = new("pack://application:,,,/Themes/LightTheme.xaml", UriKind.Absolute);
    private static readonly Uri DarkThemeUri = new("pack://application:,,,/Themes/DarkTheme.xaml", UriKind.Absolute);

    public static bool IsDarkApplied { get; private set; }

    public static void ApplyTheme(ThemePreference preference, Window? window = null)
    {
        var useDark = preference switch
        {
            ThemePreference.Dark => true,
            ThemePreference.Light => false,
            _ => DetectWindowsSystemDarkMode()
        };

        var app = Application.Current;
        if (app != null)
        {
            var merged = app.Resources.MergedDictionaries;
            var targetUri = useDark ? DarkThemeUri : LightThemeUri;
            var newDict = new ResourceDictionary { Source = targetUri };

            var existingIndex = -1;
            for (var i = 0; i < merged.Count; i++)
            {
                var src = merged[i].Source?.OriginalString ?? string.Empty;
                if (src.Contains("LightTheme.xaml", StringComparison.OrdinalIgnoreCase)
                    || src.Contains("DarkTheme.xaml", StringComparison.OrdinalIgnoreCase))
                {
                    existingIndex = i;
                    break;
                }
            }

            if (existingIndex >= 0)
            {
                merged[existingIndex] = newDict;
            }
            else
            {
                merged.Insert(0, newDict);
            }
        }

        IsDarkApplied = useDark;

        if (window != null)
        {
            ApplyWindowDwmAttributes(window, useDark);
        }
    }

    public static void ApplyWindowDwmAttributes(Window window, bool isDark)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            // DWMWA_USE_IMMERSIVE_DARK_MODE = 20
            int darkFlag = isDark ? 1 : 0;
            DwmSetWindowAttribute(hwnd, 20, ref darkFlag, sizeof(int));

            // DWMWA_WINDOW_CORNER_PREFERENCE = 33, DWMWCP_ROUND = 2
            int roundPreference = 2;
            DwmSetWindowAttribute(hwnd, 33, ref roundPreference, sizeof(int));
        }
        catch
        {
            // Windows 10 早期版本或 Server 环境自动静默回退
        }
    }

    private static bool DetectWindowsSystemDarkMode()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int useLight)
            {
                return useLight == 0;
            }
        }
        catch
        {
            // 忽略异常
        }

        return false;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
}
