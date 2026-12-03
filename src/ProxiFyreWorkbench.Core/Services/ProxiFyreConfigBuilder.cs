using System.Text.Json;
using System.Text.Json.Serialization;
using ProxiFyreWorkbench.Core.Models;

namespace ProxiFyreWorkbench.Core.Services;

/// <summary>
/// ProxiFyre app-config.json 配置模型（严格遵循 wiresock/proxifyre 2.8+ 配置规范，同时保持向下兼容）。
/// </summary>
public sealed class ProxiFyreAppConfigDocument
{
    [JsonPropertyName("logLevel")]
    public string LogLevel { get; set; } = "Debug";

    [JsonPropertyName("bypassLan")]
    public bool BypassLan { get; set; } = true;

    [JsonPropertyName("proxies")]
    public List<ProxiFyreRuleEntry> Proxies { get; set; } = new();

    [JsonPropertyName("excludes")]
    public List<string> Excludes { get; set; } = new();
}

public sealed class ProxiFyreRuleEntry
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }

    [JsonPropertyName("appNames")]
    public List<string> AppNames { get; set; } = new();

    [JsonPropertyName("socks5ProxyEndpoint")]
    public string Socks5ProxyEndpoint { get; set; } = "127.0.0.1:1080";

    [JsonPropertyName("username")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Username { get; set; }

    [JsonPropertyName("password")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Password { get; set; }

    [JsonPropertyName("socks5Transport")]
    public string Socks5Transport { get; set; } = "TCP";

    [JsonPropertyName("supportedProtocols")]
    public List<string> SupportedProtocols { get; set; } = new() { "TCP", "UDP" };

    [JsonPropertyName("supportedAddressFamilies")]
    public List<string> SupportedAddressFamilies { get; set; } = new() { "IPv4", "IPv6" };
}

/// <summary>
/// 负责根据 Gemini 与 Antigravity 的开关及解析路径构建安全的 ProxiFyre app-config.json，并执行强安全边界校验。
/// </summary>
public sealed class ProxiFyreConfigBuilder
{
    public const string GeminiRuleId = "gemini";
    public const string AntigravityRuleId = "antigravity";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true
    };

    /// <summary>
    /// 永久置于 excludes 列表中的安全保护项：
    /// 1. chrome.exe / msedge.exe：确保日常办公浏览器在任何情况下绝不被 ProxiFyre 内核驱动接管；
    /// 2. ssh.exe：确保建立本地 SOCKS5 隧道的 SSH 载体流量绝不发生递归回环。
    /// </summary>
    public static readonly IReadOnlyList<string> MandatoryExcludes = new[]
    {
        "chrome.exe",
        "msedge.exe",
        "ssh.exe"
    };

    public ProxiFyreAppConfigDocument Build(
        WorkbenchSettings settings,
        IReadOnlyList<string> geminiPatterns,
        IReadOnlyList<string> antigravityPatterns)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var protocols = new List<string>();
        if (settings.EnableTcp)
        {
            protocols.Add("TCP");
        }
        if (settings.EnableUdp)
        {
            protocols.Add("UDP");
        }
        if (protocols.Count == 0)
        {
            protocols.Add("TCP");
        }

        var hasAuth = !string.IsNullOrEmpty(settings.Socks5Username) && !string.IsNullOrEmpty(settings.Socks5Password);
        var endpoint = settings.Socks5Endpoint;

        var doc = new ProxiFyreAppConfigDocument
        {
            // 使用 Debug 级别以便在 logfile.txt 中捕获 Redirecting TCP/UDP 源端口日志，从而诚实区分“规则已启用”与“已观察到代理连接”
            LogLevel = "Debug",
            BypassLan = settings.BypassLan,
            Excludes = MandatoryExcludes.ToList()
        };

        doc.Proxies.Add(CreateRule(
            id: GeminiRuleId,
            enabled: settings.Gemini.ProxyEnabled && geminiPatterns.Count > 0,
            patterns: geminiPatterns,
            placeholderWhenUnresolved: @"__unconfigured__\Gemini.exe",
            endpoint: endpoint,
            username: hasAuth ? settings.Socks5Username : null,
            password: hasAuth ? settings.Socks5Password : null,
            protocols: protocols));

        doc.Proxies.Add(CreateRule(
            id: AntigravityRuleId,
            enabled: settings.Antigravity.ProxyEnabled && antigravityPatterns.Count > 0,
            patterns: antigravityPatterns,
            placeholderWhenUnresolved: @"__unconfigured__\Antigravity.exe",
            endpoint: endpoint,
            username: hasAuth ? settings.Socks5Username : null,
            password: hasAuth ? settings.Socks5Password : null,
            protocols: protocols));

        ValidateSafetyInvariants(doc);
        return doc;
    }

    public string Serialize(ProxiFyreAppConfigDocument document)
    {
        ValidateSafetyInvariants(document);
        return JsonSerializer.Serialize(document, SerializerOptions);
    }

    /// <summary>
    /// 原子化写入 app-config.json 并保留上一份备份 app-config.json.bak。
    /// </summary>
    public void SaveAtomically(ProxiFyreAppConfigDocument document, string configFilePath)
    {
        var json = Serialize(document);
        var dir = Path.GetDirectoryName(configFilePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        if (File.Exists(configFilePath))
        {
            File.Copy(configFilePath, configFilePath + ".bak", overwrite: true);
        }

        var tempPath = configFilePath + ".tmp";
        File.WriteAllText(tempPath, json);
        File.Move(tempPath, configFilePath, overwrite: true);
    }

    /// <summary>
    /// 强制执行安全边界不变量校验：
    /// 1. 严禁出现空字符串全局兜底规则 ("")；
    /// 2. 严禁任何规则使用不含路径分隔符的裸进程名；
    /// 3. 严禁任何规则包含 chrome.exe 或 msedge.exe；
    /// 4. 必须包含对 chrome.exe、msedge.exe 与 ssh.exe 的显式排除。
    /// </summary>
    public static void ValidateSafetyInvariants(ProxiFyreAppConfigDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);

        if (document.Proxies.Count == 0)
        {
            throw new InvalidOperationException("ProxiFyre 配置至少需要包含一条规则结构。");
        }

        foreach (var mandatory in MandatoryExcludes)
        {
            if (!document.Excludes.Contains(mandatory, StringComparer.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"安全校验失败：excludes 列表缺少必需保护项 {mandatory}。");
            }
        }

        foreach (var rule in document.Proxies)
        {
            foreach (var pattern in rule.AppNames)
            {
                if (string.IsNullOrWhiteSpace(pattern))
                {
                    throw new InvalidOperationException("安全校验失败：禁止生成空字符串全局兜底代理规则 (catch-all)。");
                }

                if (!pattern.Contains('\\') && !pattern.Contains('/'))
                {
                    throw new InvalidOperationException($"安全校验失败：规则 '{pattern}' 缺少目录分隔符，禁止按裸进程名称接管以免影响同名软件。");
                }

                if (pattern.EndsWith(@"\chrome.exe", StringComparison.OrdinalIgnoreCase)
                    || pattern.EndsWith(@"\msedge.exe", StringComparison.OrdinalIgnoreCase)
                    || pattern.Contains(@"\Google\Chrome\", StringComparison.OrdinalIgnoreCase)
                    || pattern.Contains(@"\Microsoft\Edge\", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"安全校验失败：禁止为日常浏览器生成全局透明代理规则 ({pattern})。");
                }
            }
        }
    }

    private static ProxiFyreRuleEntry CreateRule(
        string id,
        bool enabled,
        IReadOnlyList<string> patterns,
        string placeholderWhenUnresolved,
        string endpoint,
        string? username,
        string? password,
        List<string> protocols)
    {
        var effectivePatterns = patterns.Count > 0
            ? patterns.ToList()
            : new List<string> { placeholderWhenUnresolved };

        return new ProxiFyreRuleEntry
        {
            Id = id,
            Enabled = enabled,
            AppNames = effectivePatterns,
            Socks5ProxyEndpoint = endpoint,
            Username = username,
            Password = password,
            Socks5Transport = "TCP",
            SupportedProtocols = new List<string>(protocols),
            SupportedAddressFamilies = new List<string> { "IPv4", "IPv6" }
        };
    }
}
