using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32;
using ProxiFyreWorkbench.Core.Models;

namespace ProxiFyreWorkbench.Core.Services;

/// <summary>
/// 纯托管二进制解析 Windows .lnk 快捷方式的目标可执行文件路径（遵循 MS-SHLLINK 规范，无需依赖 COM 组件）。
/// </summary>
public static class ShellLinkReader
{
    public static string? TryReadTargetPath(string lnkFilePath)
    {
        try
        {
            if (!File.Exists(lnkFilePath))
            {
                return null;
            }

            var bytes = File.ReadAllBytes(lnkFilePath);
            if (bytes.Length < 76 || BitConverter.ToInt32(bytes, 0) != 0x0000004C)
            {
                return null;
            }

            var linkFlags = BitConverter.ToUInt32(bytes, 0x14);
            var hasLinkTargetIdList = (linkFlags & 0x01) != 0;
            var hasLinkInfo = (linkFlags & 0x02) != 0;

            var offset = 0x4C;
            if (hasLinkTargetIdList)
            {
                if (offset + 2 > bytes.Length)
                {
                    return null;
                }

                var idListSize = BitConverter.ToUInt16(bytes, offset);
                offset += 2 + idListSize;
            }

            if (hasLinkInfo && offset + 28 <= bytes.Length)
            {
                var linkInfoSize = BitConverter.ToInt32(bytes, offset);
                var linkInfoHeaderSize = BitConverter.ToInt32(bytes, offset + 4);
                var linkInfoFlags = BitConverter.ToUInt32(bytes, offset + 8);
                var localBasePathOffset = BitConverter.ToInt32(bytes, offset + 16);

                if ((linkInfoFlags & 0x01) != 0)
                {
                    if (linkInfoHeaderSize >= 0x24 && offset + 32 <= bytes.Length)
                    {
                        var unicodeOffset = BitConverter.ToInt32(bytes, offset + 28);
                        if (unicodeOffset > 0 && offset + unicodeOffset < bytes.Length)
                        {
                            var target = ReadNullTerminatedUtf16(bytes, offset + unicodeOffset);
                            if (!string.IsNullOrWhiteSpace(target))
                            {
                                return target;
                            }
                        }
                    }

                    if (localBasePathOffset > 0 && offset + localBasePathOffset < bytes.Length)
                    {
                        var target = ReadNullTerminatedAnsi(bytes, offset + localBasePathOffset);
                        if (!string.IsNullOrWhiteSpace(target))
                        {
                            return target;
                        }
                    }
                }

                if (linkInfoSize > 0)
                {
                    offset += linkInfoSize;
                }
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    private static string ReadNullTerminatedUtf16(byte[] buffer, int start)
    {
        var end = start;
        while (end + 1 < buffer.Length && (buffer[end] != 0 || buffer[end + 1] != 0))
        {
            end += 2;
        }

        return Encoding.Unicode.GetString(buffer, start, end - start);
    }

    private static string ReadNullTerminatedAnsi(byte[] buffer, int start)
    {
        var end = start;
        while (end < buffer.Length && buffer[end] != 0)
        {
            end++;
        }

        return Encoding.UTF8.GetString(buffer, start, end - start);
    }
}

/// <summary>
/// 自动在本机多渠道查找 Google Gemini 独立客户端、Google Antigravity 独立客户端与 Google Chrome 的安装路径。
/// 绝不写死开发机路径，且严格排除浏览器 PWA 快捷方式（如 chrome_proxy.exe / msedge_proxy.exe）。
/// </summary>
public sealed class AppPathLocator
{
    private static readonly HashSet<string> BrowserExecutableNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome.exe",
        "chrome_proxy.exe",
        "msedge.exe",
        "msedge_proxy.exe",
        "brave.exe",
        "firefox.exe",
        "iexplore.exe",
        "uninstall.exe",
        "unins000.exe"
    };

    /// <summary>
    /// 解析独立客户端（Gemini 或 Antigravity）的可执行文件路径。
    /// </summary>
    public string? LocateManagedClient(ManagedClientKind kind, string? customPath, IEnumerable<ProcessNodeInfo>? runningProcesses = null)
    {
        // 1. 优先使用用户手动指定的有效可执行文件路径
        if (!string.IsNullOrWhiteSpace(customPath))
        {
            var expanded = Environment.ExpandEnvironmentVariables(customPath.Trim().Trim('"'));
            if (File.Exists(expanded) && !IsDisallowedClientBinary(expanded))
            {
                return Path.GetFullPath(expanded);
            }
        }

        // 2. 从当前正在运行的进程快照中匹配
        if (runningProcesses != null)
        {
            foreach (var proc in runningProcesses)
            {
                if (!string.IsNullOrWhiteSpace(proc.ExecutablePath)
                    && File.Exists(proc.ExecutablePath)
                    && MatchesClientExecutable(kind, proc.ExecutablePath))
                {
                    return Path.GetFullPath(proc.ExecutablePath);
                }
            }
        }

        // 3. 扫描本机标准安装目录（基于系统环境变量动态展开）
        foreach (var candidate in EnumerateCandidateClientPaths(kind))
        {
            if (File.Exists(candidate) && !IsDisallowedClientBinary(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }

        // 4. 在 Windows 上进一步扫描注册表 App Paths、Uninstall 卸载项以及开始菜单快捷方式
        if (OperatingSystem.IsWindows())
        {
            var regHit = LocateFromWindowsRegistry(kind);
            if (!string.IsNullOrWhiteSpace(regHit))
            {
                return regHit;
            }

            var shortcutHit = LocateFromStartMenuShortcuts(kind);
            if (!string.IsNullOrWhiteSpace(shortcutHit))
            {
                return shortcutHit;
            }
        }

        return null;
    }

    /// <summary>
    /// 解析本机已安装的 Google Chrome 路径。
    /// </summary>
    public string? LocateGoogleChrome(string? customChromePath = null)
    {
        if (!string.IsNullOrWhiteSpace(customChromePath))
        {
            var expanded = Environment.ExpandEnvironmentVariables(customChromePath.Trim().Trim('"'));
            if (File.Exists(expanded))
            {
                return Path.GetFullPath(expanded);
            }
        }

        if (OperatingSystem.IsWindows())
        {
            var regChrome = LocateChromeFromRegistry();
            if (!string.IsNullOrWhiteSpace(regChrome) && File.Exists(regChrome))
            {
                return Path.GetFullPath(regChrome);
            }
        }

        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
        };

        foreach (var root in roots.Where(r => !string.IsNullOrWhiteSpace(r)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var candidate = Path.Combine(root, "Google", "Chrome", "Application", "chrome.exe");
            if (File.Exists(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }

        return null;
    }

    /// <summary>
    /// 判断某个可执行文件是否为有效的目标独立客户端（排除浏览器套壳 PWA 与卸载程序）。
    /// </summary>
    public static bool MatchesClientExecutable(ManagedClientKind kind, string executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath) || IsDisallowedClientBinary(executablePath))
        {
            return false;
        }

        var fileName = Path.GetFileName(executablePath);
        var normalized = executablePath.Replace('/', '\\');

        if (kind == ManagedClientKind.Antigravity)
        {
            return fileName.Equals("Antigravity.exe", StringComparison.OrdinalIgnoreCase)
                || fileName.Equals("Antigravity IDE.exe", StringComparison.OrdinalIgnoreCase)
                || (normalized.Contains(@"\Antigravity\", StringComparison.OrdinalIgnoreCase)
                    && fileName.Contains("Antigravity", StringComparison.OrdinalIgnoreCase)
                    && fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
        }

        // Gemini 桌面客户端（排除包含 Antigravity 的路径，以免误判 .gemini\antigravity 下组件）
        if (normalized.Contains("Antigravity", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return fileName.Equals("Gemini.exe", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("Google Gemini.exe", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("Gemini Desktop.exe", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("GeminiApp.exe", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsDisallowedClientBinary(string executablePath)
    {
        var fileName = Path.GetFileName(executablePath);
        if (string.IsNullOrWhiteSpace(fileName) || !fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return BrowserExecutableNames.Contains(fileName)
            || fileName.Contains("Setup", StringComparison.OrdinalIgnoreCase)
            || fileName.Contains("Installer", StringComparison.OrdinalIgnoreCase)
            || fileName.StartsWith("unins", StringComparison.OrdinalIgnoreCase);
    }

    private static IEnumerable<string> EnumerateCandidateClientPaths(ManagedClientKind kind)
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

        var roots = new[] { localAppData, programFiles, programFilesX86 }
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (kind == ManagedClientKind.Antigravity)
        {
            foreach (var root in roots)
            {
                yield return Path.Combine(root, "Programs", "Antigravity", "Antigravity.exe");
                yield return Path.Combine(root, "Programs", "Antigravity", "Antigravity IDE.exe");
                yield return Path.Combine(root, "Programs", "Google Antigravity", "Antigravity.exe");
                yield return Path.Combine(root, "Google", "Antigravity", "Antigravity.exe");
                yield return Path.Combine(root, "Google", "Antigravity", "Application", "Antigravity.exe");
                yield return Path.Combine(root, "Antigravity", "Antigravity.exe");
                yield return Path.Combine(root, "Antigravity", "current", "Antigravity.exe");
            }
        }
        else
        {
            foreach (var root in roots)
            {
                yield return Path.Combine(root, "Google", "Gemini", "Application", "Gemini.exe");
                yield return Path.Combine(root, "Google", "Gemini", "Gemini.exe");
                yield return Path.Combine(root, "Programs", "Gemini", "Gemini.exe");
                yield return Path.Combine(root, "Programs", "Google Gemini", "Google Gemini.exe");
                yield return Path.Combine(root, "Programs", "Google Gemini", "Gemini.exe");
                yield return Path.Combine(root, "Programs", "gemini-desktop", "Gemini Desktop.exe");
                yield return Path.Combine(root, "Programs", "Gemini Desktop", "Gemini Desktop.exe");
                yield return Path.Combine(root, "Gemini", "Gemini.exe");
                yield return Path.Combine(root, "Gemini", "current", "Gemini.exe");
                yield return Path.Combine(root, "Gemini Desktop", "Gemini Desktop.exe");
                yield return Path.Combine(root, "Google Gemini", "Google Gemini.exe");
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static string? LocateFromWindowsRegistry(ManagedClientKind kind)
    {
        var appPathNames = kind == ManagedClientKind.Antigravity
            ? new[] { "Antigravity.exe", "Antigravity IDE.exe" }
            : new[] { "Gemini.exe", "Google Gemini.exe", "Gemini Desktop.exe" };

        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        {
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                    foreach (var exeName in appPathNames)
                    {
                        using var appKey = baseKey.OpenSubKey($@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{exeName}");
                        var raw = appKey?.GetValue(null) as string;
                        var cleaned = CleanQuotedExecutablePath(raw);
                        if (!string.IsNullOrWhiteSpace(cleaned) && File.Exists(cleaned) && !IsDisallowedClientBinary(cleaned))
                        {
                            return Path.GetFullPath(cleaned);
                        }
                    }

                    using var uninstallRoot = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                    if (uninstallRoot == null)
                    {
                        continue;
                    }

                    foreach (var subName in uninstallRoot.GetSubKeyNames())
                    {
                        using var itemKey = uninstallRoot.OpenSubKey(subName);
                        var displayName = itemKey?.GetValue("DisplayName") as string;
                        if (string.IsNullOrWhiteSpace(displayName))
                        {
                            continue;
                        }

                        var keyword = kind == ManagedClientKind.Antigravity ? "Antigravity" : "Gemini";
                        if (!displayName.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        var displayIcon = CleanQuotedExecutablePath(itemKey?.GetValue("DisplayIcon") as string);
                        if (!string.IsNullOrWhiteSpace(displayIcon)
                            && File.Exists(displayIcon)
                            && !IsDisallowedClientBinary(displayIcon))
                        {
                            return Path.GetFullPath(displayIcon);
                        }

                        var installLocation = (itemKey?.GetValue("InstallLocation") as string)?.Trim().Trim('"');
                        if (!string.IsNullOrWhiteSpace(installLocation) && Directory.Exists(installLocation))
                        {
                            var found = FindMainExecutableInFolder(kind, installLocation);
                            if (!string.IsNullOrWhiteSpace(found))
                            {
                                return found;
                            }
                        }
                    }
                }
                catch
                {
                    // 忽略无权限读取的注册表分支
                }
            }
        }

        return null;
    }

    [SupportedOSPlatform("windows")]
    private static string? LocateChromeFromRegistry()
    {
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        {
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                    using var appKey = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\chrome.exe");
                    var raw = CleanQuotedExecutablePath(appKey?.GetValue(null) as string);
                    if (!string.IsNullOrWhiteSpace(raw) && File.Exists(raw))
                    {
                        return raw;
                    }
                }
                catch
                {
                    // 忽略异常
                }
            }
        }

        return null;
    }

    private static string? LocateFromStartMenuShortcuts(ManagedClientKind kind)
    {
        var keyword = kind == ManagedClientKind.Antigravity ? "Antigravity" : "Gemini";
        var startMenus = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
        };

        foreach (var root in startMenus.Where(d => !string.IsNullOrWhiteSpace(d) && Directory.Exists(d)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                foreach (var lnk in Directory.EnumerateFiles(root, "*.lnk", SearchOption.AllDirectories))
                {
                    var name = Path.GetFileNameWithoutExtension(lnk);
                    if (!name.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var target = ShellLinkReader.TryReadTargetPath(lnk);
                    if (!string.IsNullOrWhiteSpace(target)
                        && File.Exists(target)
                        && !IsDisallowedClientBinary(target))
                    {
                        return Path.GetFullPath(target);
                    }
                }
            }
            catch
            {
                // 忽略个别受限目录
            }
        }

        return null;
    }

    private static string? FindMainExecutableInFolder(ManagedClientKind kind, string directory)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*.exe", SearchOption.AllDirectories))
            {
                if (MatchesClientExecutable(kind, file))
                {
                    return Path.GetFullPath(file);
                }
            }
        }
        catch
        {
            // 忽略访问错误
        }

        return null;
    }

    private static string? CleanQuotedExecutablePath(string? rawValue)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return null;
        }

        var trimmed = Environment.ExpandEnvironmentVariables(rawValue.Trim());
        var commaIndex = trimmed.LastIndexOf(',');
        if (commaIndex > 0 && trimmed[(commaIndex + 1)..].All(c => char.IsDigit(c) || c == '-' || c == ' '))
        {
            trimmed = trimmed[..commaIndex].Trim();
        }

        if (trimmed.StartsWith('"'))
        {
            var endQuote = trimmed.IndexOf('"', 1);
            if (endQuote > 1)
            {
                return trimmed[1..endQuote];
            }
        }

        var exeIdx = trimmed.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exeIdx > 0)
        {
            return trimmed[..(exeIdx + 4)];
        }

        return trimmed.Trim('"');
    }
}
