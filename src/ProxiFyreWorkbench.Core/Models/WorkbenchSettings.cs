using System.Text.Json;
using System.Text.Json.Serialization;

namespace ProxiFyreWorkbench.Core.Models;

/// <summary>
/// 单个独立桌面客户端（Gemini 或 Antigravity）的持久化配置。
/// </summary>
public sealed class ManagedClientSettings
{
    /// <summary>
    /// 用户手动指定的可执行文件路径；为空时由自动查找器定位。
    /// </summary>
    public string? CustomExecutablePath { get; set; }

    /// <summary>
    /// 是否启用该客户端的按进程透明代理规则。
    /// </summary>
    public bool ProxyEnabled { get; set; }

    /// <summary>
    /// 用户补充指定的专属子进程完整路径列表（必须为含目录分隔符的完整路径，禁止裸进程名）。
    /// </summary>
    public List<string> AdditionalExclusivePaths { get; set; } = new();
}

/// <summary>
/// 专用 Chrome 独立代理窗口的持久化配置。
/// </summary>
public sealed class DedicatedChromeSettings
{
    /// <summary>
    /// 用户手动指定的 chrome.exe 路径；为空时自动检测系统已安装的 Google Chrome。
    /// </summary>
    public string? CustomChromeExecutablePath { get; set; }

    /// <summary>
    /// 打开专用浏览器时默认访问的地址（默认为远端回环上的账号管理页）。
    /// </summary>
    public string DefaultUrl { get; set; } = "http://127.0.0.1:18318/";

    /// <summary>
    /// 可选自定义独立配置目录；为空时严格使用 %LOCALAPPDATA%\SshProxyTools\ChromeProxyProfile。
    /// </summary>
    public string? CustomProfileDirectory { get; set; }
}

/// <summary>
/// 工作台全局持久化配置模型。绝不包含任何写死的服务器地址、账号凭据或开发机路径。
/// </summary>
public sealed class WorkbenchSettings
{
    public string Socks5Host { get; set; } = "127.0.0.1";

    public int Socks5Port { get; set; } = 1080;

    public string? Socks5Username { get; set; }

    public string? Socks5Password { get; set; }

    /// <summary>
    /// 是否绕过局域网私有网段（默认开启，保护办公内网直连）。
    /// </summary>
    public bool BypassLan { get; set; } = true;

    public bool EnableTcp { get; set; } = true;

    public bool EnableUdp { get; set; } = true;

    public ThemePreference Theme { get; set; } = ThemePreference.Light;

    public EngineExecutionMode EngineMode { get; set; } = EngineExecutionMode.ElevatedDaemon;

    /// <summary>
    /// 用户自定义指定的 ProxiFyre.exe 路径；为空时使用内置或本地托管目录中的核心程序。
    /// </summary>
    public string? CustomProxiFyreExecutablePath { get; set; }

    /// <summary>
    /// 用户在本机 ~/.ssh/config 中上次选择的 SSH 主机别名（仅保存别名，不存凭据）。
    /// </summary>
    public string? SelectedSshHostAlias { get; set; }

    public ManagedClientSettings Gemini { get; set; } = new();

    public ManagedClientSettings Antigravity { get; set; } = new();

    public DedicatedChromeSettings DedicatedChrome { get; set; } = new();

    [JsonIgnore]
    public string Socks5Endpoint => $"{(string.IsNullOrWhiteSpace(Socks5Host) ? "127.0.0.1" : Socks5Host.Trim())}:{(Socks5Port is > 0 and <= 65535 ? Socks5Port : 1080)}";
}

/// <summary>
/// 负责原子化读写工作台本地用户配置。
/// </summary>
public static class WorkbenchPaths
{
    /// <summary>
    /// 获取 %LOCALAPPDATA%\SshProxyTools 根目录。
    /// </summary>
    public static string GetSshProxyToolsRoot(string? localAppDataOverride = null)
    {
        var baseDir = !string.IsNullOrWhiteSpace(localAppDataOverride)
            ? localAppDataOverride
            : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        if (string.IsNullOrWhiteSpace(baseDir))
        {
            baseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "Local");
        }

        return Path.Combine(baseDir, "SshProxyTools");
    }

    /// <summary>
    /// 获取专用 Chrome 的独立用户数据目录：%LOCALAPPDATA%\SshProxyTools\ChromeProxyProfile。
    /// </summary>
    public static string GetDedicatedChromeProfileDirectory(string? localAppDataOverride = null, string? customOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(customOverride))
        {
            return Path.GetFullPath(Environment.ExpandEnvironmentVariables(customOverride.Trim()));
        }

        return Path.Combine(GetSshProxyToolsRoot(localAppDataOverride), "ChromeProxyProfile");
    }

    /// <summary>
    /// 获取工作台自身配置文件目录：%LOCALAPPDATA%\SshProxyTools\Workbench。
    /// </summary>
    public static string GetWorkbenchDataDirectory(string? localAppDataOverride = null)
        => Path.Combine(GetSshProxyToolsRoot(localAppDataOverride), "Workbench");

    /// <summary>
    /// 获取工作台配置文件完整路径。
    /// </summary>
    public static string GetSettingsFilePath(string? localAppDataOverride = null)
        => Path.Combine(GetWorkbenchDataDirectory(localAppDataOverride), "settings.json");

    /// <summary>
    /// 解析 ProxiFyre 核心引擎目录：优先使用应用同级目录下的 ProxiFyre 目录（若已随包分发），否则使用用户数据目录。
    /// </summary>
    public static string ResolveProxiFyreRuntimeDirectory(string? customExePath = null, string? localAppDataOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(customExePath))
        {
            var expanded = Environment.ExpandEnvironmentVariables(customExePath.Trim());
            var dir = Path.GetDirectoryName(expanded);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                return dir;
            }
        }

        var bundledDir = Path.Combine(AppContext.BaseDirectory, "ProxiFyre");
        var bundledExe = Path.Combine(bundledDir, "ProxiFyre.exe");
        if (File.Exists(bundledExe) && IsDirectoryWritable(bundledDir))
        {
            return bundledDir;
        }

        var userManagedDir = Path.Combine(GetSshProxyToolsRoot(localAppDataOverride), "ProxiFyreCore");
        if (File.Exists(bundledExe) && !File.Exists(Path.Combine(userManagedDir, "ProxiFyre.exe")))
        {
            // 若安装目录只读（例如位于 Program Files 下），将随包核心复制到用户可写目录以便安全写入 app-config.json 与日志
            TryMirrorDirectory(bundledDir, userManagedDir);
        }

        return userManagedDir;
    }

    public static string ResolveProxiFyreExecutablePath(string? customExePath = null, string? localAppDataOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(customExePath))
        {
            return Environment.ExpandEnvironmentVariables(customExePath.Trim());
        }

        return Path.Combine(ResolveProxiFyreRuntimeDirectory(null, localAppDataOverride), "ProxiFyre.exe");
    }

    private static bool IsDirectoryWritable(string directoryPath)
    {
        try
        {
            Directory.CreateDirectory(directoryPath);
            var probeFile = Path.Combine(directoryPath, $".write-probe-{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probeFile, "ok");
            File.Delete(probeFile);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void TryMirrorDirectory(string sourceDir, string targetDir)
    {
        try
        {
            Directory.CreateDirectory(targetDir);
            foreach (var file in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(sourceDir, file);
                var dest = Path.Combine(targetDir, rel);
                var destParent = Path.GetDirectoryName(dest);
                if (!string.IsNullOrEmpty(destParent))
                {
                    Directory.CreateDirectory(destParent);
                }
                File.Copy(file, dest, overwrite: true);
            }
        }
        catch
        {
            // 忽略复制异常，后续由环境检测器提示
        }
    }
}

/// <summary>
/// 持久化读写 WorkbenchSettings 的存储服务。
/// </summary>
public sealed class WorkbenchSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _settingsFilePath;

    public WorkbenchSettingsStore(string? settingsFilePath = null)
    {
        _settingsFilePath = settingsFilePath ?? WorkbenchPaths.GetSettingsFilePath();
    }

    public string SettingsFilePath => _settingsFilePath;

    public WorkbenchSettings Load()
    {
        try
        {
            if (!File.Exists(_settingsFilePath))
            {
                return new WorkbenchSettings();
            }

            var json = File.ReadAllText(_settingsFilePath);
            return JsonSerializer.Deserialize<WorkbenchSettings>(json, JsonOptions) ?? new WorkbenchSettings();
        }
        catch
        {
            return new WorkbenchSettings();
        }
    }

    public void Save(WorkbenchSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var dir = Path.GetDirectoryName(_settingsFilePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tempPath = _settingsFilePath + ".tmp";
        var json = JsonSerializer.Serialize(settings, JsonOptions);
        File.WriteAllText(tempPath, json);
        File.Move(tempPath, _settingsFilePath, overwrite: true);
    }
}
