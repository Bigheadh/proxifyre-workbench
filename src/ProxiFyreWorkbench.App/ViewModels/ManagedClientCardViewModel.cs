using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ProxiFyreWorkbench.App.Infrastructure;
using ProxiFyreWorkbench.Core.Models;
using ProxiFyreWorkbench.Core.Services;

namespace ProxiFyreWorkbench.App.ViewModels;

/// <summary>
/// 独立桌面客户端（Google Gemini 或 Google Antigravity）在首页与设置页共享的视图模型。
/// 最核心的两个操作是“使用代理”与“启动应用”，同时严格区分“应用正在运行”、“代理规则已启用”和“已观察到代理连接”。
/// </summary>
public sealed partial class ManagedClientCardViewModel : ObservableObject
{
    private readonly Func<ManagedClientCardViewModel, bool, Task> _onProxyToggledAsync;
    private readonly Func<ManagedClientCardViewModel, Task> _onLaunchOrBrowseAsync;
    private readonly Func<ManagedClientCardViewModel, Task> _onBrowsePathAsync;
    private readonly Action<ManagedClientCardViewModel> _onRedetectRequested;
    private readonly Func<ManagedClientCardViewModel, Task> _onExclusiveRulesChangedAsync;
    private bool _suppressToggleCallback;

    public ManagedClientKind Kind { get; }
    public string DisplayName { get; }
    public string SubtitleRole { get; }
    public ImageSource? IconDrawing { get; }

    [ObservableProperty]
    private string? executablePath;

    [ObservableProperty]
    private string pathDisplayText = "正在查找本机安装位置...";

    [ObservableProperty]
    private bool isInstalled;

    [ObservableProperty]
    private bool proxyEnabled;

    [ObservableProperty]
    private ClientProcessState processState = ClientProcessState.NotInstalled;

    [ObservableProperty]
    private ClientProxyState proxyState = ClientProxyState.Direct;

    [ObservableProperty]
    private string processBadgeText = "未定位程序";

    [ObservableProperty]
    private BadgeTone processBadgeTone = BadgeTone.Neutral;

    [ObservableProperty]
    private string proxyBadgeText = "直连模式";

    [ObservableProperty]
    private BadgeTone proxyBadgeTone = BadgeTone.Neutral;

    [ObservableProperty]
    private string nextStepGuidance = string.Empty;

    [ObservableProperty]
    private string primaryActionText = "启动应用";

    [ObservableProperty]
    private bool emphasizeLaunchButton = true;

    [ObservableProperty]
    private string subprocessNoteText = string.Empty;

    [ObservableProperty]
    private string manualSubprocessInput = string.Empty;

    [ObservableProperty]
    private string? manualSubprocessError;

    public ObservableCollection<string> EffectivePatterns { get; } = new();
    public ObservableCollection<string> ManualExclusivePaths { get; } = new();

    public ManagedClientCardViewModel(
        ManagedClientKind kind,
        string displayName,
        string subtitleRole,
        ImageSource? iconDrawing,
        ManagedClientSettings initialSettings,
        Func<ManagedClientCardViewModel, bool, Task> onProxyToggledAsync,
        Func<ManagedClientCardViewModel, Task> onLaunchOrBrowseAsync,
        Func<ManagedClientCardViewModel, Task> onBrowsePathAsync,
        Action<ManagedClientCardViewModel> onRedetectRequested,
        Func<ManagedClientCardViewModel, Task> onExclusiveRulesChangedAsync)
    {
        Kind = kind;
        DisplayName = displayName;
        SubtitleRole = subtitleRole;
        IconDrawing = iconDrawing;
        _onProxyToggledAsync = onProxyToggledAsync;
        _onLaunchOrBrowseAsync = onLaunchOrBrowseAsync;
        _onBrowsePathAsync = onBrowsePathAsync;
        _onRedetectRequested = onRedetectRequested;
        _onExclusiveRulesChangedAsync = onExclusiveRulesChangedAsync;

        _suppressToggleCallback = true;
        ProxyEnabled = initialSettings.ProxyEnabled;
        _suppressToggleCallback = false;

        foreach (var p in initialSettings.AdditionalExclusivePaths)
        {
            ManualExclusivePaths.Add(p);
        }
    }

    partial void OnProxyEnabledChanged(bool value)
    {
        if (_suppressToggleCallback)
        {
            return;
        }

        _ = _onProxyToggledAsync(this, value);
    }

    public void SetProxyEnabledSilently(bool value)
    {
        _suppressToggleCallback = true;
        ProxyEnabled = value;
        _suppressToggleCallback = false;
    }

    public void UpdateSnapshot(
        string? resolvedExePath,
        ResolvedClientRules rules,
        ClientProxyState evaluatedProxyState,
        DateTime? lastObservedLocalTime,
        int observedConnectionCount)
    {
        ExecutablePath = resolvedExePath;
        IsInstalled = !string.IsNullOrWhiteSpace(resolvedExePath);

        SyncCollection(EffectivePatterns, rules.ProxiFyrePatterns);

        if (!IsInstalled)
        {
            ProcessState = ClientProcessState.NotInstalled;
            PathDisplayText = "未自动检测到安装路径（点击手动定位 .exe）";
            ProcessBadgeText = "未找到程序";
            ProcessBadgeTone = BadgeTone.Warning;
            PrimaryActionText = "选择安装位置...";
            EmphasizeLaunchButton = true;
        }
        else
        {
            PathDisplayText = AbbreviateMiddlePath(resolvedExePath!, 48);
            var activeCount = rules.ActiveProcessIds.Count;
            if (activeCount > 0)
            {
                ProcessState = ClientProcessState.Running;
                ProcessBadgeText = activeCount > 1 ? $"正在运行 ({activeCount} 个进程)" : "正在运行";
                ProcessBadgeTone = BadgeTone.Ready;
                PrimaryActionText = "重新打开";
                EmphasizeLaunchButton = false;
            }
            else
            {
                ProcessState = ClientProcessState.Stopped;
                ProcessBadgeText = "未运行";
                ProcessBadgeTone = BadgeTone.Neutral;
                PrimaryActionText = "启动应用";
                EmphasizeLaunchButton = true;
            }
        }

        ProxyState = evaluatedProxyState;
        switch (evaluatedProxyState)
        {
            case ClientProxyState.Direct:
                ProxyBadgeText = "直连模式";
                ProxyBadgeTone = BadgeTone.Neutral;
                break;

            case ClientProxyState.ProxyUnavailable:
                ProxyBadgeText = "本地代理未就绪";
                ProxyBadgeTone = BadgeTone.Warning;
                break;

            case ClientProxyState.WaitingForEngine:
                ProxyBadgeText = IsInstalled ? "等待分流核心就绪" : "待定位安装路径";
                ProxyBadgeTone = BadgeTone.Warning;
                break;

            case ClientProxyState.RuleEnabled:
                // 严格遵守需求：如果只能确认规则启用，绝不显示“连接成功”！
                ProxyBadgeText = "代理规则已启用";
                ProxyBadgeTone = BadgeTone.RuleActive;
                break;

            case ClientProxyState.TrafficObserved:
                var timeLabel = lastObservedLocalTime.HasValue ? $" · {lastObservedLocalTime.Value:HH:mm:ss}" : string.Empty;
                ProxyBadgeText = $"已观察到代理连接{timeLabel}";
                ProxyBadgeTone = BadgeTone.Ready;
                break;
        }

        // 专属子进程覆盖说明
        if (rules.DiscoveredExclusiveChildExecutables.Count > 0)
        {
            var firstChild = Path.GetFileName(rules.DiscoveredExclusiveChildExecutables[0]);
            SubprocessNoteText = rules.DiscoveredExclusiveChildExecutables.Count == 1
                ? $"已纳入专属子进程：{firstChild}（完整路径匹配）"
                : $"已纳入 {rules.DiscoveredExclusiveChildExecutables.Count} 个专属子进程（如 {firstChild}，完整路径隔离）";
        }
        else if (!string.IsNullOrWhiteSpace(rules.DedicatedInstallRoot))
        {
            SubprocessNoteText = "按专属安装目录完整路径匹配，自动涵盖目录内专属子进程，不影响同名软件";
        }
        else if (IsInstalled)
        {
            SubprocessNoteText = "按主程序完整路径精确匹配，可在「设置与诊断」中补充专属子进程路径";
        }
        else
        {
            SubprocessNoteText = "定位客户端 .exe 后将自动生成防冲突的完整路径分流规则";
        }

        // 下一步行动指引（让用户第一眼知道下一步点哪里）
        NextStepGuidance = BuildNextStepGuidance(IsInstalled, ProcessState == ClientProcessState.Running, evaluatedProxyState, observedConnectionCount);
    }

    [RelayCommand]
    private Task PrimaryActionAsync() => _onLaunchOrBrowseAsync(this);

    [RelayCommand]
    private Task BrowseExecutableAsync() => _onBrowsePathAsync(this);

    [RelayCommand]
    private void RedetectPath() => _onRedetectRequested(this);

    [RelayCommand]
    private async Task AddExclusiveSubprocessPathAsync()
    {
        if (!AppRulePathResolver.TryValidateManualExclusivePath(ManualSubprocessInput, out var normalized, out var err))
        {
            ManualSubprocessError = err;
            return;
        }

        ManualSubprocessError = null;
        if (!ManualExclusivePaths.Any(x => x.Equals(normalized, StringComparison.OrdinalIgnoreCase)))
        {
            ManualExclusivePaths.Add(normalized);
            ManualSubprocessInput = string.Empty;
            await _onExclusiveRulesChangedAsync(this);
        }
    }

    [RelayCommand]
    private async Task RemoveExclusiveSubprocessPathAsync(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var existing = ManualExclusivePaths.FirstOrDefault(x => x.Equals(path, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            ManualExclusivePaths.Remove(existing);
            await _onExclusiveRulesChangedAsync(this);
        }
    }

    private static string BuildNextStepGuidance(bool installed, bool running, ClientProxyState proxyState, int observedCount)
    {
        if (!installed)
        {
            return "下一步：点击下方「选择安装位置...」定位本机安装的客户端可执行文件。";
        }

        return (running, proxyState) switch
        {
            (false, ClientProxyState.Direct) =>
                "下一步：开启左下角「使用代理」，再点击「启动应用」开始使用。",
            (true, ClientProxyState.Direct) =>
                "应用正在直连运行；开启「使用代理」即可在不退出客户端的情况下启用代理。",
            (_, ClientProxyState.ProxyUnavailable) =>
                "下一步：顶部本地 SOCKS5 (127.0.0.1:1080) 尚未就绪，请先启动本地隧道或连接 SSH 主机。",
            (_, ClientProxyState.WaitingForEngine) =>
                "正在同步分流核心或需要安装 NDISAPI 驱动，可前往「设置与诊断」查看驱动状态。",
            (false, ClientProxyState.RuleEnabled) =>
                "分流规则已就绪（尚未观察到连接）；点击右下角「启动应用」即可通过代理联网。",
            (true, ClientProxyState.RuleEnabled) =>
                "代理规则已启用，暂未捕获到该应用的代理流量；在客户端内发送一条对话即可验证转发。",
            (true, ClientProxyState.TrafficObserved) =>
                $"已观察到真实代理连接（累计捕获 {Math.Max(1, observedCount)} 次转发）；关闭开关可随时切回直连且不退出应用。",
            _ =>
                "规则已就绪，点击「启动应用」即可开始使用。"
        };
    }

    private static void SyncCollection(ObservableCollection<string> target, IReadOnlyList<string> source)
    {
        if (target.Count == source.Count && target.Zip(source).All(pair => pair.First == pair.Second))
        {
            return;
        }

        target.Clear();
        foreach (var item in source)
        {
            target.Add(item);
        }
    }

    private static string AbbreviateMiddlePath(string path, int maxLen)
    {
        if (path.Length <= maxLen)
        {
            return path;
        }

        var fileName = Path.GetFileName(path);
        var root = Path.GetPathRoot(path) ?? string.Empty;
        var keepPrefix = Math.Max(8, maxLen - fileName.Length - 5);
        if (keepPrefix >= path.Length)
        {
            return path;
        }

        return $"{path[..Math.Max(root.Length + 4, keepPrefix)]}...\\{fileName}";
    }
}
