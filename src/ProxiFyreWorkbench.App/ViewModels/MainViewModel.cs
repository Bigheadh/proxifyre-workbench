using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using ProxiFyreWorkbench.App.Infrastructure;
using ProxiFyreWorkbench.Core.Interop;
using ProxiFyreWorkbench.Core.Models;
using ProxiFyreWorkbench.Core.Services;

namespace ProxiFyreWorkbench.App.ViewModels;

/// <summary>
/// 工作台主视图模型：统一协调共享 SOCKS5 探测、可选 SSH 隧道、ProxiFyre 引擎同步、
/// Gemini / Antigravity 按进程分流、专用 Chrome 独立配置窗口及诊断自检。
/// </summary>
public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private const int MaxLogEntries = 600;

    private readonly WorkbenchSettingsStore _settingsStore;
    private readonly WorkbenchSettings _settings;
    private readonly AppPathLocator _pathLocator = new();
    private readonly AppRulePathResolver _ruleResolver = new();
    private readonly DedicatedChromeService _chromeService = new();
    private readonly ProxiFyreConfigBuilder _configBuilder = new();
    private readonly Socks5HealthProbe _socksProbe = new();
    private readonly SshConfigReader _sshConfigReader = new();
    private readonly TunnelLifecycleCoordinator _tunnelCoordinator = new();
    private readonly ConnectionObservationTracker _observationTracker = new();
    private readonly EnvironmentAndIsolationService _envService = new();
    private readonly WindowsProcessInspector _processInspector = new();
    private readonly INetworkTableProvider _networkTableProvider = new WindowsNetworkTableProvider();
    private readonly IProxiFyreEngineRunner _engineRunner;
    private readonly SemaphoreSlim _engineSyncLock = new(1, 1);
    private readonly ConcurrentQueue<DiagnosticLogEntry> _pendingLogs = new();
    private readonly List<DiagnosticLogEntry> _allLogs = new();
    private readonly DispatcherTimer _refreshTimer;
    private readonly DispatcherTimer _logFlushTimer;

    private IReadOnlyList<string> _latestGeminiPatterns = Array.Empty<string>();
    private IReadOnlyList<string> _latestAntigravityPatterns = Array.Empty<string>();
    private IReadOnlySet<int> _latestGeminiPids = new HashSet<int>();
    private IReadOnlySet<int> _latestAntigravityPids = new HashSet<int>();
    private IReadOnlyList<TcpConnectionRecord> _latestTcpTable = Array.Empty<TcpConnectionRecord>();
    private IReadOnlyList<UdpEndpointRecord> _latestUdpTable = Array.Empty<UdpEndpointRecord>();
    private Socks5EndpointStatus _latestSocksStatus = Socks5EndpointStatus.Checking;
    private bool _wasDedicatedChromeRunning;
    private bool _refreshBusy;
    private bool _disposed;

    public ManagedClientCardViewModel GeminiCard { get; }
    public ManagedClientCardViewModel AntigravityCard { get; }
    public DedicatedChromeViewModel ChromeCard { get; }

    public ObservableCollection<SshHostEntry> SshHosts { get; } = new();
    public ObservableCollection<DependencyStatusItem> DependencyItems { get; } = new();
    public ObservableCollection<DiagnosticLogEntry> FilteredLogs { get; } = new();

    // 视图导航状态
    [ObservableProperty]
    private bool isHomeView = true;

    [ObservableProperty]
    private bool isSettingsView;

    [ObservableProperty]
    private bool hasEnvironmentAttention;

    // 主题状态
    [ObservableProperty]
    private bool isDarkTheme;

    [ObservableProperty]
    private string themeButtonText = "深色外观";

    // 顶部共享代理状态栏
    [ObservableProperty]
    private string sharedProxyHeadline = "正在检测本地共享 SOCKS5 代理...";

    [ObservableProperty]
    private string sharedProxyEndpointLabel = "127.0.0.1:1080";

    [ObservableProperty]
    private string sharedProxySubtext = "三个入口共用此本地 SOCKS5 通道";

    [ObservableProperty]
    private BadgeTone sharedProxyTone = BadgeTone.Neutral;

    [ObservableProperty]
    private string tunnelOwnershipBadgeText = "检测中";

    [ObservableProperty]
    private bool showHomeSshQuickBar;

    [ObservableProperty]
    private bool isPanelTunnelActive;

    [ObservableProperty]
    private SshHostEntry? selectedSshHost;

    [ObservableProperty]
    private string engineBadgeText = "分流核心：按需待命";

    [ObservableProperty]
    private BadgeTone engineBadgeTone = BadgeTone.Neutral;

    // 底部操作反馈栏
    [ObservableProperty]
    private string statusFooterMessage = "未修改系统 WinINET / PAC 代理，日常办公 Chrome 与 Edge 联网方式保持原样。";

    // 设置与诊断页输入项
    [ObservableProperty]
    private string socks5HostInput = "127.0.0.1";

    [ObservableProperty]
    private string socks5PortInput = "1080";

    [ObservableProperty]
    private string socks5UsernameInput = string.Empty;

    [ObservableProperty]
    private string socks5PasswordInput = string.Empty;

    [ObservableProperty]
    private bool bypassLanInput = true;

    [ObservableProperty]
    private bool enableTcpInput = true;

    [ObservableProperty]
    private bool enableUdpInput = true;

    [ObservableProperty]
    private bool useLimitedNonAdminMode;

    [ObservableProperty]
    private string dedicatedChromeUrlInput = "http://127.0.0.1:18318/";

    [ObservableProperty]
    private string proxiFyreExePathDisplay = string.Empty;

    [ObservableProperty]
    private bool isInstallingDependencies;

    [ObservableProperty]
    private double dependencyInstallProgress;

    [ObservableProperty]
    private string isolationSummaryText = string.Empty;

    [ObservableProperty]
    private string isolationWinInetDetail = string.Empty;

    [ObservableProperty]
    private int selectedLogFilterIndex;

    public MainViewModel(WorkbenchSettingsStore? settingsStore = null, IProxiFyreEngineRunner? engineRunner = null, bool startBackgroundTimers = true)
    {
        _settingsStore = settingsStore ?? new WorkbenchSettingsStore();
        _settings = _settingsStore.Load();
        _engineRunner = engineRunner ?? new AdaptiveProxiFyreRunner();

        // 从持久化配置恢复编辑框初值
        Socks5HostInput = _settings.Socks5Host;
        Socks5PortInput = _settings.Socks5Port.ToString();
        Socks5UsernameInput = _settings.Socks5Username ?? string.Empty;
        Socks5PasswordInput = _settings.Socks5Password ?? string.Empty;
        BypassLanInput = _settings.BypassLan;
        EnableTcpInput = _settings.EnableTcp;
        EnableUdpInput = _settings.EnableUdp;
        UseLimitedNonAdminMode = _settings.EngineMode == EngineExecutionMode.LimitedNonAdmin;
        DedicatedChromeUrlInput = _settings.DedicatedChrome.DefaultUrl;
        SharedProxyEndpointLabel = _settings.Socks5Endpoint;

        ThemeManager.ApplyTheme(_settings.Theme);
        SyncThemeProperties();

        var geminiIcon = TryGetResourceImage("GeminiAppIconDrawing");
        var antigravityIcon = TryGetResourceImage("AntigravityAppIconDrawing");
        var chromeIcon = TryGetResourceImage("DedicatedChromeAppIconDrawing");

        GeminiCard = new ManagedClientCardViewModel(
            ManagedClientKind.Gemini,
            "Google Gemini",
            "独立桌面客户端 · 按进程透明代理",
            geminiIcon,
            _settings.Gemini,
            OnClientProxyToggledAsync,
            OnClientLaunchOrBrowseAsync,
            OnBrowseClientExecutableAsync,
            OnRedetectClientPath,
            OnClientExclusiveRulesChangedAsync);

        AntigravityCard = new ManagedClientCardViewModel(
            ManagedClientKind.Antigravity,
            "Google Antigravity",
            "独立桌面客户端 · 含专属语言服务子进程",
            antigravityIcon,
            _settings.Antigravity,
            OnClientProxyToggledAsync,
            OnClientLaunchOrBrowseAsync,
            OnBrowseClientExecutableAsync,
            OnRedetectClientPath,
            OnClientExclusiveRulesChangedAsync);

        ChromeCard = new DedicatedChromeViewModel(
            chromeIcon,
            OpenDedicatedChromeWindowAsync,
            OpenDedicatedChromeProfileFolder,
            BrowseChromeExecutableAsync,
            CopyDedicatedChromeArguments);

        _engineRunner.EngineLogReceived += OnEngineLogReceived;
        _engineRunner.EngineStateChanged += OnEngineStateChanged;
        _tunnelCoordinator.TunnelLogReceived += msg => EnqueueLog(LogSourceKind.SshTunnel, "INFO", msg);

        LoadUserSshHosts();
        RefreshEnvironmentCheck();

        _logFlushTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(150)
        };
        _logFlushTimer.Tick += (_, _) => FlushPendingLogs();

        _refreshTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(2.2)
        };
        _refreshTimer.Tick += async (_, _) => await RefreshRuntimeStateAsync();

        if (startBackgroundTimers)
        {
            _logFlushTimer.Start();
            _refreshTimer.Start();
            _ = RefreshRuntimeStateAsync(triggerEngineSyncIfNeeded: true);
        }
    }

    partial void OnIsHomeViewChanged(bool value)
    {
        if (value && IsSettingsView)
        {
            IsSettingsView = false;
        }
    }

    partial void OnIsSettingsViewChanged(bool value)
    {
        if (value)
        {
            if (IsHomeView)
            {
                IsHomeView = false;
            }
            RefreshEnvironmentCheck();
        }
    }

    partial void OnSelectedSshHostChanged(SshHostEntry? value)
    {
        if (value != null && _settings.SelectedSshHostAlias != value.Alias)
        {
            _settings.SelectedSshHostAlias = value.Alias;
            _settingsStore.Save(_settings);
        }
    }

    partial void OnSelectedLogFilterIndexChanged(int value)
    {
        RebuildFilteredLogs();
    }

    [RelayCommand]
    private void NavigateToSettings()
    {
        IsSettingsView = true;
    }

    [RelayCommand]
    private void NavigateToHome()
    {
        IsHomeView = true;
    }

    [RelayCommand]
    private void ToggleTheme(Window? ownerWindow)
    {
        var next = ThemeManager.IsDarkApplied ? ThemePreference.Light : ThemePreference.Dark;
        _settings.Theme = next;
        _settingsStore.Save(_settings);
        ThemeManager.ApplyTheme(next, ownerWindow);
        SyncThemeProperties();
    }

    public void ApplyExplicitThemeForScreenshot(ThemePreference theme, Window? window = null)
    {
        ThemeManager.ApplyTheme(theme, window);
        SyncThemeProperties();
    }

    [RelayCommand]
    public async Task RefreshNowAsync()
    {
        await RefreshRuntimeStateAsync(triggerEngineSyncIfNeeded: true);
        RefreshEnvironmentCheck();
    }

    [RelayCommand]
    private void ReloadSshHosts()
    {
        LoadUserSshHosts();
        StatusFooterMessage = SshHosts.Count > 0
            ? $"已从 ~/.ssh/config 读取 {SshHosts.Count} 个本机 SSH 主机配置。"
            : "未在 ~/.ssh/config 中发现可用的主机别名，请检查本机 OpenSSH 配置。";
    }

    [RelayCommand]
    private async Task ConnectSshTunnelAsync()
    {
        if (SelectedSshHost == null)
        {
            StatusFooterMessage = "请先在下拉框中选择本机 ~/.ssh/config 中已有的 SSH 主机配置。";
            return;
        }

        try
        {
            var decision = _tunnelCoordinator.StartPanelTunnel(
                SelectedSshHost.Alias,
                _settings.Socks5Host,
                _settings.Socks5Port,
                _latestSocksStatus);

            StatusFooterMessage = decision.ReasonMessage;
            EnqueueLog(LogSourceKind.Workbench, "INFO", decision.ReasonMessage);

            await Task.Delay(600);
            await RefreshRuntimeStateAsync(triggerEngineSyncIfNeeded: true);
        }
        catch (Exception ex)
        {
            var msg = $"启动本机 SSH 隧道失败：{ex.Message}";
            StatusFooterMessage = msg;
            EnqueueLog(LogSourceKind.SshTunnel, "ERROR", msg);
        }
    }

    [RelayCommand]
    private async Task DisconnectSshTunnelAsync()
    {
        var decision = _tunnelCoordinator.TryStopPanelTunnel(
            _latestSocksStatus,
            isTriggeredByDedicatedChromeClose: false,
            isGeminiUsingProxy: GeminiCard.ProxyEnabled,
            isAntigravityUsingProxy: AntigravityCard.ProxyEnabled,
            forceUserOverride: false);

        StatusFooterMessage = decision.ReasonMessage;
        EnqueueLog(LogSourceKind.Workbench, decision.Allowed ? "INFO" : "WARN", decision.ReasonMessage);

        await RefreshRuntimeStateAsync(triggerEngineSyncIfNeeded: true);
    }

    [RelayCommand]
    private async Task SaveSettingsAsync()
    {
        if (!int.TryParse(Socks5PortInput.Trim(), out var parsedPort) || parsedPort is <= 0 or > 65535)
        {
            StatusFooterMessage = "保存失败：SOCKS5 端口必须是 1 ~ 65535 之间的整数。";
            return;
        }

        _settings.Socks5Host = string.IsNullOrWhiteSpace(Socks5HostInput) ? "127.0.0.1" : Socks5HostInput.Trim();
        _settings.Socks5Port = parsedPort;
        _settings.Socks5Username = string.IsNullOrWhiteSpace(Socks5UsernameInput) ? null : Socks5UsernameInput.Trim();
        _settings.Socks5Password = string.IsNullOrWhiteSpace(Socks5PasswordInput) ? null : Socks5PasswordInput;
        _settings.BypassLan = BypassLanInput;
        _settings.EnableTcp = EnableTcpInput || !EnableUdpInput;
        _settings.EnableUdp = EnableUdpInput;
        _settings.EngineMode = UseLimitedNonAdminMode ? EngineExecutionMode.LimitedNonAdmin : EngineExecutionMode.ElevatedDaemon;
        _settings.DedicatedChrome.DefaultUrl = string.IsNullOrWhiteSpace(DedicatedChromeUrlInput)
            ? DedicatedChromeService.DefaultAccountAdminUrl
            : DedicatedChromeUrlInput.Trim();

        _settingsStore.Save(_settings);
        SharedProxyEndpointLabel = _settings.Socks5Endpoint;
        EnqueueLog(LogSourceKind.Workbench, "INFO", $"设置已保存（共享 SOCKS5 端点：{_settings.Socks5Endpoint}）。");
        StatusFooterMessage = "设置已保存并生效。";

        await RefreshRuntimeStateAsync(triggerEngineSyncIfNeeded: true);
        if (GeminiCard.ProxyEnabled || AntigravityCard.ProxyEnabled)
        {
            await SyncProxiFyreEngineAsync(forceRestart: true);
        }
        RefreshEnvironmentCheck();
    }

    [RelayCommand]
    private async Task BrowseProxiFyreCoreAsync()
    {
        var path = PickExecutableFile("选择 ProxiFyre.exe 核心程序", "ProxiFyre.exe|ProxiFyre.exe|可执行文件 (*.exe)|*.exe");
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        _settings.CustomProxiFyreExecutablePath = path;
        _settingsStore.Save(_settings);
        RefreshEnvironmentCheck();
        StatusFooterMessage = $"已更新 ProxiFyre 核心路径：{path}";
        if (GeminiCard.ProxyEnabled || AntigravityCard.ProxyEnabled)
        {
            await SyncProxiFyreEngineAsync(forceRestart: true);
        }
    }

    [RelayCommand]
    private async Task InstallMissingDependenciesAsync()
    {
        if (IsInstallingDependencies)
        {
            return;
        }

        var exePath = WorkbenchPaths.ResolveProxiFyreExecutablePath(_settings.CustomProxiFyreExecutablePath);
        var missing = _envService.CheckEnvironment(exePath).Where(x => !x.IsInstalled).ToList();
        if (missing.Count == 0)
        {
            StatusFooterMessage = "所有运行环境依赖均已就绪，无需重复下载。";
            return;
        }

        IsInstallingDependencies = true;
        DependencyInstallProgress = 0;
        var coreDir = WorkbenchPaths.ResolveProxiFyreRuntimeDirectory(_settings.CustomProxiFyreExecutablePath);

        try
        {
            await _envService.InstallMissingDependenciesAsync(
                missing,
                coreDir,
                _settings.Socks5Endpoint,
                useSocks5ForDownload: _latestSocksStatus == Socks5EndpointStatus.Ready,
                onLog: msg => EnqueueLog(LogSourceKind.Workbench, "INFO", msg),
                onProgress: p => Application.Current?.Dispatcher.InvokeAsync(() => DependencyInstallProgress = p));

            StatusFooterMessage = "依赖下载与安装流程已完成，已重新刷新环境状态。";
        }
        catch (Exception ex)
        {
            var err = $"依赖自动补齐出错：{ex.Message}";
            StatusFooterMessage = err;
            EnqueueLog(LogSourceKind.Workbench, "ERROR", err);
        }
        finally
        {
            IsInstallingDependencies = false;
            RefreshEnvironmentCheck();
            await RefreshRuntimeStateAsync(triggerEngineSyncIfNeeded: true);
        }
    }

    [RelayCommand]
    private void CopyLogs()
    {
        try
        {
            var sb = new StringBuilder();
            foreach (var item in FilteredLogs)
            {
                sb.AppendLine(item.FormattedLine);
            }
            Clipboard.SetText(sb.ToString());
            StatusFooterMessage = $"已复制 {FilteredLogs.Count} 条诊断日志到剪贴板。";
        }
        catch (Exception ex)
        {
            StatusFooterMessage = $"复制失败：{ex.Message}";
        }
    }

    [RelayCommand]
    private void ClearLogs()
    {
        _allLogs.Clear();
        FilteredLogs.Clear();
        StatusFooterMessage = "已清空当前诊断日志显示。";
    }

    [RelayCommand]
    private void OpenEngineDirectory()
    {
        var dir = WorkbenchPaths.ResolveProxiFyreRuntimeDirectory(_settings.CustomProxiFyreExecutablePath);
        Directory.CreateDirectory(dir);
        OpenDirectoryInExplorer(dir);
    }

    /// <summary>
    /// 执行一轮完整的运行时状态采样（SOCKS5 握手、进程树扫描、连接表核对、引擎按需同步）。
    /// </summary>
    public async Task RefreshRuntimeStateAsync(bool triggerEngineSyncIfNeeded = false)
    {
        if (_refreshBusy || _disposed)
        {
            return;
        }

        _refreshBusy = true;
        try
        {
            // 1. 探测本地共享 SOCKS5 代理协议握手状态
            var hasAuth = !string.IsNullOrEmpty(_settings.Socks5Username) && !string.IsNullOrEmpty(_settings.Socks5Password);
            var probe = await _socksProbe.ProbeAsync(_settings.Socks5Host, _settings.Socks5Port, allowAuthMethod: hasAuth || true);
            _latestSocksStatus = probe.Status;

            // 2. 采集系统进程树与 TCP/UDP 套接字表
            var (processes, tcpTable, udpTable) = await Task.Run(() =>
            {
                var procs = _processInspector.CaptureSnapshot();
                var tcps = _networkTableProvider.GetTcpConnections();
                var udps = _networkTableProvider.GetUdpEndpoints();
                return (procs, tcps, udps);
            });

            _latestTcpTable = tcpTable;
            _latestUdpTable = udpTable;

            // 3. 解析 Gemini 与 Antigravity 路径与专属子进程规则
            var geminiExe = _pathLocator.LocateManagedClient(ManagedClientKind.Gemini, _settings.Gemini.CustomExecutablePath, processes);
            var antigravityExe = _pathLocator.LocateManagedClient(ManagedClientKind.Antigravity, _settings.Antigravity.CustomExecutablePath, processes);
            var chromeExe = _pathLocator.LocateGoogleChrome(_settings.DedicatedChrome.CustomChromeExecutablePath);

            var geminiRules = _ruleResolver.Resolve(ManagedClientKind.Gemini, geminiExe, GeminiCard.ManualExclusivePaths.ToList(), processes);
            var antigravityRules = _ruleResolver.Resolve(ManagedClientKind.Antigravity, antigravityExe, AntigravityCard.ManualExclusivePaths.ToList(), processes);

            // 检查是否动态发现了新的外部专属子进程路径，若有且当前代理开启则自动热更新规则
            var patternsChanged = !SequenceEqualIgnoreCase(_latestGeminiPatterns, geminiRules.ProxiFyrePatterns)
                                  || !SequenceEqualIgnoreCase(_latestAntigravityPatterns, antigravityRules.ProxiFyrePatterns);

            _latestGeminiPatterns = geminiRules.ProxiFyrePatterns;
            _latestAntigravityPatterns = antigravityRules.ProxiFyrePatterns;
            _latestGeminiPids = geminiRules.ActiveProcessIds;
            _latestAntigravityPids = antigravityRules.ActiveProcessIds;

            // 4. 更新连接观测器的实时套接字核验
            _observationTracker.InspectActiveSockets(
                _engineRunner.EngineProcessId,
                _settings.Socks5Host,
                _settings.Socks5Port,
                _latestGeminiPids,
                _latestAntigravityPids,
                tcpTable);

            // 5. 若客户端开启了代理且本地 SOCKS5 刚恢复就绪（或发现了新专属子进程），自动同步 ProxiFyre 核心
            var anyClientWantsProxy = (GeminiCard.ProxyEnabled && _latestGeminiPatterns.Count > 0)
                                      || (AntigravityCard.ProxyEnabled && _latestAntigravityPatterns.Count > 0);

            if ((triggerEngineSyncIfNeeded || patternsChanged || (!_engineRunner.IsRunning && anyClientWantsProxy))
                && probe.Status == Socks5EndpointStatus.Ready
                && anyClientWantsProxy)
            {
                await SyncProxiFyreEngineAsync(forceRestart: patternsChanged);
            }

            // 6. 更新顶部共享代理与隧道状态栏
            UpdateTopSharedProxyBar(probe);

            // 7. 更新 Gemini 与 Antigravity 卡片快照
            var geminiProxyState = _observationTracker.EvaluateClientProxyState(
                ManagedClientKind.Gemini,
                GeminiCard.ProxyEnabled,
                _latestGeminiPatterns.Count > 0,
                probe.Status,
                _engineRunner.IsRunning);

            GeminiCard.UpdateSnapshot(
                geminiExe,
                geminiRules,
                geminiProxyState,
                _observationTracker.GetLastObservedLocalTime(ManagedClientKind.Gemini),
                _observationTracker.GetObservedConnectionCount(ManagedClientKind.Gemini));

            var agyProxyState = _observationTracker.EvaluateClientProxyState(
                ManagedClientKind.Antigravity,
                AntigravityCard.ProxyEnabled,
                _latestAntigravityPatterns.Count > 0,
                probe.Status,
                _engineRunner.IsRunning);

            AntigravityCard.UpdateSnapshot(
                antigravityExe,
                antigravityRules,
                agyProxyState,
                _observationTracker.GetLastObservedLocalTime(ManagedClientKind.Antigravity),
                _observationTracker.GetObservedConnectionCount(ManagedClientKind.Antigravity));

            // 8. 更新专用 Chrome 独立窗口与日常办公 Chrome 隔离状态
            var profileDir = WorkbenchPaths.GetDedicatedChromeProfileDirectory(customOverride: _settings.DedicatedChrome.CustomProfileDirectory);
            var chromeClassification = DedicatedChromeService.ClassifyRunningChromeProcesses(processes, profileDir);

            // 若专用 Chrome 刚刚从运行态变为关闭态，执行隧道保护检查（确保绝不断开客户端正在使用的隧道或外部隧道）
            if (_wasDedicatedChromeRunning && !chromeClassification.IsDedicatedRunning)
            {
                var closeCheck = _tunnelCoordinator.TryStopPanelTunnel(
                    probe.Status,
                    isTriggeredByDedicatedChromeClose: true,
                    isGeminiUsingProxy: GeminiCard.ProxyEnabled,
                    isAntigravityUsingProxy: AntigravityCard.ProxyEnabled);
                EnqueueLog(LogSourceKind.Workbench, "INFO", closeCheck.ReasonMessage);
                StatusFooterMessage = closeCheck.ReasonMessage;
            }
            _wasDedicatedChromeRunning = chromeClassification.IsDedicatedRunning;

            var chromeState = ConnectionObservationTracker.EvaluateDedicatedChromeState(
                !string.IsNullOrWhiteSpace(chromeExe),
                chromeClassification.DedicatedChromePids,
                probe.Status,
                _settings.Socks5Host,
                _settings.Socks5Port,
                tcpTable);

            var previewCmd = DedicatedChromeService.BuildCommandLineString(
                profileDir,
                _settings.Socks5Endpoint,
                _settings.DedicatedChrome.DefaultUrl);

            ChromeCard.UpdateSnapshot(
                chromeExe,
                profileDir,
                _settings.DedicatedChrome.DefaultUrl,
                previewCmd,
                chromeState,
                chromeClassification.IsOfficeChromeRunning);

            UpdateEngineBadge();
        }
        finally
        {
            _refreshBusy = false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _refreshTimer.Stop();
        _logFlushTimer.Stop();
        _engineRunner.Dispose();
        _tunnelCoordinator.Dispose();
        _engineSyncLock.Dispose();
    }

    private async Task OnClientProxyToggledAsync(ManagedClientCardViewModel card, bool enabled)
    {
        var targetSettings = card.Kind == ManagedClientKind.Gemini ? _settings.Gemini : _settings.Antigravity;
        targetSettings.ProxyEnabled = enabled;
        _settingsStore.Save(_settings);

        if (!enabled)
        {
            _observationTracker.ClearClientObservation(card.Kind);
            EnqueueLog(LogSourceKind.Workbench, "INFO", $"已关闭 {card.DisplayName} 的代理分流（不退出应用，不影响其他客户端）。");
            StatusFooterMessage = $"已关闭 {card.DisplayName} 代理分流，客户端继续保持运行。";
        }
        else
        {
            EnqueueLog(LogSourceKind.Workbench, "INFO", $"已开启 {card.DisplayName} 的按进程代理规则。");
            StatusFooterMessage = _latestSocksStatus == Socks5EndpointStatus.Ready
                ? $"正在为 {card.DisplayName} 应用按进程透明代理规则..."
                : $"已记录 {card.DisplayName} 代理开关；当前本地 SOCKS5 ({_settings.Socks5Endpoint}) 未就绪，待代理可用后自动生效。";
        }

        await SyncProxiFyreEngineAsync(forceRestart: true);
        await RefreshRuntimeStateAsync();
    }

    private async Task OnClientLaunchOrBrowseAsync(ManagedClientCardViewModel card)
    {
        if (!card.IsInstalled || string.IsNullOrWhiteSpace(card.ExecutablePath) || !File.Exists(card.ExecutablePath))
        {
            await OnBrowseClientExecutableAsync(card);
            return;
        }

        try
        {
            // 若用户开启了代理但引擎尚未同步启动，先确保分流规则就位再启动客户端，使首包即走代理
            if (card.ProxyEnabled && _latestSocksStatus == Socks5EndpointStatus.Ready && !_engineRunner.IsRunning)
            {
                await SyncProxiFyreEngineAsync(forceRestart: true);
            }

            var psi = new ProcessStartInfo
            {
                FileName = card.ExecutablePath,
                WorkingDirectory = Path.GetDirectoryName(card.ExecutablePath) ?? AppContext.BaseDirectory,
                UseShellExecute = true
            };
            Process.Start(psi);

            var msg = $"已启动 {card.DisplayName} 客户端。";
            StatusFooterMessage = msg;
            EnqueueLog(LogSourceKind.Workbench, "INFO", msg);

            await Task.Delay(500);
            await RefreshRuntimeStateAsync();
        }
        catch (Exception ex)
        {
            var err = $"启动 {card.DisplayName} 失败：{ex.Message}";
            StatusFooterMessage = err;
            EnqueueLog(LogSourceKind.Workbench, "ERROR", err);
        }
    }

    private async Task OnBrowseClientExecutableAsync(ManagedClientCardViewModel card)
    {
        var path = PickExecutableFile($"选择 {card.DisplayName} 客户端程序 (.exe)", "可执行文件 (*.exe)|*.exe");
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        if (AppPathLocator.IsDisallowedClientBinary(path))
        {
            StatusFooterMessage = "不能选择日常浏览器（chrome.exe / msedge.exe）或安装包，请选择独立客户端主程序。";
            return;
        }

        var targetSettings = card.Kind == ManagedClientKind.Gemini ? _settings.Gemini : _settings.Antigravity;
        targetSettings.CustomExecutablePath = path;
        _settingsStore.Save(_settings);

        EnqueueLog(LogSourceKind.Workbench, "INFO", $"已设置 {card.DisplayName} 路径：{path}");
        StatusFooterMessage = $"已更新 {card.DisplayName} 安装位置。";

        await RefreshRuntimeStateAsync(triggerEngineSyncIfNeeded: true);
        if (card.ProxyEnabled)
        {
            await SyncProxiFyreEngineAsync(forceRestart: true);
        }
    }

    private void OnRedetectClientPath(ManagedClientCardViewModel card)
    {
        var targetSettings = card.Kind == ManagedClientKind.Gemini ? _settings.Gemini : _settings.Antigravity;
        targetSettings.CustomExecutablePath = null;
        _settingsStore.Save(_settings);
        StatusFooterMessage = $"已恢复自动查找 {card.DisplayName} 安装位置。";
        _ = RefreshRuntimeStateAsync(triggerEngineSyncIfNeeded: true);
    }

    private async Task OnClientExclusiveRulesChangedAsync(ManagedClientCardViewModel card)
    {
        var targetSettings = card.Kind == ManagedClientKind.Gemini ? _settings.Gemini : _settings.Antigravity;
        targetSettings.AdditionalExclusivePaths = card.ManualExclusivePaths.ToList();
        _settingsStore.Save(_settings);

        EnqueueLog(LogSourceKind.Workbench, "INFO", $"已更新 {card.DisplayName} 专属子进程路径列表。");
        await RefreshRuntimeStateAsync();
        if (card.ProxyEnabled)
        {
            await SyncProxiFyreEngineAsync(forceRestart: true);
        }
    }

    private async Task OpenDedicatedChromeWindowAsync()
    {
        if (!ChromeCard.IsChromeInstalled || string.IsNullOrWhiteSpace(ChromeCard.ChromeExecutablePath))
        {
            await BrowseChromeExecutableAsync();
            return;
        }

        try
        {
            var profileDir = WorkbenchPaths.GetDedicatedChromeProfileDirectory(customOverride: _settings.DedicatedChrome.CustomProfileDirectory);
            _chromeService.LaunchDedicatedWindow(
                ChromeCard.ChromeExecutablePath,
                profileDir,
                _settings.Socks5Endpoint,
                _settings.DedicatedChrome.DefaultUrl);

            var tip = _latestSocksStatus == Socks5EndpointStatus.Ready
                ? $"已打开专用 Chrome 窗口（独立目录 ChromeProxyProfile，访问 {_settings.DedicatedChrome.DefaultUrl}）。"
                : $"已打开专用 Chrome 窗口，但当前本地 SOCKS5 ({_settings.Socks5Endpoint}) 尚未就绪，请先连接本地代理。";

            StatusFooterMessage = tip;
            EnqueueLog(LogSourceKind.Workbench, "INFO", tip);

            await Task.Delay(500);
            await RefreshRuntimeStateAsync();
        }
        catch (Exception ex)
        {
            var err = $"打开专用 Chrome 失败：{ex.Message}";
            StatusFooterMessage = err;
            EnqueueLog(LogSourceKind.Workbench, "ERROR", err);
        }
    }

    private void OpenDedicatedChromeProfileFolder()
    {
        var profileDir = WorkbenchPaths.GetDedicatedChromeProfileDirectory(customOverride: _settings.DedicatedChrome.CustomProfileDirectory);
        Directory.CreateDirectory(profileDir);
        OpenDirectoryInExplorer(profileDir);
    }

    private async Task BrowseChromeExecutableAsync()
    {
        var path = PickExecutableFile("选择本机 Google Chrome (chrome.exe)", "Google Chrome (chrome.exe)|chrome.exe|可执行文件 (*.exe)|*.exe");
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        _settings.DedicatedChrome.CustomChromeExecutablePath = path;
        _settingsStore.Save(_settings);
        StatusFooterMessage = $"已更新 Chrome 程序路径：{path}";
        await RefreshRuntimeStateAsync();
    }

    private void CopyDedicatedChromeArguments()
    {
        try
        {
            Clipboard.SetText(ChromeCard.CommandLinePreview);
            StatusFooterMessage = "已复制专用 Chrome 完整启动参数到剪贴板。";
        }
        catch (Exception ex)
        {
            StatusFooterMessage = $"复制失败：{ex.Message}";
        }
    }

    private async Task SyncProxiFyreEngineAsync(bool forceRestart)
    {
        await _engineSyncLock.WaitAsync();
        try
        {
            var wantGemini = GeminiCard.ProxyEnabled && _latestGeminiPatterns.Count > 0;
            var wantAntigravity = AntigravityCard.ProxyEnabled && _latestAntigravityPatterns.Count > 0;

            if (!wantGemini && !wantAntigravity)
            {
                if (_engineRunner.IsRunning)
                {
                    await _engineRunner.StopAsync();
                }
                _observationTracker.ResetEngineSession();
                UpdateEngineBadge();
                return;
            }

            // 本地 SOCKS5 未就绪时不强行启动引擎阻断客户端网络，等待就绪后自动接管
            if (_latestSocksStatus != Socks5EndpointStatus.Ready)
            {
                if (_engineRunner.IsRunning)
                {
                    await _engineRunner.StopAsync();
                }
                _observationTracker.ResetEngineSession();
                UpdateEngineBadge();
                return;
            }

            if (_engineRunner.IsRunning && !forceRestart)
            {
                return;
            }

            var doc = _configBuilder.Build(_settings, _latestGeminiPatterns, _latestAntigravityPatterns);
            var json = _configBuilder.Serialize(doc);
            var exePath = WorkbenchPaths.ResolveProxiFyreExecutablePath(_settings.CustomProxiFyreExecutablePath);

            _observationTracker.ResetEngineSession();
            var ok = await _engineRunner.ApplyAndStartAsync(exePath, json, _settings.EngineMode);
            if (!ok && !string.IsNullOrWhiteSpace(_engineRunner.LastErrorMessage))
            {
                StatusFooterMessage = _engineRunner.LastErrorMessage!;
            }

            UpdateEngineBadge();
        }
        catch (Exception ex)
        {
            var err = $"同步 ProxiFyre 分流规则失败：{ex.Message}";
            StatusFooterMessage = err;
            EnqueueLog(LogSourceKind.Workbench, "ERROR", err);
        }
        finally
        {
            _engineSyncLock.Release();
        }
    }

    private void UpdateTopSharedProxyBar(Socks5ProbeResult probe)
    {
        SharedProxyEndpointLabel = probe.Endpoint;
        var ownership = _tunnelCoordinator.DetermineOwnership(probe.Status);
        IsPanelTunnelActive = ownership == TunnelOwnership.PanelManaged;

        if (probe.Status == Socks5EndpointStatus.Ready)
        {
            SharedProxyHeadline = "共享本地 SOCKS5 代理已就绪";
            SharedProxyTone = BadgeTone.Ready;

            var latencyPart = probe.LatencyMs.HasValue ? $"握手响应 {probe.LatencyMs.Value} ms" : "握手正常";
            if (ownership == TunnelOwnership.External)
            {
                TunnelOwnershipBadgeText = "复用外部隧道（本面板绝不关闭）";
                SharedProxySubtext = $"{latencyPart} · 检测到已有可用本地代理，直接供三个入口共享使用";
                ShowHomeSshQuickBar = false;
            }
            else
            {
                var hostName = _tunnelCoordinator.ActivePanelSshHostAlias ?? "本机配置";
                TunnelOwnershipBadgeText = $"面板 SSH 隧道：{hostName}";
                SharedProxySubtext = $"{latencyPart} · 关闭专用 Chrome 时若客户端仍在使用将保持不断开";
                ShowHomeSshQuickBar = true;
            }
        }
        else if (probe.Status == Socks5EndpointStatus.ProtocolMismatch)
        {
            SharedProxyHeadline = "本地代理端口协议异常（未就绪）";
            SharedProxyTone = BadgeTone.Danger;
            TunnelOwnershipBadgeText = "非 SOCKS5 响应";
            SharedProxySubtext = probe.DetailMessage ?? "目标端口被非 SOCKS5 服务占用，请在「设置与诊断」中检查端口。";
            ShowHomeSshQuickBar = true;
        }
        else
        {
            SharedProxyHeadline = "共享本地 SOCKS5 代理未就绪";
            SharedProxyTone = BadgeTone.Warning;
            TunnelOwnershipBadgeText = "端口未监听";
            SharedProxySubtext = SshHosts.Count > 0
                ? "请启动您现有的本地隧道工具，或从右侧选择本机 SSH 主机一键建立隧道"
                : $"尚未检测到 {probe.Endpoint} 上的 SOCKS5 代理，请先启动本地隧道或在设置页检查配置";
            ShowHomeSshQuickBar = SshHosts.Count > 0 || IsPanelTunnelActive;
        }
    }

    private void UpdateEngineBadge()
    {
        if (_engineRunner.IsRunning && _observationTracker.IsEngineReadyConfirmed)
        {
            var activeRuleCount = (GeminiCard.ProxyEnabled ? 1 : 0) + (AntigravityCard.ProxyEnabled ? 1 : 0);
            EngineBadgeText = $"分流核心：运行中 ({activeRuleCount} 项规则)";
            EngineBadgeTone = BadgeTone.Ready;
        }
        else if (_engineRunner.IsRunning)
        {
            EngineBadgeText = "分流核心：正在初始化驱动...";
            EngineBadgeTone = BadgeTone.RuleActive;
        }
        else if (GeminiCard.ProxyEnabled || AntigravityCard.ProxyEnabled)
        {
            EngineBadgeText = _latestSocksStatus == Socks5EndpointStatus.Ready
                ? (HasEnvironmentAttention ? "分流核心：待安装 NDISAPI 驱动" : "分流核心：等待启动")
                : "分流核心：等待本地 SOCKS5 就绪";
            EngineBadgeTone = BadgeTone.Warning;
        }
        else
        {
            EngineBadgeText = "分流核心：按需待命";
            EngineBadgeTone = BadgeTone.Neutral;
        }
    }

    public void RefreshEnvironmentCheck()
    {
        var exePath = WorkbenchPaths.ResolveProxiFyreExecutablePath(_settings.CustomProxiFyreExecutablePath);
        ProxiFyreExePathDisplay = exePath;

        var deps = _envService.CheckEnvironment(exePath);
        DependencyItems.Clear();
        foreach (var item in deps)
        {
            DependencyItems.Add(item);
        }

        HasEnvironmentAttention = deps.Any(d => !d.IsRunningOrReady);

        var configPath = Path.Combine(WorkbenchPaths.ResolveProxiFyreRuntimeDirectory(_settings.CustomProxiFyreExecutablePath), "app-config.json");
        var audit = _envService.PerformReadOnlyIsolationAudit(configPath);
        IsolationSummaryText = audit.SummaryText;
        IsolationWinInetDetail = audit.CurrentWinInetSummary;
    }

    private void LoadUserSshHosts()
    {
        var hosts = _sshConfigReader.LoadUserHosts();
        SshHosts.Clear();
        foreach (var h in hosts)
        {
            SshHosts.Add(h);
        }

        SelectedSshHost = SshHosts.FirstOrDefault(x => x.Alias.Equals(_settings.SelectedSshHostAlias, StringComparison.OrdinalIgnoreCase))
                          ?? SshHosts.FirstOrDefault();
    }

    private void OnEngineLogReceived(string rawLine)
    {
        _observationTracker.ProcessEngineLogLine(
            rawLine,
            _latestGeminiPatterns,
            _latestAntigravityPatterns,
            _latestGeminiPids,
            _latestAntigravityPids,
            _latestTcpTable,
            _latestUdpTable);

        EnqueueLog(LogSourceKind.ProxiFyreEngine, "INFO", rawLine);
    }

    private void OnEngineStateChanged(bool running, int? pid)
    {
        Application.Current?.Dispatcher.InvokeAsync(() =>
        {
            if (!running)
            {
                _observationTracker.ResetEngineSession();
            }
            UpdateEngineBadge();
        });
    }

    private void EnqueueLog(LogSourceKind source, string level, string message)
    {
        _pendingLogs.Enqueue(new DiagnosticLogEntry(DateTime.Now, source, level, message));
    }

    private void FlushPendingLogs()
    {
        var added = false;
        var count = 0;
        while (count < 150 && _pendingLogs.TryDequeue(out var entry))
        {
            _allLogs.Add(entry);
            if (MatchesSelectedLogFilter(entry))
            {
                FilteredLogs.Add(entry);
            }
            added = true;
            count++;
        }

        if (!added)
        {
            return;
        }

        while (_allLogs.Count > MaxLogEntries)
        {
            _allLogs.RemoveAt(0);
        }

        while (FilteredLogs.Count > MaxLogEntries)
        {
            FilteredLogs.RemoveAt(0);
        }
    }

    private void RebuildFilteredLogs()
    {
        FilteredLogs.Clear();
        foreach (var item in _allLogs.Where(MatchesSelectedLogFilter))
        {
            FilteredLogs.Add(item);
        }
    }

    private bool MatchesSelectedLogFilter(DiagnosticLogEntry entry) => SelectedLogFilterIndex switch
    {
        1 => entry.Source == LogSourceKind.Workbench,
        2 => entry.Source == LogSourceKind.ProxiFyreEngine,
        3 => entry.Source == LogSourceKind.SshTunnel,
        _ => true
    };

    private void SyncThemeProperties()
    {
        IsDarkTheme = ThemeManager.IsDarkApplied;
        ThemeButtonText = IsDarkTheme ? "浅色外观" : "深色外观";
    }

    private static ImageSource? TryGetResourceImage(string key)
    {
        try
        {
            return Application.Current?.TryFindResource(key) as ImageSource;
        }
        catch
        {
            return null;
        }
    }

    private static string? PickExecutableFile(string title, string filter)
    {
        var dialog = new OpenFileDialog
        {
            Title = title,
            Filter = filter,
            CheckFileExists = true
        };
        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    private static void OpenDirectoryInExplorer(string directoryPath)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{directoryPath}\"",
                UseShellExecute = true
            });
        }
        catch
        {
            // 忽略异常
        }
    }

    private static bool SequenceEqualIgnoreCase(IReadOnlyList<string> left, IReadOnlyList<string> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        for (var i = 0; i < left.Count; i++)
        {
            if (!left[i].Equals(right[i], StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }
}
