using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ProxiFyreWorkbench.App.Infrastructure;
using ProxiFyreWorkbench.Core.Models;

namespace ProxiFyreWorkbench.App.ViewModels;

/// <summary>
/// 专用 Google Chrome 独立代理浏览器区域的定制视图模型（不硬套客户端开关模板，核心操作是“打开专用浏览器”）。
/// </summary>
public sealed partial class DedicatedChromeViewModel : ObservableObject
{
    private readonly Func<Task> _onOpenDedicatedWindowAsync;
    private readonly Action _onOpenProfileDirectory;
    private readonly Func<Task> _onBrowseChromeExeAsync;
    private readonly Action _onCopyCommandLine;

    public ImageSource? IconDrawing { get; }

    [ObservableProperty]
    private string? chromeExecutablePath;

    [ObservableProperty]
    private bool isChromeInstalled;

    [ObservableProperty]
    private string profileDirectory = string.Empty;

    [ObservableProperty]
    private string defaultTargetUrl = "http://127.0.0.1:18318/";

    [ObservableProperty]
    private string commandLinePreview = string.Empty;

    [ObservableProperty]
    private DedicatedChromeState state = DedicatedChromeState.Closed;

    [ObservableProperty]
    private string statusBadgeText = "专用窗口未打开";

    [ObservableProperty]
    private BadgeTone statusBadgeTone = BadgeTone.Neutral;

    [ObservableProperty]
    private string officeIsolationBadgeText = "办公 Chrome 直连不受影响";

    [ObservableProperty]
    private BadgeTone officeIsolationBadgeTone = BadgeTone.Neutral;

    [ObservableProperty]
    private string guidanceText = string.Empty;

    [ObservableProperty]
    private string primaryButtonText = "打开专用浏览器";

    public DedicatedChromeViewModel(
        ImageSource? iconDrawing,
        Func<Task> onOpenDedicatedWindowAsync,
        Action onOpenProfileDirectory,
        Func<Task> onBrowseChromeExeAsync,
        Action onCopyCommandLine)
    {
        IconDrawing = iconDrawing;
        _onOpenDedicatedWindowAsync = onOpenDedicatedWindowAsync;
        _onOpenProfileDirectory = onOpenProfileDirectory;
        _onBrowseChromeExeAsync = onBrowseChromeExeAsync;
        _onCopyCommandLine = onCopyCommandLine;
    }

    public void UpdateSnapshot(
        string? resolvedChromeExe,
        string resolvedProfileDir,
        string targetUrl,
        string generatedCmdLine,
        DedicatedChromeState evaluatedState,
        bool isOfficeChromeCurrentlyRunning)
    {
        ChromeExecutablePath = resolvedChromeExe;
        IsChromeInstalled = !string.IsNullOrWhiteSpace(resolvedChromeExe);
        ProfileDirectory = resolvedProfileDir;
        DefaultTargetUrl = targetUrl;
        CommandLinePreview = generatedCmdLine;
        State = evaluatedState;

        if (isOfficeChromeCurrentlyRunning)
        {
            OfficeIsolationBadgeText = "日常办公 Chrome 正在独立运行（互不干扰）";
            OfficeIsolationBadgeTone = BadgeTone.Ready;
        }
        else
        {
            OfficeIsolationBadgeText = "不添加 chrome.exe 全局规则 · 办公内网直连";
            OfficeIsolationBadgeTone = BadgeTone.Neutral;
        }

        switch (evaluatedState)
        {
            case DedicatedChromeState.ChromeNotFound:
                StatusBadgeText = "未检测到 Chrome";
                StatusBadgeTone = BadgeTone.Warning;
                PrimaryButtonText = "选择 Chrome 路径...";
                GuidanceText = "未在默认位置找到 Google Chrome，请点击右侧按钮定位 chrome.exe。";
                break;

            case DedicatedChromeState.Closed:
                StatusBadgeText = "专用窗口未打开";
                StatusBadgeTone = BadgeTone.Neutral;
                PrimaryButtonText = "打开专用浏览器";
                GuidanceText = $"使用独立目录 ChromeProxyProfile 与 <-loopback> 回环穿透，默认打开 {targetUrl}。";
                break;

            case DedicatedChromeState.RunningProxyUnavailable:
                StatusBadgeText = "窗口已开 · 本地代理未就绪";
                StatusBadgeTone = BadgeTone.Warning;
                PrimaryButtonText = "新开专用窗口";
                GuidanceText = "专用浏览器已启动，但本地 SOCKS5 代理未就绪，账号管理页暂时无法连通远端回环。";
                break;

            case DedicatedChromeState.RunningArgumentsInjected:
                StatusBadgeText = "专用窗口运行中（代理参数已生效）";
                StatusBadgeTone = BadgeTone.RuleActive;
                PrimaryButtonText = "再开专用窗口";
                GuidanceText = "独立配置窗口正在运行；关闭此专用窗口绝不会断开 Gemini 或 Antigravity 正在使用的隧道。";
                break;

            case DedicatedChromeState.RunningTrafficObserved:
                StatusBadgeText = "已观察到代理连接";
                StatusBadgeTone = BadgeTone.Ready;
                PrimaryButtonText = "再开专用窗口";
                GuidanceText = $"已检测到专用 Chrome 经本地 SOCKS5 转发流量（含 <-loopback> 远端回环访问）；关闭窗口不影响其他客户端。";
                break;
        }
    }

    [RelayCommand]
    private Task OpenDedicatedBrowserAsync() => _onOpenDedicatedWindowAsync();

    [RelayCommand]
    private void OpenProfileFolder() => _onOpenProfileDirectory();

    [RelayCommand]
    private Task BrowseChromePathAsync() => _onBrowseChromeExeAsync();

    [RelayCommand]
    private void CopyCommandLine() => _onCopyCommandLine();
}
