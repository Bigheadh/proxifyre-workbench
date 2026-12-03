using System.Diagnostics;
using ProxiFyreWorkbench.Core.Models;

namespace ProxiFyreWorkbench.Core.Services;

/// <summary>
/// 决策结果：是否允许停止当前本地 SOCKS5 隧道。
/// </summary>
public sealed record TunnelStopDecision(
    bool Allowed,
    string ReasonMessage);

/// <summary>
/// 共享 SOCKS5 隧道与可选面板 SSH 动态转发进程生命周期协调器。
/// 严格执行三条铁律：
/// 1. 若本地 SOCKS5 已由外部工具建立（TunnelOwnership.External），直接复用，面板在任何情况下（包括关闭专用 Chrome、关闭客户端代理、退出面板）绝不关闭外部隧道；
/// 2. 关闭专用 Chrome 时，只要 Gemini 或 Antigravity 仍在使用代理（事实上即使未开启，关闭专用浏览器窗口也绝不主动杀掉共享隧道），绝不断开隧道；
/// 3. 用户点击“断开面板隧道”时，若 Gemini 或 Antigravity 仍启用了代理，默认拒绝断开并明确提示（除非用户确认强制断开）。
/// </summary>
public sealed class TunnelLifecycleCoordinator : IDisposable
{
    private Process? _managedSshProcess;
    private string? _managedHostAlias;
    private readonly object _sync = new();

    public event Action<string>? TunnelLogReceived;

    public bool HasPanelManagedProcess
    {
        get
        {
            lock (_sync)
            {
                return _managedSshProcess is { HasExited: false };
            }
        }
    }

    public string? ActivePanelSshHostAlias
    {
        get
        {
            lock (_sync)
            {
                return _managedSshProcess is { HasExited: false } ? _managedHostAlias : null;
            }
        }
    }

    /// <summary>
    /// 根据探测状态与面板自建 SSH 进程状态判断当前隧道归属权。
    /// </summary>
    public TunnelOwnership DetermineOwnership(Socks5EndpointStatus probeStatus)
    {
        if (HasPanelManagedProcess)
        {
            return TunnelOwnership.PanelManaged;
        }

        return probeStatus == Socks5EndpointStatus.Ready
            ? TunnelOwnership.External
            : TunnelOwnership.None;
    }

    /// <summary>
    /// 评估在当前状态下是否允许停止隧道（纯策略方法，便于完整单元测试）。
    /// </summary>
    public static TunnelStopDecision EvaluateStopPolicy(
        TunnelOwnership ownership,
        bool isTriggeredByDedicatedChromeClose,
        bool isGeminiUsingProxy,
        bool isAntigravityUsingProxy,
        bool forceUserOverride = false)
    {
        if (ownership == TunnelOwnership.External)
        {
            return new TunnelStopDecision(
                Allowed: false,
                ReasonMessage: "当前 SOCKS5 代理并非由本面板建立，面板不会关闭外部隧道。");
        }

        if (ownership == TunnelOwnership.None)
        {
            return new TunnelStopDecision(
                Allowed: false,
                ReasonMessage: "当前没有正在运行的面板 SSH 隧道。");
        }

        // 关闭专用 Chrome 时绝不断开正在为客户端服务（或共享）的隧道
        if (isTriggeredByDedicatedChromeClose)
        {
            if (isGeminiUsingProxy || isAntigravityUsingProxy)
            {
                return new TunnelStopDecision(
                    Allowed: false,
                    ReasonMessage: "专用 Chrome 已关闭，但 Gemini 或 Antigravity 仍在使用代理隧道，保持隧道不断开。");
            }

            return new TunnelStopDecision(
                Allowed: false,
                ReasonMessage: "专用 Chrome 已关闭，面板保持共享 SSH 隧道待命，不会自动中断。");
        }

        if (!forceUserOverride && (isGeminiUsingProxy || isAntigravityUsingProxy))
        {
            var activeClients = isGeminiUsingProxy && isAntigravityUsingProxy
                ? "Google Gemini 与 Google Antigravity"
                : isGeminiUsingProxy ? "Google Gemini" : "Google Antigravity";

            return new TunnelStopDecision(
                Allowed: false,
                ReasonMessage: $"{activeClients} 仍开启了“使用代理”，为防止对话中断，请先关闭客户端代理开关再断开面板隧道。");
        }

        return new TunnelStopDecision(
            Allowed: true,
            ReasonMessage: "已满足安全断开条件，正在关闭面板建立的 SSH 隧道。");
    }

    /// <summary>
    /// 生成调用本机 OpenSSH 客户端建立本地 SOCKS5 隧道的参数列表。
    /// 使用 ClearAllForwardings=yes 防止用户 ~/.ssh/config 中已有相同 DynamicForward 导致端口重复绑定失败。
    /// </summary>
    public static IReadOnlyList<string> BuildSshTunnelArguments(string hostAlias, string bindHost, int bindPort)
    {
        if (string.IsNullOrWhiteSpace(hostAlias))
        {
            throw new ArgumentException("必须选择本机已有的 SSH 主机配置别名。", nameof(hostAlias));
        }

        var cleanHost = string.IsNullOrWhiteSpace(bindHost) ? "127.0.0.1" : bindHost.Trim();
        var port = bindPort is > 0 and <= 65535 ? bindPort : 1080;

        return new[]
        {
            "-N",
            "-o", "ClearAllForwardings=yes",
            "-o", "ExitOnForwardFailure=yes",
            "-o", "ServerAliveInterval=30",
            "-o", "ServerAliveCountMax=3",
            "-o", "BatchMode=yes",
            "-D", $"{cleanHost}:{port}",
            hostAlias.Trim()
        };
    }

    /// <summary>
    /// 启动面板托管的 SSH 隧道（若外部隧道已就绪则直接拒绝重复启动以复用现有连接）。
    /// </summary>
    public TunnelStopDecision StartPanelTunnel(
        string hostAlias,
        string bindHost,
        int bindPort,
        Socks5EndpointStatus currentSocksStatus)
    {
        if (currentSocksStatus == Socks5EndpointStatus.Ready && !HasPanelManagedProcess)
        {
            return new TunnelStopDecision(
                Allowed: false,
                ReasonMessage: $"检测到 {bindHost}:{bindPort} 已有可用的外部 SOCKS5 代理，直接复用现有连接，无需重复建立隧道。");
        }

        lock (_sync)
        {
            if (_managedSshProcess is { HasExited: false })
            {
                return new TunnelStopDecision(
                    Allowed: false,
                    ReasonMessage: $"面板 SSH 隧道（{_managedHostAlias}）已在运行中。");
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = "ssh",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };

            foreach (var arg in BuildSshTunnelArguments(hostAlias, bindHost, bindPort))
            {
                startInfo.ArgumentList.Add(arg);
            }

            var proc = new Process
            {
                StartInfo = startInfo,
                EnableRaisingEvents = true
            };

            proc.OutputDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                {
                    TunnelLogReceived?.Invoke(e.Data);
                }
            };

            proc.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                {
                    TunnelLogReceived?.Invoke(e.Data);
                }
            };

            proc.Exited += (_, _) =>
            {
                TunnelLogReceived?.Invoke($"SSH 隧道进程 ({hostAlias}) 已退出（退出码：{SafeGetExitCode(proc)}）。");
            };

            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            _managedSshProcess = proc;
            _managedHostAlias = hostAlias.Trim();
            TunnelLogReceived?.Invoke($"已启动本机 SSH 主机 [{_managedHostAlias}] 的本地动态转发 -> {bindHost}:{bindPort}");

            return new TunnelStopDecision(true, $"正在通过本机 SSH 配置 [{_managedHostAlias}] 建立隧道...");
        }
    }

    /// <summary>
    /// 请求停止面板自建隧道（严格遵循所有权与客户端活跃保护策略）。
    /// </summary>
    public TunnelStopDecision TryStopPanelTunnel(
        Socks5EndpointStatus currentSocksStatus,
        bool isTriggeredByDedicatedChromeClose,
        bool isGeminiUsingProxy,
        bool isAntigravityUsingProxy,
        bool forceUserOverride = false)
    {
        var ownership = DetermineOwnership(currentSocksStatus);
        var decision = EvaluateStopPolicy(
            ownership,
            isTriggeredByDedicatedChromeClose,
            isGeminiUsingProxy,
            isAntigravityUsingProxy,
            forceUserOverride);

        if (!decision.Allowed)
        {
            return decision;
        }

        StopManagedProcessInternal();
        return decision;
    }

    public void Dispose()
    {
        // 注意：Dispose 仅清理面板自身建立的 _managedSshProcess，绝不会触碰任何外部代理进程
        StopManagedProcessInternal();
    }

    private void StopManagedProcessInternal()
    {
        lock (_sync)
        {
            var proc = _managedSshProcess;
            _managedSshProcess = null;
            _managedHostAlias = null;

            if (proc == null)
            {
                return;
            }

            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(1500);
                }
            }
            catch
            {
                // 忽略已退出异常
            }
            finally
            {
                proc.Dispose();
            }
        }
    }

    private static int SafeGetExitCode(Process process)
    {
        try
        {
            return process.ExitCode;
        }
        catch
        {
            return -1;
        }
    }
}
