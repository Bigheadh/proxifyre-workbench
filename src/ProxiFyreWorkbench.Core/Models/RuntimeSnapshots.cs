namespace ProxiFyreWorkbench.Core.Models;

/// <summary>
/// 系统中运行进程的快照信息（含父进程 ID、可执行文件完整路径及可选命令行）。
/// </summary>
public sealed record ProcessNodeInfo(
    int ProcessId,
    int ParentProcessId,
    string ProcessName,
    string? ExecutablePath,
    string? CommandLine = null);

/// <summary>
/// TCP 连接表条目（用于精确判断某进程或某本地中继端口是否产生实际代理连接）。
/// </summary>
public sealed record TcpConnectionRecord(
    string LocalAddress,
    int LocalPort,
    string RemoteAddress,
    int RemotePort,
    int OwningPid,
    bool IsEstablished);

/// <summary>
/// UDP 端点表条目（用于将 ProxiFyre 捕获的 UDP 源端口归属到具体应用进程树）。
/// </summary>
public sealed record UdpEndpointRecord(
    string LocalAddress,
    int LocalPort,
    int OwningPid);

/// <summary>
/// 本地 SOCKS5 端点探测结果。
/// </summary>
public sealed record Socks5ProbeResult(
    Socks5EndpointStatus Status,
    string Endpoint,
    int? LatencyMs,
    string SummaryText,
    string? DetailMessage = null);

/// <summary>
/// 从用户本机 ~/.ssh/config 解析出的主机配置摘要（只读展示，不存密码或私钥内容）。
/// </summary>
public sealed record SshHostEntry(
    string Alias,
    string? HostName,
    string? User,
    int? Port,
    string? DynamicForward,
    string SourceFile)
{
    public string DisplayLabel => string.IsNullOrWhiteSpace(HostName)
        ? Alias
        : $"{Alias} ({(string.IsNullOrWhiteSpace(User) ? string.Empty : User + "@")}{HostName}{(Port.HasValue && Port.Value != 22 ? ":" + Port.Value : string.Empty)})";

    public override string ToString() => DisplayLabel;
}

/// <summary>
/// 核心运行环境依赖状态项。
/// </summary>
public sealed record DependencyStatusItem(
    string Id,
    string Name,
    bool IsInstalled,
    bool IsRunningOrReady,
    string StatusText,
    string? DownloadUrl,
    string? ExpectedSha256 = null);

/// <summary>
/// 系统网络隔离只读自检报告（证明未改动系统代理且未污染普通浏览器）。
/// </summary>
public sealed record IsolationAuditReport(
    bool SystemProxyUntouchedByApp,
    string CurrentWinInetSummary,
    bool BrowserExcludedFromProxiFyre,
    bool CatchAllRuleAbsent,
    bool GlobalDnsRemainsDirect,
    string SummaryText);

/// <summary>
/// 诊断日志条目。
/// </summary>
public sealed record DiagnosticLogEntry(
    DateTime Timestamp,
    LogSourceKind Source,
    string Level,
    string Message)
{
    public string FormattedLine => $"{Timestamp:HH:mm:ss} [{GetSourceLabel(Source)}] {Message}";

    private static string GetSourceLabel(LogSourceKind source) => source switch
    {
        LogSourceKind.ProxiFyreEngine => "分流引擎",
        LogSourceKind.SshTunnel => "SSH隧道",
        _ => "工作台"
    };
}
