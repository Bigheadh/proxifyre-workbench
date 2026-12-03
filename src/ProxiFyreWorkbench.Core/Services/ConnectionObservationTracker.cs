using System.Text.RegularExpressions;
using ProxiFyreWorkbench.Core.Models;

namespace ProxiFyreWorkbench.Core.Services;

/// <summary>
/// 抽象系统 TCP/UDP 连接表读取接口（Windows 下由 iphlpapi.dll 实现，测试环境下可精确注入模拟连接表）。
/// </summary>
public interface INetworkTableProvider
{
    IReadOnlyList<TcpConnectionRecord> GetTcpConnections();
    IReadOnlyList<UdpEndpointRecord> GetUdpEndpoints();
}

/// <summary>
/// 诚实连接状态观测器：
/// 严格区分“应用正在运行”、“代理规则已启用”与“已观察到代理连接”。
/// 若仅确认 ProxiFyre 已启动且加载了规则，绝不报告 TrafficObserved（连接成功），
/// 唯有在捕获到该客户端进程树的真实转发事件或本地规则中继端口活跃连接时，才进入 TrafficObserved 状态。
/// </summary>
public sealed partial class ConnectionObservationTracker
{
    // ProxiFyre 启动时为每条启用规则依次创建本地监听端口并随后输出关联日志：
    // Local IPv4 TCP proxy for 127.0.0.1:1080 is listening port: 54321
    // Successfully associated C:\...\Antigravity\ to 127.0.0.1:1080 SOCKS5 proxy...
    [GeneratedRegex(@"Local\s+(?:IPv4|IPv6)\s+(?:TCP|UDP)\s+proxy\s+for\s+\S+\s+is\s+listening\s+port:\s*(?<port>\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex LocalProxyListenerRegex();

    [GeneratedRegex(@"Successfully\s+associated\s+(?<pattern>.+?)\s+to\s+(?<endpoint>\S+)\s+SOCKS5", RegexOptions.IgnoreCase)]
    private static partial Regex AssociatedPatternRegex();

    // ProxiFyre Debug 日志在转发报文时打印源端口：
    // Redirecting TCP: 192.168.1.10 : 58231 -> 142.250.4.188 : 443
    // Redirecting TCP6: ... : 58231 -> ... : 443
    // Redirecting UDP 192.168.1.10 : 58231 -> 8.8.8.8 : 443
    [GeneratedRegex(@"Redirecting\s+(?:TCP6?|UDP6?):?\s+.+?\s*:\s*(?<sport>\d+)\s*->", RegexOptions.IgnoreCase)]
    private static partial Regex RedirectingSourcePortRegex();

    private readonly object _sync = new();
    private readonly List<int> _pendingListenerPorts = new();
    private readonly Dictionary<ManagedClientKind, HashSet<int>> _ruleListenerPorts = new()
    {
        [ManagedClientKind.Gemini] = new HashSet<int>(),
        [ManagedClientKind.Antigravity] = new HashSet<int>()
    };
    private readonly HashSet<ManagedClientKind> _associatedClients = new();
    private readonly Dictionary<ManagedClientKind, DateTime> _lastObservedTrafficUtc = new();
    private readonly Dictionary<ManagedClientKind, int> _observedEventCounts = new();
    private bool _engineReportedRunning;

    public bool IsEngineReadyConfirmed
    {
        get
        {
            lock (_sync)
            {
                return _engineReportedRunning || _associatedClients.Count > 0;
            }
        }
    }

    public DateTime? GetLastObservedLocalTime(ManagedClientKind kind)
    {
        lock (_sync)
        {
            return _lastObservedTrafficUtc.TryGetValue(kind, out var utc) ? utc.ToLocalTime() : null;
        }
    }

    public int GetObservedConnectionCount(ManagedClientKind kind)
    {
        lock (_sync)
        {
            return _observedEventCounts.TryGetValue(kind, out var count) ? count : 0;
        }
    }

    /// <summary>
    /// 当 ProxiFyre 引擎重启、停止或某客户端代理开关切换时重置对应观测状态，防止旧连接残留导致误报。
    /// </summary>
    public void ResetEngineSession()
    {
        lock (_sync)
        {
            _pendingListenerPorts.Clear();
            _ruleListenerPorts[ManagedClientKind.Gemini].Clear();
            _ruleListenerPorts[ManagedClientKind.Antigravity].Clear();
            _associatedClients.Clear();
            _lastObservedTrafficUtc.Clear();
            _observedEventCounts.Clear();
            _engineReportedRunning = false;
        }
    }

    public void ClearClientObservation(ManagedClientKind kind)
    {
        lock (_sync)
        {
            _associatedClients.Remove(kind);
            _ruleListenerPorts[kind].Clear();
            _lastObservedTrafficUtc.Remove(kind);
            _observedEventCounts.Remove(kind);
        }
    }

    /// <summary>
    /// 处理单行 ProxiFyre 引擎日志，识别规则装载完成与按源端口归属的实际转发连接。
    /// </summary>
    public void ProcessEngineLogLine(
        string logLine,
        IReadOnlyList<string> geminiPatterns,
        IReadOnlyList<string> antigravityPatterns,
        IReadOnlySet<int> geminiPids,
        IReadOnlySet<int> antigravityPids,
        IReadOnlyList<TcpConnectionRecord> tcpTable,
        IReadOnlyList<UdpEndpointRecord> udpTable)
    {
        if (string.IsNullOrWhiteSpace(logLine))
        {
            return;
        }

        lock (_sync)
        {
            if (logLine.Contains("ProxiFyre Service is running", StringComparison.OrdinalIgnoreCase))
            {
                _engineReportedRunning = true;
            }

            var listenerMatch = LocalProxyListenerRegex().Match(logLine);
            if (listenerMatch.Success && int.TryParse(listenerMatch.Groups["port"].Value, out var listenerPort))
            {
                _pendingListenerPorts.Add(listenerPort);
                return;
            }

            var assocMatch = AssociatedPatternRegex().Match(logLine);
            if (assocMatch.Success)
            {
                var pattern = assocMatch.Groups["pattern"].Value.Trim();
                var matchedKind = MatchPatternOwner(pattern, geminiPatterns, antigravityPatterns);
                if (matchedKind.HasValue)
                {
                    _associatedClients.Add(matchedKind.Value);
                    foreach (var p in _pendingListenerPorts)
                    {
                        _ruleListenerPorts[matchedKind.Value].Add(p);
                    }
                }
                // 无论该条关联是否归属最后一条模式，只有在切换下一条 proxy 规则产生新监听端口时才会累积新列表；
                // 同一规则可关联多个 appNames，因此若后续还有同规则模式，保留端口映射无害，这里清空待分配队列即可（端口已登记到对应客户端）
                _pendingListenerPorts.Clear();
                return;
            }

            var redirectMatch = RedirectingSourcePortRegex().Match(logLine);
            if (redirectMatch.Success && int.TryParse(redirectMatch.Groups["sport"].Value, out var sourcePort))
            {
                var ownerKind = ResolvePortOwnerKind(sourcePort, geminiPids, antigravityPids, tcpTable, udpTable);
                if (ownerKind.HasValue)
                {
                    RecordTrafficObservedLocked(ownerKind.Value);
                }
            }
        }
    }

    /// <summary>
    /// 结合当前系统 TCP 连接表进行实时核验：
    /// 即使某条长连接在日志轮转前建立，只要对应规则的本地中继端口存在活跃会话且 ProxiFyre 与上游 SOCKS5 已建立连接，也能准确观测。
    /// </summary>
    public void InspectActiveSockets(
        int? proxiFyrePid,
        string socks5Host,
        int socks5Port,
        IReadOnlySet<int> geminiPids,
        IReadOnlySet<int> antigravityPids,
        IReadOnlyList<TcpConnectionRecord> tcpTable)
    {
        if (tcpTable.Count == 0)
        {
            return;
        }

        lock (_sync)
        {
            // 检查 ProxiFyre 自身是否存在连向上游 SOCKS5 端口的已建立 TCP 会话
            var engineHasUpstreamSession = tcpTable.Any(conn =>
                conn.IsEstablished
                && (!proxiFyrePid.HasValue || conn.OwningPid == proxiFyrePid.Value)
                && conn.RemotePort == socks5Port
                && IsMatchingLoopbackOrHost(conn.RemoteAddress, socks5Host));

            if (!engineHasUpstreamSession)
            {
                return;
            }

            foreach (var kind in new[] { ManagedClientKind.Gemini, ManagedClientKind.Antigravity })
            {
                var rulePorts = _ruleListenerPorts[kind];
                var clientPids = kind == ManagedClientKind.Gemini ? geminiPids : antigravityPids;
                if (rulePorts.Count == 0 && clientPids.Count == 0)
                {
                    continue;
                }

                // 若该规则专属的本地中继监听端口存在活跃 ESTABLISHED 连接，则证明该规则正在承载真实代理连接
                var hasRelaySession = rulePorts.Count > 0 && tcpTable.Any(conn =>
                    conn.IsEstablished && (rulePorts.Contains(conn.LocalPort) || rulePorts.Contains(conn.RemotePort)));

                if (hasRelaySession)
                {
                    RecordTrafficObservedLocked(kind, incrementCounter: false);
                }
            }
        }
    }

    /// <summary>
    /// 计算单个独立客户端（Gemini 或 Antigravity）的诚实代理状态。
    /// </summary>
    public ClientProxyState EvaluateClientProxyState(
        ManagedClientKind kind,
        bool userProxyEnabled,
        bool hasValidRulePatterns,
        Socks5EndpointStatus socks5Status,
        bool isEngineProcessRunning)
    {
        if (!userProxyEnabled)
        {
            return ClientProxyState.Direct;
        }

        if (socks5Status != Socks5EndpointStatus.Ready)
        {
            return ClientProxyState.ProxyUnavailable;
        }

        if (!hasValidRulePatterns || !isEngineProcessRunning)
        {
            return ClientProxyState.WaitingForEngine;
        }

        lock (_sync)
        {
            // 如果尚未收到引擎就绪或规则关联确认，仍处于等待引擎装载阶段
            if (!_engineReportedRunning && !_associatedClients.Contains(kind))
            {
                return ClientProxyState.WaitingForEngine;
            }

            if (_lastObservedTrafficUtc.ContainsKey(kind))
            {
                return ClientProxyState.TrafficObserved;
            }

            // 规则确定已启用，但尚未观察到真实代理连接 —— 严格返回 RuleEnabled，绝不冒充连接成功！
            return ClientProxyState.RuleEnabled;
        }
    }

    /// <summary>
    /// 计算专用 Chrome 独立窗口的诚实状态（通过检查专用 Chrome 进程组是否与本地 SOCKS5 端口建立真实 TCP 连接）。
    /// </summary>
    public static DedicatedChromeState EvaluateDedicatedChromeState(
        bool isChromeInstalled,
        IReadOnlySet<int> dedicatedChromePids,
        Socks5EndpointStatus socks5Status,
        string socks5Host,
        int socks5Port,
        IReadOnlyList<TcpConnectionRecord> tcpTable)
    {
        if (!isChromeInstalled)
        {
            return DedicatedChromeState.ChromeNotFound;
        }

        if (dedicatedChromePids.Count == 0)
        {
            return DedicatedChromeState.Closed;
        }

        if (socks5Status != Socks5EndpointStatus.Ready)
        {
            return DedicatedChromeState.RunningProxyUnavailable;
        }

        var hasProxySocket = tcpTable.Any(conn =>
            conn.IsEstablished
            && dedicatedChromePids.Contains(conn.OwningPid)
            && conn.RemotePort == socks5Port
            && IsMatchingLoopbackOrHost(conn.RemoteAddress, socks5Host));

        return hasProxySocket
            ? DedicatedChromeState.RunningTrafficObserved
            : DedicatedChromeState.RunningArgumentsInjected;
    }

    private void RecordTrafficObservedLocked(ManagedClientKind kind, bool incrementCounter = true)
    {
        if (!_lastObservedTrafficUtc.ContainsKey(kind) || incrementCounter)
        {
            _observedEventCounts[kind] = (_observedEventCounts.TryGetValue(kind, out var c) ? c : 0) + 1;
        }

        _lastObservedTrafficUtc[kind] = DateTime.UtcNow;
    }

    private static ManagedClientKind? MatchPatternOwner(
        string pattern,
        IReadOnlyList<string> geminiPatterns,
        IReadOnlyList<string> antigravityPatterns)
    {
        if (geminiPatterns.Any(p => p.Equals(pattern, StringComparison.OrdinalIgnoreCase)))
        {
            return ManagedClientKind.Gemini;
        }

        if (antigravityPatterns.Any(p => p.Equals(pattern, StringComparison.OrdinalIgnoreCase)))
        {
            return ManagedClientKind.Antigravity;
        }

        return null;
    }

    private static ManagedClientKind? ResolvePortOwnerKind(
        int sourcePort,
        IReadOnlySet<int> geminiPids,
        IReadOnlySet<int> antigravityPids,
        IReadOnlyList<TcpConnectionRecord> tcpTable,
        IReadOnlyList<UdpEndpointRecord> udpTable)
    {
        foreach (var tcp in tcpTable)
        {
            if (tcp.LocalPort == sourcePort)
            {
                if (geminiPids.Contains(tcp.OwningPid))
                {
                    return ManagedClientKind.Gemini;
                }
                if (antigravityPids.Contains(tcp.OwningPid))
                {
                    return ManagedClientKind.Antigravity;
                }
            }
        }

        foreach (var udp in udpTable)
        {
            if (udp.LocalPort == sourcePort)
            {
                if (geminiPids.Contains(udp.OwningPid))
                {
                    return ManagedClientKind.Gemini;
                }
                if (antigravityPids.Contains(udp.OwningPid))
                {
                    return ManagedClientKind.Antigravity;
                }
            }
        }

        return null;
    }

    private static bool IsMatchingLoopbackOrHost(string remoteAddress, string configuredHost)
    {
        if (remoteAddress.Equals(configuredHost, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var isConfigLoopback = configuredHost.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase)
            || configuredHost.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || configuredHost.Equals("::1", StringComparison.OrdinalIgnoreCase);

        if (!isConfigLoopback)
        {
            return false;
        }

        return remoteAddress.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase)
            || remoteAddress.Equals("::1", StringComparison.OrdinalIgnoreCase)
            || remoteAddress.Equals("::ffff:127.0.0.1", StringComparison.OrdinalIgnoreCase);
    }
}
