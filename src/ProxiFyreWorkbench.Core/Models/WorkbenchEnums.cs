namespace ProxiFyreWorkbench.Core.Models;

/// <summary>
/// 受按进程透明代理管理的独立桌面客户端类型。
/// </summary>
public enum ManagedClientKind
{
    Gemini,
    Antigravity
}

/// <summary>
/// 界面外观主题偏好。
/// </summary>
public enum ThemePreference
{
    Light,
    Dark,
    System
}

/// <summary>
/// ProxiFyre 分流核心运行模式。
/// </summary>
public enum EngineExecutionMode
{
    /// <summary>
    /// 提权后台守护模式（默认推荐）：主界面保持普通用户权限，仅后台引擎宿主单次提权运行，进程归属识别最完整。
    /// </summary>
    ElevatedDaemon,

    /// <summary>
    /// 非管理员受限模式：使用 ProxiFyre 2.8+ 的 --allow-not-admin 参数启动，需本机驱动允许普通用户访问。
    /// </summary>
    LimitedNonAdmin
}

/// <summary>
/// 独立客户端的进程运行状态。
/// </summary>
public enum ClientProcessState
{
    /// <summary>
    /// 未能自动找到可执行文件，且尚未手动指定有效路径。
    /// </summary>
    NotInstalled,

    /// <summary>
    /// 已定位到安装位置，当前未运行。
    /// </summary>
    Stopped,

    /// <summary>
    /// 主进程或其专属进程树正在运行。
    /// </summary>
    Running
}

/// <summary>
/// 独立客户端的代理分流状态（严格区分“规则已启用”与“已观察到代理连接”）。
/// </summary>
public enum ClientProxyState
{
    /// <summary>
    /// 未开启代理开关，流量保持直连。
    /// </summary>
    Direct,

    /// <summary>
    /// 用户已开启“使用代理”，但本地共享 SOCKS5 代理（如 127.0.0.1:1080）尚未就绪。
    /// </summary>
    ProxyUnavailable,

    /// <summary>
    /// 用户已开启“使用代理”，本地 SOCKS5 可用，正在启动或等待 ProxiFyre 核心/驱动生效。
    /// </summary>
    WaitingForEngine,

    /// <summary>
    /// ProxiFyre 引擎正在运行且对应路径规则已装载，但尚未观察到该客户端发起实际代理连接。
    /// 界面严禁在此状态下显示“连接成功”。
    /// </summary>
    RuleEnabled,

    /// <summary>
    /// 规则已生效，且已通过 ProxiFyre 转发日志或本地中继端口连接表观察到该客户端的实际代理流量。
    /// </summary>
    TrafficObserved
}

/// <summary>
/// 专用 Chrome 独立窗口与代理连接状态。
/// </summary>
public enum DedicatedChromeState
{
    /// <summary>
    /// 未检测到本机安装的 Google Chrome。
    /// </summary>
    ChromeNotFound,

    /// <summary>
    /// 专用配置目录窗口当前未打开。
    /// </summary>
    Closed,

    /// <summary>
    /// 专用窗口已打开，但本地共享 SOCKS5 代理当前不可用。
    /// </summary>
    RunningProxyUnavailable,

    /// <summary>
    /// 专用窗口已携带 --proxy-server 与 &lt;-loopback&gt; 参数运行，尚未观察到指向 SOCKS5 端口的活动连接。
    /// </summary>
    RunningArgumentsInjected,

    /// <summary>
    /// 专用窗口正在运行，且已在系统 TCP 连接表中观察到其进程树与本地 SOCKS5 端口建立连接。
    /// </summary>
    RunningTrafficObserved
}

/// <summary>
/// 本地共享 SOCKS5 代理端点的探测状态。
/// </summary>
public enum Socks5EndpointStatus
{
    Checking,
    Ready,
    ProtocolMismatch,
    Unavailable
}

/// <summary>
/// 当前本地 SOCKS5 隧道的归属权（决定面板是否允许断开隧道）。
/// </summary>
public enum TunnelOwnership
{
    /// <summary>
    /// 当前无可用隧道。
    /// </summary>
    None,

    /// <summary>
    /// 由外部工具或用户自行建立的本地代理/SSH 隧道。面板只复用，绝不关闭。
    /// </summary>
    External,

    /// <summary>
    /// 由本面板读取本机 ~/.ssh/config 后启动的 SSH 动态转发隧道。
    /// </summary>
    PanelManaged
}

/// <summary>
/// 诊断日志来源分类。
/// </summary>
public enum LogSourceKind
{
    Workbench,
    ProxiFyreEngine,
    SshTunnel
}
