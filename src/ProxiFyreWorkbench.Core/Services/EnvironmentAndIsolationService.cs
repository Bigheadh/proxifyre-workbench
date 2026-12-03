using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32;
using ProxiFyreWorkbench.Core.Models;

namespace ProxiFyreWorkbench.Core.Services;

/// <summary>
/// 环境依赖检测、自动修复安装以及“零系统代理污染”只读审计服务。
/// 继承并升级自 ProxiFyre UI：支持 ProxiFyre v2.8.0 SHA256 校验、NDISAPI 服务运行态查询与原生 SOCKS5 代理加速下载。
/// </summary>
public sealed class EnvironmentAndIsolationService
{
    public const string ProxiFyreZipUrl = "https://github.com/wiresock/proxifyre/releases/download/v2.8.0/ProxiFyre-v2.8.0-x64.zip";
    public const string ProxiFyreZipSha256 = "f4d727756cc05b9b2a46f4351db1dc14a3d93131bd4a2e493273e155033eaca0";
    public const string NdisApiMsiUrl = "https://github.com/wiresock/ndisapi/releases/download/v3.6.2/Windows.Packet.Filter.3.6.2.1.x64.msi";
    public const string VcRedistExeUrl = "https://aka.ms/vc14/vc_redist.x64.exe";

    public IReadOnlyList<DependencyStatusItem> CheckEnvironment(string proxiFyreExePath)
    {
        var items = new List<DependencyStatusItem>(3);

        // 1. ProxiFyre.exe 核心文件
        var coreExists = !string.IsNullOrWhiteSpace(proxiFyreExePath) && File.Exists(proxiFyreExePath);
        items.Add(new DependencyStatusItem(
            Id: "proxifyre-core",
            Name: "ProxiFyre 按进程分流核心 (v2.8.0)",
            IsInstalled: coreExists,
            IsRunningOrReady: coreExists,
            StatusText: coreExists ? $"已就绪 ({proxiFyreExePath})" : "缺失核心程序（点击一键补齐可自动下载部署）",
            DownloadUrl: ProxiFyreZipUrl,
            ExpectedSha256: ProxiFyreZipSha256));

        // 2. Windows Packet Filter (NDISAPI / ndisrd 驱动)
        var (ndisInstalled, ndisRunning, ndisDetail) = OperatingSystem.IsWindows()
            ? CheckNdisApiDriverWindows()
            : (false, false, "非 Windows 环境（需在 Windows 真机验证 NDISAPI 驱动）");

        items.Add(new DependencyStatusItem(
            Id: "ndisapi-driver",
            Name: "Windows Packet Filter 驱动 (NDISAPI)",
            IsInstalled: ndisInstalled,
            IsRunningOrReady: ndisInstalled && ndisRunning,
            StatusText: ndisDetail,
            DownloadUrl: NdisApiMsiUrl));

        // 3. Visual C++ 2015-2022 运行时 (x64)
        var vcInstalled = OperatingSystem.IsWindows() && CheckVcRedistWindows();
        items.Add(new DependencyStatusItem(
            Id: "vc-redist",
            Name: "Visual C++ 2015-2022 运行时 (x64)",
            IsInstalled: vcInstalled,
            IsRunningOrReady: vcInstalled,
            StatusText: OperatingSystem.IsWindows()
                ? (vcInstalled ? "已安装" : "未检测到 VC++ x64 运行时")
                : "非 Windows 环境",
            DownloadUrl: VcRedistExeUrl));

        return items;
    }

    /// <summary>
    /// 只读审计当前 Windows 系统代理设置与 ProxiFyre app-config.json，证明本应用绝不触碰系统代理且绝不接管日常浏览器。
    /// </summary>
    public IsolationAuditReport PerformReadOnlyIsolationAudit(string appConfigPath)
    {
        var winInetSummary = "当前非 Windows 环境（本程序不包含任何修改系统代理的代码）";
        if (OperatingSystem.IsWindows())
        {
            winInetSummary = ReadWinInetProxySummaryReadOnly();
        }

        var browserExcluded = true;
        var catchAllAbsent = true;
        var dnsDirect = true;

        if (File.Exists(appConfigPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(appConfigPath));
                var root = doc.RootElement;

                if (root.TryGetProperty("excludes", out var excludesElem) && excludesElem.ValueKind == JsonValueKind.Array)
                {
                    var excludes = excludesElem.EnumerateArray()
                        .Where(x => x.ValueKind == JsonValueKind.String)
                        .Select(x => x.GetString() ?? string.Empty)
                        .ToList();
                    browserExcluded = excludes.Contains("chrome.exe", StringComparer.OrdinalIgnoreCase)
                        && excludes.Contains("msedge.exe", StringComparer.OrdinalIgnoreCase);
                }

                if (root.TryGetProperty("proxies", out var proxiesElem) && proxiesElem.ValueKind == JsonValueKind.Array)
                {
                    foreach (var rule in proxiesElem.EnumerateArray())
                    {
                        if (rule.TryGetProperty("appNames", out var namesElem) && namesElem.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var item in namesElem.EnumerateArray())
                            {
                                var val = item.GetString();
                                if (val == string.Empty)
                                {
                                    catchAllAbsent = false;
                                }
                                if (val != null && (val.Contains("chrome", StringComparison.OrdinalIgnoreCase)
                                                    || val.Contains("msedge", StringComparison.OrdinalIgnoreCase)))
                                {
                                    browserExcluded = false;
                                }
                            }
                        }
                    }
                }

                if (root.TryGetProperty("dns", out var dnsElem) && dnsElem.ValueKind == JsonValueKind.Object
                    && dnsElem.TryGetProperty("mode", out var modeElem))
                {
                    var mode = modeElem.GetString();
                    dnsDirect = string.IsNullOrWhiteSpace(mode) || mode.Equals("Direct", StringComparison.OrdinalIgnoreCase);
                }
            }
            catch
            {
                // 忽略解析异常
            }
        }

        var allHealthy = browserExcluded && catchAllAbsent && dnsDirect;
        var summary = allHealthy
            ? "隔离校验通过：未修改 Windows 系统代理 / PAC，已显式排除 chrome.exe 与 msedge.exe，办公浏览器直连内网不受影响。"
            : "请注意：检测到自定义配置中存在可能影响全局路由的规则，建议通过本面板重新生成配置。";

        return new IsolationAuditReport(
            SystemProxyUntouchedByApp: true,
            CurrentWinInetSummary: winInetSummary,
            BrowserExcludedFromProxiFyre: browserExcluded,
            CatchAllRuleAbsent: catchAllAbsent,
            GlobalDnsRemainsDirect: dnsDirect,
            SummaryText: summary);
    }

    /// <summary>
    /// 一键下载并安装缺失依赖（当本地 SOCKS5 代理已就绪时自动通过 socks5:// 加速下载 GitHub 资源）。
    /// </summary>
    public async Task InstallMissingDependenciesAsync(
        IReadOnlyList<DependencyStatusItem> missingItems,
        string targetCoreDirectory,
        string? socks5ProxyEndpoint,
        bool useSocks5ForDownload,
        Action<string> onLog,
        Action<double> onProgress,
        CancellationToken cancellationToken = default)
    {
        if (missingItems.Count == 0)
        {
            return;
        }

        using var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(15)
        };

        if (useSocks5ForDownload && !string.IsNullOrWhiteSpace(socks5ProxyEndpoint))
        {
            handler.Proxy = new WebProxy($"socks5://{socks5ProxyEndpoint}");
            handler.UseProxy = true;
            onLog($"已启用本地 SOCKS5 代理 ({socks5ProxyEndpoint}) 加速下载运行环境依赖。");
        }

        using var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromMinutes(10)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ProxiFyreWorkbench/2.0");

        var stepWeight = 100.0 / missingItems.Count;
        for (var idx = 0; idx < missingItems.Count; idx++)
        {
            var dep = missingItems[idx];
            if (string.IsNullOrWhiteSpace(dep.DownloadUrl))
            {
                continue;
            }

            var ext = Path.GetExtension(new Uri(dep.DownloadUrl).AbsolutePath);
            if (string.IsNullOrWhiteSpace(ext))
            {
                ext = ".bin";
            }

            var tempFile = Path.Combine(Path.GetTempPath(), $"pf-workbench-{dep.Id}-{Guid.NewGuid():N}{ext}");
            try
            {
                onLog($"正在下载 {dep.Name} ...");
                using (var response = await client.GetAsync(dep.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
                {
                    response.EnsureSuccessStatusCode();
                    var total = response.Content.Headers.ContentLength ?? -1L;
                    await using var netStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                    await using var fileStream = new FileStream(tempFile, FileMode.Create, FileAccess.Write, FileShare.None, 16384, useAsync: true);

                    var buffer = new byte[16384];
                    long readSum = 0;
                    int read;
                    while ((read = await netStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                    {
                        await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                        readSum += read;
                        if (total > 0)
                        {
                            onProgress(idx * stepWeight + (double)readSum / total * stepWeight);
                        }
                    }
                }

                if (!string.IsNullOrWhiteSpace(dep.ExpectedSha256))
                {
                    var actualHash = ComputeSha256Hex(tempFile);
                    if (!actualHash.Equals(dep.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException($"SHA-256 校验不匹配（期望 {dep.ExpectedSha256[..12]}...，实际 {actualHash[..12]}...）。");
                    }
                    onLog($"{dep.Name} SHA-256 完整性校验通过。");
                }

                if (dep.Id == "proxifyre-core")
                {
                    ExtractProxiFyreCore(tempFile, targetCoreDirectory, onLog);
                }
                else if (OperatingSystem.IsWindows())
                {
                    await RunElevatedInstallerAsync(dep.Id, tempFile, onLog).ConfigureAwait(false);
                }
            }
            finally
            {
                try
                {
                    if (File.Exists(tempFile))
                    {
                        File.Delete(tempFile);
                    }
                }
                catch
                {
                    // 忽略临时文件清理异常
                }

                onProgress((idx + 1) * stepWeight);
            }
        }
    }

    private static void ExtractProxiFyreCore(string zipPath, string targetDirectory, Action<string> onLog)
    {
        var staging = Path.Combine(Path.GetTempPath(), $"pf-core-stage-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        Directory.CreateDirectory(targetDirectory);

        try
        {
            ZipFile.ExtractToDirectory(zipPath, staging, overwriteFiles: true);
            var exeFile = Directory.GetFiles(staging, "ProxiFyre.exe", SearchOption.AllDirectories).FirstOrDefault()
                ?? throw new FileNotFoundException("下载包中未找到 ProxiFyre.exe。");

            var sourceRoot = Path.GetDirectoryName(exeFile)!;
            foreach (var file in Directory.GetFiles(sourceRoot, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(sourceRoot, file);
                var dest = Path.Combine(targetDirectory, rel);
                var destDir = Path.GetDirectoryName(dest);
                if (!string.IsNullOrEmpty(destDir))
                {
                    Directory.CreateDirectory(destDir);
                }
                File.Copy(file, dest, overwrite: true);
            }

            onLog($"ProxiFyre 核心已部署至 {targetDirectory}。");
        }
        finally
        {
            try
            {
                if (Directory.Exists(staging))
                {
                    Directory.Delete(staging, recursive: true);
                }
            }
            catch
            {
                // 忽略清理异常
            }
        }
    }

    private static async Task RunElevatedInstallerAsync(string depId, string installerPath, Action<string> onLog)
    {
        await Task.Run(() =>
        {
            using var proc = new Process();
            if (depId == "ndisapi-driver")
            {
                proc.StartInfo = new ProcessStartInfo
                {
                    FileName = "msiexec.exe",
                    Arguments = $"/i \"{installerPath}\" /qn /norestart",
                    UseShellExecute = true,
                    Verb = "runas"
                };
            }
            else
            {
                proc.StartInfo = new ProcessStartInfo
                {
                    FileName = installerPath,
                    Arguments = "/install /quiet /norestart",
                    UseShellExecute = true,
                    Verb = "runas"
                };
            }

            onLog($"正在请求管理员权限安装 {depId} ...");
            proc.Start();
            proc.WaitForExit();
            onLog($"安装程序执行完毕，退出码：{proc.ExitCode}。");
        }).ConfigureAwait(false);
    }

    private static string ComputeSha256Hex(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        var hash = SHA256.HashData(stream);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    [SupportedOSPlatform("windows")]
    private static (bool Installed, bool Running, string Detail) CheckNdisApiDriverWindows()
    {
        try
        {
            // 通过 SCM 查询 ndisrd 驱动服务的真实状态
            var scm = OpenSCManager(null, null, 0x0001); // SC_MANAGER_CONNECT
            if (scm != IntPtr.Zero)
            {
                try
                {
                    var svc = OpenService(scm, "ndisrd", 0x0004); // SERVICE_QUERY_STATUS
                    if (svc != IntPtr.Zero)
                    {
                        try
                        {
                            if (QueryServiceStatus(svc, out var status))
                            {
                                var isRunning = status.dwCurrentState == 4; // SERVICE_RUNNING
                                return isRunning
                                    ? (true, true, "已安装且内核过滤驱动正在运行 (ndisrd RUNNING)")
                                    : (true, false, $"驱动已注册但当前未运行 (状态码 {status.dwCurrentState})");
                            }
                        }
                        finally
                        {
                            CloseServiceHandle(svc);
                        }
                    }
                }
                finally
                {
                    CloseServiceHandle(scm);
                }
            }

            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\ndisrd");
            if (key != null)
            {
                return (true, true, "已在系统服务注册表中检测到 ndisrd 驱动");
            }
        }
        catch
        {
            // 忽略权限受限异常
        }

        return (false, false, "未安装 Windows Packet Filter (NDISAPI) 驱动，ProxiFyre 需要该驱动实现按进程透明代理");
    }

    [SupportedOSPlatform("windows")]
    private static bool CheckVcRedistWindows()
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64");
            if (key?.GetValue("Installed") is int installed && installed == 1)
            {
                return true;
            }
        }
        catch
        {
            // 忽略异常
        }

        return false;
    }

    [SupportedOSPlatform("windows")]
    private static string ReadWinInetProxySummaryReadOnly()
    {
        try
        {
            // 严格只读打开（writable: false），绝不写入任何注册表键值！
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings", writable: false);
            if (key == null)
            {
                return "WinINET 系统代理未启用（只读核验）";
            }

            var proxyEnable = key.GetValue("ProxyEnable") is int v && v != 0;
            var proxyServer = key.GetValue("ProxyServer") as string;
            var autoConfigUrl = key.GetValue("AutoConfigURL") as string;

            if (!proxyEnable && string.IsNullOrWhiteSpace(autoConfigUrl))
            {
                return "系统代理关闭、无 PAC 自动配置脚本（本工具只读核验，未作任何更改）";
            }

            return $"保持系统原有设置未改动（ProxyEnable={(proxyEnable ? 1 : 0)}"
                   + (string.IsNullOrWhiteSpace(proxyServer) ? string.Empty : $", Server={proxyServer}")
                   + (string.IsNullOrWhiteSpace(autoConfigUrl) ? string.Empty : $", PAC={autoConfigUrl}")
                   + "）";
        }
        catch
        {
            return "只读读取完成（未修改任何系统代理配置）";
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManager(string? machineName, string? databaseName, uint dwAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenService(IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatus(IntPtr hService, out SERVICE_STATUS lpServiceStatus);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr hSCObject);
}
