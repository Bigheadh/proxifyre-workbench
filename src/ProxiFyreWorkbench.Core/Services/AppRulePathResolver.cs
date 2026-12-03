using ProxiFyreWorkbench.Core.Models;

namespace ProxiFyreWorkbench.Core.Services;

/// <summary>
/// 为 Gemini 与 Antigravity 解析安全的 ProxiFyre 路径匹配规则与专属子进程归属：
/// 1. 所有生成的规则必须包含反斜杠 '\'（强制走 ProxiFyre 完整路径匹配，绝不使用裸进程名，避免误伤同名进程）；
/// 2. 当客户端安装在专属目录（如 ...\Programs\Antigravity\）时，使用以 '\' 结尾的目录前缀自动覆盖目录内全部专属辅助进程（如 language_server_windows_x64.exe）；
/// 3. 当客户端位于共享目录（如 D:\Tools\Gemini.exe）时，仅精确匹配该 .exe 全路径；
/// 4. 动态扫描该客户端进程树派生出的子进程，若其位于应用专属数据目录（且非系统组件或公共浏览器/开发运行时），则按完整路径纳入规则。
/// </summary>
public sealed class AppRulePathResolver
{
    private static readonly HashSet<string> GenericDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Program Files",
        "Program Files (x86)",
        "Programs",
        "AppData",
        "Local",
        "Roaming",
        "Users",
        "Windows",
        "System32",
        "SysWOW64",
        "Desktop",
        "Downloads",
        "Documents",
        "Tools",
        "Apps",
        "Bin",
        "Application"
    };

    private static readonly HashSet<string> SharedExecutableNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome.exe",
        "msedge.exe",
        "firefox.exe",
        "brave.exe",
        "explorer.exe",
        "cmd.exe",
        "powershell.exe",
        "pwsh.exe",
        "conhost.exe",
        "wt.exe",
        "OpenConsole.exe",
        "wsl.exe",
        "ssh.exe",
        "git.exe",
        "svchost.exe",
        "rundll32.exe",
        "regsvr32.exe",
        "taskkill.exe",
        "where.exe"
    };

    /// <summary>
    /// 根据主程序路径、运行中进程快照及用户附加专属子进程路径，构建 ProxiFyre 路径规则集合与归属 PID 集合。
    /// </summary>
    public ResolvedClientRules Resolve(
        ManagedClientKind kind,
        string? mainExecutablePath,
        IReadOnlyList<string>? manualAdditionalPaths,
        IReadOnlyList<ProcessNodeInfo>? allProcesses = null)
    {
        var patterns = new List<string>();
        var patternSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var matchedPids = new HashSet<int>();
        var discoveredChildPaths = new List<string>();

        string? normalizedMainExe = null;
        string? dedicatedInstallRoot = null;

        if (!string.IsNullOrWhiteSpace(mainExecutablePath))
        {
            normalizedMainExe = NormalizeWindowsPath(mainExecutablePath);
            dedicatedInstallRoot = TryGetDedicatedInstallDirectory(kind, normalizedMainExe);

            if (!string.IsNullOrWhiteSpace(dedicatedInstallRoot))
            {
                AddUniquePattern(patterns, patternSet, dedicatedInstallRoot);
            }
            else if (ContainsPathSeparator(normalizedMainExe) && !IsSharedOrBrowserBinary(normalizedMainExe, null))
            {
                AddUniquePattern(patterns, patternSet, normalizedMainExe);
            }
        }

        // 添加应用专属用户数据目录下的二进制子目录（仅当明确归属该客户端且目录存在时，或进程实际从该专属目录启动时）
        var exclusiveUserDataPrefixes = GetKnownExclusiveDataPrefixes(kind);

        // 分析运行中的进程树：找出主进程及其全部后代进程
        if (allProcesses is { Count: > 0 } && !string.IsNullOrWhiteSpace(normalizedMainExe))
        {
            var childrenByParent = allProcesses
                .GroupBy(p => p.ParentProcessId)
                .ToDictionary(g => g.Key, g => g.ToList());

            var rootProcesses = allProcesses
                .Where(p => !string.IsNullOrWhiteSpace(p.ExecutablePath) && IsDirectAppProcess(p.ExecutablePath!, normalizedMainExe, dedicatedInstallRoot))
                .ToList();

            var queue = new Queue<ProcessNodeInfo>(rootProcesses);
            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                if (!matchedPids.Add(current.ProcessId))
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(current.ExecutablePath))
                {
                    var childExe = NormalizeWindowsPath(current.ExecutablePath);
                    var coveredByInstallRoot = !string.IsNullOrWhiteSpace(dedicatedInstallRoot)
                        && childExe.StartsWith(dedicatedInstallRoot, StringComparison.OrdinalIgnoreCase);

                    if (!coveredByInstallRoot && IsSafeExclusiveChildExecutable(kind, childExe, dedicatedInstallRoot, exclusiveUserDataPrefixes))
                    {
                        if (AddUniquePattern(patterns, patternSet, childExe))
                        {
                            discoveredChildPaths.Add(childExe);
                        }
                    }
                    else if (coveredByInstallRoot && !childExe.Equals(normalizedMainExe, StringComparison.OrdinalIgnoreCase))
                    {
                        if (!discoveredChildPaths.Contains(childExe, StringComparer.OrdinalIgnoreCase))
                        {
                            discoveredChildPaths.Add(childExe);
                        }
                    }
                }

                if (childrenByParent.TryGetValue(current.ProcessId, out var children))
                {
                    foreach (var child in children)
                    {
                        // 仅将非共享系统浏览器/终端的子进程纳入归属树，防止客户端调用系统默认浏览器打开外链时误统计
                        if (!string.IsNullOrWhiteSpace(child.ExecutablePath)
                            && IsSharedOrBrowserBinary(NormalizeWindowsPath(child.ExecutablePath), dedicatedInstallRoot))
                        {
                            continue;
                        }

                        queue.Enqueue(child);
                    }
                }
            }
        }

        // 合并用户手动指定的专属辅助进程完整路径（严格执行路径分隔符与非共享二进制校验）
        if (manualAdditionalPaths != null)
        {
            foreach (var manual in manualAdditionalPaths)
            {
                if (TryValidateManualExclusivePath(manual, out var normalizedManual, out _))
                {
                    // 若已被专属安装目录前缀包含，则无需重复写入以免触发 ProxiFyre 重叠告警
                    var alreadyCovered = !string.IsNullOrWhiteSpace(dedicatedInstallRoot)
                        && normalizedManual.StartsWith(dedicatedInstallRoot, StringComparison.OrdinalIgnoreCase);

                    if (!alreadyCovered)
                    {
                        AddUniquePattern(patterns, patternSet, normalizedManual);
                    }
                }
            }
        }

        return new ResolvedClientRules(
            NormalizedMainExecutablePath: normalizedMainExe,
            DedicatedInstallRoot: dedicatedInstallRoot,
            ProxiFyrePatterns: patterns,
            DiscoveredExclusiveChildExecutables: discoveredChildPaths,
            ActiveProcessIds: matchedPids);
    }

    /// <summary>
    /// 校验用户手动添加的专属子进程路径是否安全可用（拒绝裸文件名、拒绝系统组件及日常浏览器）。
    /// </summary>
    public static bool TryValidateManualExclusivePath(string? rawInput, out string normalizedPath, out string errorMessage)
    {
        normalizedPath = string.Empty;
        if (string.IsNullOrWhiteSpace(rawInput))
        {
            errorMessage = "路径不能为空。";
            return false;
        }

        var candidate = NormalizeWindowsPath(rawInput.Trim().Trim('"'));
        if (!ContainsPathSeparator(candidate))
        {
            errorMessage = "为避免同名进程误接管其他软件，必须填写包含目录的完整路径，禁止仅填写进程名称。";
            return false;
        }

        if (IsSharedOrBrowserBinary(candidate, null))
        {
            errorMessage = "不能将系统组件、终端、SSH 或日常浏览器（Chrome / Edge）加入按进程透明代理规则。";
            return false;
        }

        normalizedPath = candidate;
        errorMessage = string.Empty;
        return true;
    }

    /// <summary>
    /// 判断可执行文件是否位于专属于该客户端的安装目录，若是则返回以 '\' 结尾的标准目录路径。
    /// 例如：C:\Users\Alice\AppData\Local\Programs\Antigravity\Antigravity.exe -> C:\Users\Alice\AppData\Local\Programs\Antigravity\
    /// 例如：C:\Users\Alice\AppData\Local\Google\Gemini\Application\Gemini.exe -> C:\Users\Alice\AppData\Local\Google\Gemini\
    /// 例如：D:\Tools\Gemini.exe -> null（共享目录，不能按目录接管）
    /// </summary>
    public static string? TryGetDedicatedInstallDirectory(ManagedClientKind kind, string normalizedExePath)
    {
        var lastSlash = normalizedExePath.LastIndexOf('\\');
        if (lastSlash <= 2)
        {
            return null;
        }

        var dir = normalizedExePath[..lastSlash];
        var folderName = GetLastSegment(dir);
        var brandKeyword = kind == ManagedClientKind.Antigravity ? "Antigravity" : "Gemini";

        if (folderName.Contains(brandKeyword, StringComparison.OrdinalIgnoreCase)
            && !GenericDirectoryNames.Contains(folderName))
        {
            return dir + "\\";
        }

        // 处理类似 ...\Google\Gemini\Application\Gemini.exe 或 ...\Antigravity\current\Antigravity.exe 的双层安装结构
        var parentSlash = dir.LastIndexOf('\\');
        if (parentSlash > 2)
        {
            var parentDir = dir[..parentSlash];
            var parentName = GetLastSegment(parentDir);
            if ((folderName.Equals("Application", StringComparison.OrdinalIgnoreCase)
                 || folderName.Equals("current", StringComparison.OrdinalIgnoreCase)
                 || folderName.Equals("bin", StringComparison.OrdinalIgnoreCase)
                 || folderName.StartsWith("app-", StringComparison.OrdinalIgnoreCase))
                && parentName.Contains(brandKeyword, StringComparison.OrdinalIgnoreCase)
                && !GenericDirectoryNames.Contains(parentName))
            {
                return parentDir + "\\";
            }
        }

        return null;
    }

    public static string NormalizeWindowsPath(string path)
    {
        var expanded = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
        return expanded.Replace('/', '\\');
    }

    private static bool IsDirectAppProcess(string processPath, string normalizedMainExe, string? dedicatedInstallRoot)
    {
        var normalized = NormalizeWindowsPath(processPath);
        if (normalized.Equals(normalizedMainExe, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return !string.IsNullOrWhiteSpace(dedicatedInstallRoot)
            && normalized.StartsWith(dedicatedInstallRoot, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSafeExclusiveChildExecutable(
        ManagedClientKind kind,
        string normalizedChildExe,
        string? dedicatedInstallRoot,
        IReadOnlyList<string> exclusiveUserDataPrefixes)
    {
        if (!ContainsPathSeparator(normalizedChildExe) || IsSharedOrBrowserBinary(normalizedChildExe, dedicatedInstallRoot))
        {
            return false;
        }

        // 若该子进程位于已知的应用专属数据目录（如 %LOCALAPPDATA%\Antigravity\、%USERPROFILE%\.antigravity\ 等）
        if (exclusiveUserDataPrefixes.Any(prefix => normalizedChildExe.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        // 或路径本身明确包含该应用专有目录段（如 \Antigravity\ 或 \Google\Gemini\），且不与另一客户端混淆
        var keyword = kind == ManagedClientKind.Antigravity ? @"\Antigravity\" : @"\Gemini\";
        if (kind == ManagedClientKind.Gemini && normalizedChildExe.Contains("Antigravity", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return normalizedChildExe.Contains(keyword, StringComparison.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<string> GetKnownExclusiveDataPrefixes(ManagedClientKind kind)
    {
        var list = new List<string>();
        var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roamingApp = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        void AddIfPresent(string basePath, params string[] segments)
        {
            if (string.IsNullOrWhiteSpace(basePath))
            {
                return;
            }

            var combined = NormalizeWindowsPath(Path.Combine(new[] { basePath }.Concat(segments).ToArray()));
            if (!combined.EndsWith('\\'))
            {
                combined += "\\";
            }

            list.Add(combined);
        }

        if (kind == ManagedClientKind.Antigravity)
        {
            AddIfPresent(localApp, "Antigravity");
            AddIfPresent(localApp, "Google", "Antigravity");
            AddIfPresent(roamingApp, "Antigravity");
            AddIfPresent(userProfile, ".antigravity");
            AddIfPresent(userProfile, ".gemini", "antigravity");
        }
        else
        {
            AddIfPresent(localApp, "Gemini");
            AddIfPresent(localApp, "Google", "Gemini");
            AddIfPresent(roamingApp, "Gemini");
            AddIfPresent(roamingApp, "Google", "Gemini");
        }

        return list;
    }

    private static bool IsSharedOrBrowserBinary(string normalizedPath, string? dedicatedInstallRoot)
    {
        // 如果某个辅助程序（例如应用自带的 node.exe）明确位于该应用专属安装目录内部，则属于应用私有副本，允许通过专属目录规则覆盖
        var insideDedicatedRoot = !string.IsNullOrWhiteSpace(dedicatedInstallRoot)
            && normalizedPath.StartsWith(dedicatedInstallRoot, StringComparison.OrdinalIgnoreCase);

        var fileName = GetLastSegment(normalizedPath);
        if (SharedExecutableNames.Contains(fileName))
        {
            return true;
        }

        if (normalizedPath.Contains(@"\Windows\", StringComparison.OrdinalIgnoreCase)
            || normalizedPath.Contains(@"\Microsoft\Edge\", StringComparison.OrdinalIgnoreCase)
            || normalizedPath.Contains(@"\Google\Chrome\", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // 若不在应用私有安装目录内，拒绝将全局 node.exe / python.exe 加入规则以免接管用户的其他开发工具
        if (!insideDedicatedRoot &&
            (fileName.Equals("node.exe", StringComparison.OrdinalIgnoreCase)
             || fileName.Equals("python.exe", StringComparison.OrdinalIgnoreCase)
             || fileName.Equals("java.exe", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }

    private static bool ContainsPathSeparator(string value)
        => value.Contains('\\') || value.Contains('/');

    private static string GetLastSegment(string normalizedPath)
    {
        var trimmed = normalizedPath.TrimEnd('\\');
        var idx = trimmed.LastIndexOf('\\');
        return idx >= 0 ? trimmed[(idx + 1)..] : trimmed;
    }

    private static bool AddUniquePattern(List<string> list, HashSet<string> set, string pattern)
    {
        if (set.Add(pattern))
        {
            list.Add(pattern);
            return true;
        }

        return false;
    }
}

/// <summary>
/// 客户端规则解析结果。
/// </summary>
public sealed record ResolvedClientRules(
    string? NormalizedMainExecutablePath,
    string? DedicatedInstallRoot,
    IReadOnlyList<string> ProxiFyrePatterns,
    IReadOnlyList<string> DiscoveredExclusiveChildExecutables,
    IReadOnlySet<int> ActiveProcessIds);
