using System.Diagnostics;
using ProxiFyreWorkbench.Core.Models;

namespace ProxiFyreWorkbench.Core.Services;

/// <summary>
/// 专用代理 Chrome 管理服务：
/// 严格使用独立配置目录 %LOCALAPPDATA%\SshProxyTools\ChromeProxyProfile，
/// 注入 --proxy-server=socks5://... 与 --proxy-bypass-list=&lt;-loopback&gt;，
/// 绝不修改日常办公 Chrome 的配置或系统代理，并能精确区分“专用 Chrome”与“日常办公 Chrome”进程。
/// </summary>
public sealed class DedicatedChromeService
{
    public const string LoopbackBypassToken = "<-loopback>";
    public const string DefaultAccountAdminUrl = "http://127.0.0.1:18318/";

    /// <summary>
    /// 生成专用 Chrome 启动参数列表（保证 &lt;-loopback&gt; 绝不省略）。
    /// </summary>
    public static IReadOnlyList<string> BuildArgumentList(
        string profileDirectory,
        string socks5Endpoint,
        string? targetUrl = null)
    {
        if (string.IsNullOrWhiteSpace(profileDirectory))
        {
            throw new ArgumentException("专用 Chrome 独立配置目录不能为空。", nameof(profileDirectory));
        }

        var endpoint = string.IsNullOrWhiteSpace(socks5Endpoint) ? "127.0.0.1:1080" : socks5Endpoint.Trim();
        var url = string.IsNullOrWhiteSpace(targetUrl) ? DefaultAccountAdminUrl : targetUrl.Trim();
        var normalizedProfile = Path.GetFullPath(Environment.ExpandEnvironmentVariables(profileDirectory.Trim().Trim('"')));

        return new[]
        {
            $"--user-data-dir={normalizedProfile}",
            $"--proxy-server=socks5://{endpoint}",
            $"--proxy-bypass-list={LoopbackBypassToken}",
            "--no-first-run",
            "--new-window",
            url
        };
    }

    /// <summary>
    /// 生成供界面预览及命令调用使用的标准引用参数字符串（与需求说明严格一致）。
    /// </summary>
    public static string BuildCommandLineString(
        string profileDirectory,
        string socks5Endpoint,
        string? targetUrl = null)
    {
        var endpoint = string.IsNullOrWhiteSpace(socks5Endpoint) ? "127.0.0.1:1080" : socks5Endpoint.Trim();
        var url = string.IsNullOrWhiteSpace(targetUrl) ? DefaultAccountAdminUrl : targetUrl.Trim();
        var normalizedProfile = Path.GetFullPath(Environment.ExpandEnvironmentVariables(profileDirectory.Trim().Trim('"')));

        return $"--user-data-dir=\"{normalizedProfile}\" --proxy-server=socks5://{endpoint} --proxy-bypass-list={LoopbackBypassToken} --no-first-run --new-window \"{url}\"";
    }

    /// <summary>
    /// 从当前进程快照中精确分离“专用 Chrome 进程组”与“日常办公 Chrome 进程组”。
    /// </summary>
    public static ChromeProcessClassification ClassifyRunningChromeProcesses(
        IEnumerable<ProcessNodeInfo> processes,
        string dedicatedProfileDirectory)
    {
        var normalizedProfile = NormalizeForComparison(dedicatedProfileDirectory);
        var chromeProcs = processes
            .Where(p => p.ProcessName.Equals("chrome", StringComparison.OrdinalIgnoreCase)
                        || p.ProcessName.Equals("chrome.exe", StringComparison.OrdinalIgnoreCase)
                        || (p.ExecutablePath != null && Path.GetFileName(p.ExecutablePath).Equals("chrome.exe", StringComparison.OrdinalIgnoreCase)))
            .ToList();

        var dedicatedPids = new HashSet<int>();
        var officePids = new HashSet<int>();

        if (chromeProcs.Count == 0)
        {
            return new ChromeProcessClassification(dedicatedPids, officePids);
        }

        // 第一轮：根据命令行中包含专用 --user-data-dir 路径定位所有直接属于专用实例的进程（主进程及各子进程都会携带 --user-data-dir）
        foreach (var proc in chromeProcs)
        {
            if (!string.IsNullOrWhiteSpace(proc.CommandLine)
                && NormalizeForComparison(proc.CommandLine).Contains(normalizedProfile, StringComparison.OrdinalIgnoreCase))
            {
                dedicatedPids.Add(proc.ProcessId);
            }
        }

        // 第二轮：沿父进程链传递归属（防止个别沙箱辅助进程命令行未完全读取）
        bool added;
        do
        {
            added = false;
            foreach (var proc in chromeProcs)
            {
                if (!dedicatedPids.Contains(proc.ProcessId) && dedicatedPids.Contains(proc.ParentProcessId))
                {
                    dedicatedPids.Add(proc.ProcessId);
                    added = true;
                }
            }
        } while (added);

        foreach (var proc in chromeProcs)
        {
            if (!dedicatedPids.Contains(proc.ProcessId))
            {
                officePids.Add(proc.ProcessId);
            }
        }

        return new ChromeProcessClassification(dedicatedPids, officePids);
    }

    /// <summary>
    /// 启动专用 Chrome 独立窗口（不加入父进程退出强杀 Job Object，保证面板与浏览器互不拖累）。
    /// </summary>
    public Process LaunchDedicatedWindow(
        string chromeExecutablePath,
        string profileDirectory,
        string socks5Endpoint,
        string? targetUrl = null)
    {
        if (string.IsNullOrWhiteSpace(chromeExecutablePath) || !File.Exists(chromeExecutablePath))
        {
            throw new FileNotFoundException("未找到本机 Google Chrome 可执行文件。", chromeExecutablePath);
        }

        var normalizedProfile = Path.GetFullPath(Environment.ExpandEnvironmentVariables(profileDirectory));
        Directory.CreateDirectory(normalizedProfile);

        var startInfo = new ProcessStartInfo
        {
            FileName = chromeExecutablePath,
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(chromeExecutablePath) ?? AppContext.BaseDirectory
        };

        foreach (var arg in BuildArgumentList(normalizedProfile, socks5Endpoint, targetUrl))
        {
            startInfo.ArgumentList.Add(arg);
        }

        var process = Process.Start(startInfo);
        if (process == null)
        {
            throw new InvalidOperationException("启动专用 Chrome 进程失败。");
        }

        return process;
    }

    private static string NormalizeForComparison(string text)
        => text.Replace('/', '\\').TrimEnd('\\');
}

/// <summary>
/// Chrome 进程归属分类结果。
/// </summary>
public sealed record ChromeProcessClassification(
    IReadOnlySet<int> DedicatedChromePids,
    IReadOnlySet<int> OfficeChromePids)
{
    public bool IsDedicatedRunning => DedicatedChromePids.Count > 0;
    public bool IsOfficeChromeRunning => OfficeChromePids.Count > 0;
}
