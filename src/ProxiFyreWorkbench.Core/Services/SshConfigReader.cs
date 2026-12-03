using ProxiFyreWorkbench.Core.Models;

namespace ProxiFyreWorkbench.Core.Services;

/// <summary>
/// 读取本机 OpenSSH 客户端配置文件（~/.ssh/config 及 Include 子文件），提取可供用户选择的 SSH 主机别名。
/// 绝不写死任何服务器 IP、端口、用户名或密钥。
/// </summary>
public sealed class SshConfigReader
{
    public IReadOnlyList<SshHostEntry> LoadUserHosts(string? sshConfigFilePath = null)
    {
        var defaultPath = sshConfigFilePath
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "config");

        if (string.IsNullOrWhiteSpace(defaultPath) || !File.Exists(defaultPath))
        {
            return Array.Empty<SshHostEntry>();
        }

        var results = new List<SshHostEntry>();
        var visitedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenAliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        ParseFileRecursive(Path.GetFullPath(defaultPath), visitedFiles, seenAliases, results);
        return results;
    }

    private static void ParseFileRecursive(
        string filePath,
        HashSet<string> visitedFiles,
        HashSet<string> seenAliases,
        List<SshHostEntry> output)
    {
        if (!visitedFiles.Add(filePath) || !File.Exists(filePath))
        {
            return;
        }

        var baseDir = Path.GetDirectoryName(filePath) ?? string.Empty;
        List<string> currentAliases = new();
        string? hostName = null;
        string? user = null;
        int? port = null;
        string? dynamicForward = null;

        void FlushCurrentBlock()
        {
            foreach (var alias in currentAliases)
            {
                if (seenAliases.Add(alias))
                {
                    output.Add(new SshHostEntry(alias, hostName, user, port, dynamicForward, filePath));
                }
            }

            currentAliases = new List<string>();
            hostName = null;
            user = null;
            port = null;
            dynamicForward = null;
        }

        string[] lines;
        try
        {
            lines = File.ReadAllLines(filePath);
        }
        catch
        {
            return;
        }

        foreach (var rawLine in lines)
        {
            var line = StripComments(rawLine).Trim();
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            var (key, value) = SplitDirective(line);
            if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(value))
            {
                continue;
            }

            if (key.Equals("Include", StringComparison.OrdinalIgnoreCase))
            {
                FlushCurrentBlock();
                foreach (var includeTarget in ExpandIncludeFiles(baseDir, value))
                {
                    ParseFileRecursive(includeTarget, visitedFiles, seenAliases, output);
                }
                continue;
            }

            if (key.Equals("Match", StringComparison.OrdinalIgnoreCase))
            {
                FlushCurrentBlock();
                continue;
            }

            if (key.Equals("Host", StringComparison.OrdinalIgnoreCase))
            {
                FlushCurrentBlock();
                foreach (var token in TokenizeValues(value))
                {
                    // 跳过通配符规则（如 Host * 或 Host *.corp）以及取反规则（!host）
                    if (token.Contains('*') || token.Contains('?') || token.StartsWith('!'))
                    {
                        continue;
                    }

                    currentAliases.Add(token);
                }
                continue;
            }

            if (currentAliases.Count == 0)
            {
                continue;
            }

            if (key.Equals("HostName", StringComparison.OrdinalIgnoreCase) && hostName == null)
            {
                hostName = value.Trim('"');
            }
            else if (key.Equals("User", StringComparison.OrdinalIgnoreCase) && user == null)
            {
                user = value.Trim('"');
            }
            else if (key.Equals("Port", StringComparison.OrdinalIgnoreCase) && port == null && int.TryParse(value, out var p))
            {
                port = p;
            }
            else if (key.Equals("DynamicForward", StringComparison.OrdinalIgnoreCase) && dynamicForward == null)
            {
                dynamicForward = value.Trim('"');
            }
        }

        FlushCurrentBlock();
    }

    private static IEnumerable<string> ExpandIncludeFiles(string baseDir, string patternText)
    {
        foreach (var rawToken in TokenizeValues(patternText))
        {
            var expanded = rawToken;
            if (expanded.StartsWith("~/", StringComparison.Ordinal) || expanded.StartsWith(@"~\", StringComparison.Ordinal))
            {
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                expanded = Path.Combine(home, expanded[2..]);
            }
            else if (!Path.IsPathRooted(expanded))
            {
                expanded = Path.Combine(baseDir, expanded);
            }

            var dir = Path.GetDirectoryName(expanded);
            var filePattern = Path.GetFileName(expanded);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir) || string.IsNullOrEmpty(filePattern))
            {
                continue;
            }

            string[] matchedFiles;
            try
            {
                matchedFiles = Directory.GetFiles(dir, filePattern).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToArray();
            }
            catch
            {
                continue;
            }

            foreach (var f in matchedFiles)
            {
                yield return Path.GetFullPath(f);
            }
        }
    }

    private static string StripComments(string line)
    {
        var inQuotes = false;
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == '"')
            {
                inQuotes = !inQuotes;
            }
            else if (line[i] == '#' && !inQuotes)
            {
                return line[..i];
            }
        }

        return line;
    }

    private static (string Key, string Value) SplitDirective(string line)
    {
        var idx = 0;
        while (idx < line.Length && !char.IsWhiteSpace(line[idx]) && line[idx] != '=')
        {
            idx++;
        }

        if (idx == 0 || idx >= line.Length)
        {
            return (string.Empty, string.Empty);
        }

        var key = line[..idx];
        var rest = line[idx..].TrimStart();
        if (rest.StartsWith('='))
        {
            rest = rest[1..].TrimStart();
        }

        return (key, rest);
    }

    private static IEnumerable<string> TokenizeValues(string text)
    {
        var current = new List<char>();
        var inQuotes = false;
        foreach (var ch in text)
        {
            if (ch == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }

            if (char.IsWhiteSpace(ch) && !inQuotes)
            {
                if (current.Count > 0)
                {
                    yield return new string(current.ToArray());
                    current.Clear();
                }
            }
            else
            {
                current.Add(ch);
            }
        }

        if (current.Count > 0)
        {
            yield return new string(current.ToArray());
        }
    }
}
