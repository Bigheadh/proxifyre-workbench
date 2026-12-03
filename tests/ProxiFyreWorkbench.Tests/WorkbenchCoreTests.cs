using System.Net;
using System.Net.Sockets;
using System.Text;
using ProxiFyreWorkbench.Core.Models;
using ProxiFyreWorkbench.Core.Services;
using Xunit;

namespace ProxiFyreWorkbench.Tests;

/// <summary>
/// 覆盖核心分流规则、专用 Chrome 启动契约、诚实连接观测机、SOCKS5 协议握手与 SSH 隧道保护的完整单元测试。
/// </summary>
public sealed class WorkbenchCoreTests
{
    [Fact]
    public void DedicatedChrome_BuildsExactRequiredArguments_IncludingLoopbackBypassAndIsolatedProfile()
    {
        var fakeLocalAppData = Path.Combine(Path.GetTempPath(), "pfwb-test-localappdata");
        var profileDir = WorkbenchPaths.GetDedicatedChromeProfileDirectory(fakeLocalAppData);

        Assert.EndsWith(Path.Combine("SshProxyTools", "ChromeProxyProfile"), profileDir);

        var cmdLine = DedicatedChromeService.BuildCommandLineString(profileDir, "127.0.0.1:1080", "http://127.0.0.1:18318/");

        Assert.Contains($"--user-data-dir=\"{Path.GetFullPath(profileDir)}\"", cmdLine);
        Assert.Contains("--proxy-server=socks5://127.0.0.1:1080", cmdLine);
        Assert.Contains("--proxy-bypass-list=<-loopback>", cmdLine);
        Assert.Contains("--no-first-run", cmdLine);
        Assert.Contains("--new-window", cmdLine);
        Assert.Contains("\"http://127.0.0.1:18318/\"", cmdLine);
    }

    [Fact]
    public void DedicatedChrome_ClassifiesDedicatedWindowSeparatelyFromOfficeIntranetChrome()
    {
        const string dedicatedProfile = @"C:\Users\Alice\AppData\Local\SshProxyTools\ChromeProxyProfile";
        var processes = new List<ProcessNodeInfo>
        {
            // 日常办公 Chrome 主进程与渲染子进程
            new(1001, 600, "chrome.exe", @"C:\Program Files\Google\Chrome\Application\chrome.exe",
                "\"C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe\" --profile-directory=Default"),
            new(1002, 1001, "chrome.exe", @"C:\Program Files\Google\Chrome\Application\chrome.exe",
                "\"C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe\" --type=renderer"),

            // 专用代理 Chrome 主进程与网络服务子进程
            new(2001, 800, "chrome.exe", @"C:\Program Files\Google\Chrome\Application\chrome.exe",
                $"\"C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe\" --user-data-dir=\"{dedicatedProfile}\" --proxy-server=socks5://127.0.0.1:1080 --proxy-bypass-list=<-loopback>"),
            new(2002, 2001, "chrome.exe", @"C:\Program Files\Google\Chrome\Application\chrome.exe",
                "\"C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe\" --type=utility --utility-sub-type=network.mojom.NetworkService")
        };

        var classification = DedicatedChromeService.ClassifyRunningChromeProcesses(processes, dedicatedProfile);

        Assert.True(classification.IsDedicatedRunning);
        Assert.True(classification.IsOfficeChromeRunning);
        Assert.Contains(2001, classification.DedicatedChromePids);
        Assert.Contains(2002, classification.DedicatedChromePids);
        Assert.DoesNotContain(1001, classification.DedicatedChromePids);
        Assert.Contains(1001, classification.OfficeChromePids);
        Assert.Contains(1002, classification.OfficeChromePids);
    }

    [Fact]
    public void AppRulePathResolver_UsesFullDirectoryAndFullChildPaths_NeverBareNamesOrSharedBinaries()
    {
        var resolver = new AppRulePathResolver();
        const string antigravityMain = @"C:\Users\Alice\AppData\Local\Programs\Antigravity\Antigravity.exe";
        const string exclusiveHelper = @"C:\Users\Alice\AppData\Local\Antigravity\servers\language_server_windows_x64.exe";
        const string unrelatedSameNameHelper = @"C:\Users\Alice\AppData\Local\Programs\Windsurf\language_server_windows_x64.exe";

        var processes = new List<ProcessNodeInfo>
        {
            new(3000, 500, "Antigravity.exe", antigravityMain),
            // 位于外部应用专属目录的子进程 -> 应按完整路径纳入
            new(3001, 3000, "language_server_windows_x64.exe", exclusiveHelper),
            // 客户端调起的系统终端、SSH、浏览器或全局 Node -> 绝不能纳入规则
            new(3002, 3000, "cmd.exe", @"C:\Windows\System32\cmd.exe"),
            new(3003, 3000, "chrome.exe", @"C:\Program Files\Google\Chrome\Application\chrome.exe"),
            new(3004, 3000, "node.exe", @"C:\Program Files\nodejs\node.exe"),
            // 其他软件（如 Windsurf）的同名进程 -> 绝不能纳入
            new(4000, 500, "language_server_windows_x64.exe", unrelatedSameNameHelper)
        };

        var resolved = resolver.Resolve(ManagedClientKind.Antigravity, antigravityMain, null, processes);

        Assert.Contains(@"C:\Users\Alice\AppData\Local\Programs\Antigravity\", resolved.ProxiFyrePatterns);
        Assert.Contains(exclusiveHelper, resolved.ProxiFyrePatterns);
        Assert.All(resolved.ProxiFyrePatterns, p => Assert.Contains(@"\", p));
        Assert.DoesNotContain("language_server_windows_x64.exe", resolved.ProxiFyrePatterns);
        Assert.DoesNotContain(unrelatedSameNameHelper, resolved.ProxiFyrePatterns);
        Assert.DoesNotContain(resolved.ProxiFyrePatterns, p => p.Contains("chrome.exe", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(resolved.ProxiFyrePatterns, p => p.Contains("nodejs", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void AppRulePathResolver_SharedDirectoryInstall_MatchesExactExeOnly_NotEntireSharedFolder()
    {
        var resolver = new AppRulePathResolver();
        const string sharedDirGemini = @"D:\PortableTools\Gemini.exe";

        var resolved = resolver.Resolve(ManagedClientKind.Gemini, sharedDirGemini, null, null);

        Assert.Single(resolved.ProxiFyrePatterns);
        Assert.Equal(@"D:\PortableTools\Gemini.exe", resolved.ProxiFyrePatterns[0]);
        Assert.Null(resolved.DedicatedInstallRoot);
    }

    [Fact]
    public void ProxiFyreConfigBuilder_EnforcesIndependentClientSwitchesAndBrowserExclusions()
    {
        var settings = new WorkbenchSettings
        {
            Socks5Host = "127.0.0.1",
            Socks5Port = 1080,
            Gemini = { ProxyEnabled = true },
            Antigravity = { ProxyEnabled = false }
        };

        var builder = new ProxiFyreConfigBuilder();
        var doc = builder.Build(
            settings,
            new[] { @"C:\Users\Alice\AppData\Local\Google\Gemini\" },
            new[] { @"C:\Users\Alice\AppData\Local\Programs\Antigravity\" });

        var geminiRule = doc.Proxies.Single(r => r.Id == ProxiFyreConfigBuilder.GeminiRuleId);
        var agyRule = doc.Proxies.Single(r => r.Id == ProxiFyreConfigBuilder.AntigravityRuleId);

        Assert.True(geminiRule.Enabled);
        Assert.False(agyRule.Enabled);
        Assert.Contains("chrome.exe", doc.Excludes);
        Assert.Contains("msedge.exe", doc.Excludes);
        Assert.Contains("ssh.exe", doc.Excludes);

        // 验证禁止添加裸进程名或 chrome.exe
        doc.Proxies[0].AppNames.Add("chrome.exe");
        Assert.Throws<InvalidOperationException>(() => ProxiFyreConfigBuilder.ValidateSafetyInvariants(doc));
    }

    [Fact]
    public void ConnectionObservationTracker_DistinguishesRuleEnabledFromTrafficObserved()
    {
        var tracker = new ConnectionObservationTracker();
        var geminiPatterns = new[] { @"C:\Users\Alice\AppData\Local\Google\Gemini\" };
        var agyPatterns = new[] { @"C:\Users\Alice\AppData\Local\Programs\Antigravity\" };
        var geminiPids = new HashSet<int> { 5100 };
        var agyPids = new HashSet<int> { 6100, 6101 }; // 6101 为 language_server 子进程

        var tcpTable = new List<TcpConnectionRecord>
        {
            new("192.168.1.20", 54901, "142.250.72.10", 443, OwningPid: 6101, IsEstablished: true)
        };
        var udpTable = Array.Empty<UdpEndpointRecord>();

        tracker.ProcessEngineLogLine("Local IPv4 TCP proxy for 127.0.0.1:1080 is listening port: 51001", geminiPatterns, agyPatterns, geminiPids, agyPids, tcpTable, udpTable);
        tracker.ProcessEngineLogLine(@"Successfully associated C:\Users\Alice\AppData\Local\Google\Gemini\ to 127.0.0.1:1080 SOCKS5 proxy!", geminiPatterns, agyPatterns, geminiPids, agyPids, tcpTable, udpTable);
        tracker.ProcessEngineLogLine("Local IPv4 TCP proxy for 127.0.0.1:1080 is listening port: 51002", geminiPatterns, agyPatterns, geminiPids, agyPids, tcpTable, udpTable);
        tracker.ProcessEngineLogLine(@"Successfully associated C:\Users\Alice\AppData\Local\Programs\Antigravity\ to 127.0.0.1:1080 SOCKS5 proxy!", geminiPatterns, agyPatterns, geminiPids, agyPids, tcpTable, udpTable);
        tracker.ProcessEngineLogLine("ProxiFyre Service is running...", geminiPatterns, agyPatterns, geminiPids, agyPids, tcpTable, udpTable);

        // 此时两条规则均已装载，但尚未发生任何流量转发 -> 绝不能显示 TrafficObserved！
        Assert.Equal(
            ClientProxyState.RuleEnabled,
            tracker.EvaluateClientProxyState(ManagedClientKind.Gemini, true, true, Socks5EndpointStatus.Ready, true));
        Assert.Equal(
            ClientProxyState.RuleEnabled,
            tracker.EvaluateClientProxyState(ManagedClientKind.Antigravity, true, true, Socks5EndpointStatus.Ready, true));

        // Antigravity 的子进程 6101 (源端口 54901) 产生了真实转发日志
        tracker.ProcessEngineLogLine("Redirecting TCP: 192.168.1.20 : 54901 -> 142.250.72.10 : 443", geminiPatterns, agyPatterns, geminiPids, agyPids, tcpTable, udpTable);

        Assert.Equal(
            ClientProxyState.TrafficObserved,
            tracker.EvaluateClientProxyState(ManagedClientKind.Antigravity, true, true, Socks5EndpointStatus.Ready, true));
        // Gemini 仍未发包，必须保持 RuleEnabled！
        Assert.Equal(
            ClientProxyState.RuleEnabled,
            tracker.EvaluateClientProxyState(ManagedClientKind.Gemini, true, true, Socks5EndpointStatus.Ready, true));
    }

    [Fact]
    public async Task Socks5HealthProbe_VerifiesRealSocks5Handshake_AndRejectsNonSocksPort()
    {
        var probe = new Socks5HealthProbe();

        // 1. 模拟真实 SOCKS5 服务端握手
        using var socksListener = new TcpListener(IPAddress.Loopback, 0);
        socksListener.Start();
        var socksPort = ((IPEndPoint)socksListener.LocalEndpoint).Port;
        var socksServerTask = Task.Run(async () =>
        {
            using var client = await socksListener.AcceptTcpClientAsync();
            var stream = client.GetStream();
            var buf = new byte[16];
            _ = await stream.ReadAsync(buf);
            await stream.WriteAsync(new byte[] { 0x05, 0x00 });
        });

        var readyResult = await probe.ProbeAsync("127.0.0.1", socksPort);
        await socksServerTask;
        Assert.Equal(Socks5EndpointStatus.Ready, readyResult.Status);

        // 2. 模拟普通 HTTP 端口（非 SOCKS5） -> 绝不能假装就绪
        using var httpListener = new TcpListener(IPAddress.Loopback, 0);
        httpListener.Start();
        var httpPort = ((IPEndPoint)httpListener.LocalEndpoint).Port;
        var httpServerTask = Task.Run(async () =>
        {
            using var client = await httpListener.AcceptTcpClientAsync();
            var stream = client.GetStream();
            var buf = new byte[16];
            _ = await stream.ReadAsync(buf);
            await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 400 Bad Request\r\n\r\n"));
        });

        var mismatchResult = await probe.ProbeAsync("127.0.0.1", httpPort);
        await httpServerTask;
        Assert.Equal(Socks5EndpointStatus.ProtocolMismatch, mismatchResult.Status);
    }

    [Fact]
    public void TunnelLifecycleCoordinator_NeverClosesExternalTunnel_AndKeepsTunnelAliveWhenChromeCloses()
    {
        // 外部隧道：无论何种触发条件，面板绝不能关闭
        var externalDecision = TunnelLifecycleCoordinator.EvaluateStopPolicy(
            TunnelOwnership.External,
            isTriggeredByDedicatedChromeClose: false,
            isGeminiUsingProxy: false,
            isAntigravityUsingProxy: false,
            forceUserOverride: true);
        Assert.False(externalDecision.Allowed);

        // 面板自建隧道：关闭专用 Chrome 时，Gemini 与 Antigravity 仍在使用 -> 绝不断开
        var chromeCloseDecision = TunnelLifecycleCoordinator.EvaluateStopPolicy(
            TunnelOwnership.PanelManaged,
            isTriggeredByDedicatedChromeClose: true,
            isGeminiUsingProxy: true,
            isAntigravityUsingProxy: true);
        Assert.False(chromeCloseDecision.Allowed);

        // 面板自建隧道：用户尝试断开但客户端仍在使用 -> 默认保护拒绝断开
        var manualWhileBusy = TunnelLifecycleCoordinator.EvaluateStopPolicy(
            TunnelOwnership.PanelManaged,
            isTriggeredByDedicatedChromeClose: false,
            isGeminiUsingProxy: true,
            isAntigravityUsingProxy: false);
        Assert.False(manualWhileBusy.Allowed);

        // 面板自建隧道：无客户端依赖且用户主动断开 -> 允许断开
        var cleanManualStop = TunnelLifecycleCoordinator.EvaluateStopPolicy(
            TunnelOwnership.PanelManaged,
            isTriggeredByDedicatedChromeClose: false,
            isGeminiUsingProxy: false,
            isAntigravityUsingProxy: false);
        Assert.True(cleanManualStop.Allowed);
    }

    [Fact]
    public void SshConfigReader_ParsesAliasesAndIncludes_SkippingWildcards()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"pfwb-ssh-test-{Guid.NewGuid():N}");
        var subDir = Path.Combine(tempRoot, "conf.d");
        Directory.CreateDirectory(subDir);

        try
        {
            File.WriteAllText(Path.Combine(subDir, "extra.conf"), """
                Host tokyo-tunnel
                    HostName 203.0.113.20
                    User devops
                    Port 2222
                """);

            var mainConfig = Path.Combine(tempRoot, "config");
            File.WriteAllText(mainConfig, """
                Include conf.d/*.conf

                Host *
                    ServerAliveInterval 60

                Host hk-gateway sg-backup
                    HostName 198.51.100.8
                    User alice
                    DynamicForward 127.0.0.1:1080
                """);

            var reader = new SshConfigReader();
            var hosts = reader.LoadUserHosts(mainConfig);

            Assert.Equal(3, hosts.Count);
            Assert.Contains(hosts, h => h.Alias == "tokyo-tunnel" && h.Port == 2222 && h.User == "devops");
            Assert.Contains(hosts, h => h.Alias == "hk-gateway" && h.HostName == "198.51.100.8");
            Assert.Contains(hosts, h => h.Alias == "sg-backup");
            Assert.DoesNotContain(hosts, h => h.Alias == "*");
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }
}
