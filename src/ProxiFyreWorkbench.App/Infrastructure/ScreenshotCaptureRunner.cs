using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ProxiFyreWorkbench.App.ViewModels;
using ProxiFyreWorkbench.Core.Models;

namespace ProxiFyreWorkbench.App.Infrastructure;

/// <summary>
/// 真实 Windows WPF 运行时界面光栅化截图采集器：
/// 在真实 Windows 系统上运行编译产物并传入 --capture-screenshots &lt;目录&gt; 时，
/// 实例化真实的 MainWindow 与 MainViewModel，执行实际探测刷新后，将浅色与深色首页/设置页真实渲染输出为 PNG。
/// </summary>
public static class ScreenshotCaptureRunner
{
    public static async Task<int> RunCaptureAsync(string outputDirectory)
    {
        Directory.CreateDirectory(outputDirectory);
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;

        using var vm = new MainViewModel(startBackgroundTimers: false);
        await vm.RefreshRuntimeStateAsync(triggerEngineSyncIfNeeded: false);
        vm.RefreshEnvironmentCheck();

        var window = new MainWindow(vm, enableTray: false)
        {
            Width = 980,
            Height = 685,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -32000,
            Top = -32000,
            ShowActivated = false
        };

        // 触发真实窗口加载与视觉树构建
        window.Show();
        PumpDispatcher();

        // 1. 浅色首页
        vm.IsHomeView = true;
        vm.ApplyExplicitThemeForScreenshot(ThemePreference.Light, window);
        RenderElementToPng(window.WindowRootBorder, 980, 685, Path.Combine(outputDirectory, "home-light.png"));

        // 2. 深色首页
        vm.ApplyExplicitThemeForScreenshot(ThemePreference.Dark, window);
        RenderElementToPng(window.WindowRootBorder, 980, 685, Path.Combine(outputDirectory, "home-dark.png"));

        // 3. 浅色设置与诊断页
        vm.IsSettingsView = true;
        vm.ApplyExplicitThemeForScreenshot(ThemePreference.Light, window);
        RenderElementToPng(window.WindowRootBorder, 980, 685, Path.Combine(outputDirectory, "settings-light.png"));

        // 4. 深色设置与诊断页
        vm.ApplyExplicitThemeForScreenshot(ThemePreference.Dark, window);
        RenderElementToPng(window.WindowRootBorder, 980, 685, Path.Combine(outputDirectory, "settings-dark.png"));

        window.ExitApplicationCompletely();
        return 0;
    }

    private static void RenderElementToPng(FrameworkElement element, double logicalWidth, double logicalHeight, string filePath)
    {
        const double dpiScale = 1.5; // 144 DPI 高分屏清晰度
        const double dpi = 96.0 * dpiScale;

        PumpDispatcher();

        var size = new Size(logicalWidth, logicalHeight);
        element.Measure(size);
        element.Arrange(new Rect(size));
        element.UpdateLayout();
        PumpDispatcher();

        var pixelWidth = (int)Math.Round(logicalWidth * dpiScale);
        var pixelHeight = (int)Math.Round(logicalHeight * dpiScale);

        var rtb = new RenderTargetBitmap(pixelWidth, pixelHeight, dpi, dpi, PixelFormats.Pbgra32);

        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var vb = new VisualBrush(element)
            {
                Stretch = Stretch.None,
                AlignmentX = AlignmentX.Left,
                AlignmentY = AlignmentY.Top
            };
            dc.DrawRectangle(vb, null, new Rect(0, 0, logicalWidth, logicalHeight));
        }

        rtb.Render(dv);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = new FileStream(filePath, FileMode.Create, FileAccess.Write);
        encoder.Save(fs);
    }

    private static void PumpDispatcher()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(
            DispatcherPriority.ContextIdle,
            new DispatcherOperationCallback(_ =>
            {
                frame.Continue = false;
                return null;
            }),
            null);
        Dispatcher.PushFrame(frame);
    }
}
