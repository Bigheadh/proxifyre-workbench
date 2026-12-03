using System.Windows;
using ProxiFyreWorkbench.App.Infrastructure;
using ProxiFyreWorkbench.App.ViewModels;
using ProxiFyreWorkbench.Core.Services;

namespace ProxiFyreWorkbench.App;

/// <summary>
/// 应用入口：
/// 1. 若携带 --engine-host 参数，作为后台提权守护宿主静默运行，零界面开销；
/// 2. 若携带 --capture-screenshots &lt;目录&gt; 参数，在真实 Windows 上运行界面渲染并导出浅色/深色运行截图；
/// 3. 默认交互启动时执行单实例互斥保护并打开主工作台窗口。
/// </summary>
public partial class App : Application
{
    private static Mutex? _singleInstanceMutex;

    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Contains("--engine-host", StringComparer.Ordinal))
        {
            return ElevatedEngineHostDaemon.RunAsync(args).GetAwaiter().GetResult();
        }

        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var args = e.Args;
        var captureIdx = Array.FindIndex(args, a => a.Equals("--capture-screenshots", StringComparison.OrdinalIgnoreCase));
        if (captureIdx >= 0 && captureIdx + 1 < args.Length)
        {
            var outDir = args[captureIdx + 1];
            try
            {
                var code = await ScreenshotCaptureRunner.RunCaptureAsync(outDir);
                Shutdown(code);
            }
            catch (Exception ex)
            {
                try
                {
                    System.IO.Directory.CreateDirectory(outDir);
                    System.IO.File.WriteAllText(System.IO.Path.Combine(outDir, "capture-error.txt"), ex.ToString());
                }
                catch { }
                Console.Error.WriteLine($"截图采集失败：{ex}");
                Shutdown(1);
            }
            return;
        }

        _singleInstanceMutex = new Mutex(true, @"Local\ProxiFyreWorkbench_SingleInstance_v2", out var createdNew);
        if (!createdNew)
        {
            MessageBox.Show("ProxiFyre 分流工作台已在运行中，请查看任务栏或右下角系统托盘图标。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown(0);
            return;
        }

        var vm = new MainViewModel();
        var window = new MainWindow(vm, enableTray: true);
        MainWindow = window;
        window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }
}
