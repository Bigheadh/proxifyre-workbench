using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using ProxiFyreWorkbench.Core.Interop;
using ProxiFyreWorkbench.Core.Models;

namespace ProxiFyreWorkbench.Core.Services;

/// <summary>
/// 统一封装 ProxiFyre 核心引擎进程的直接运行与单次提权守护进程通信（Named Pipe IPC），
/// 并实时尾随读取 logs/logfile.txt 与标准输出，确保捕获全部规则关联与连接转发日志。
/// </summary>
public interface IProxiFyreEngineRunner : IDisposable
{
    event Action<string>? EngineLogReceived;
    event Action<bool, int?>? EngineStateChanged;

    bool IsRunning { get; }
    int? EngineProcessId { get; }
    string? LastErrorMessage { get; }

    Task<bool> ApplyAndStartAsync(string proxiFyreExePath, string configJson, EngineExecutionMode mode, CancellationToken cancellationToken = default);
    Task StopAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// 在当前进程权限下直接托管 ProxiFyre.exe（支持管理员直接启动或 --allow-not-admin 受限启动，并尾随读取 NLog 文件）。
/// </summary>
public sealed class DirectProxiFyreRunner : IProxiFyreEngineRunner
{
    private readonly ChildProcessTracker _jobTracker = new();
    private readonly object _sync = new();
    private Process? _process;
    private CancellationTokenSource? _logTailCts;
    private Task? _logTailTask;

    public event Action<string>? EngineLogReceived;
    public event Action<bool, int?>? EngineStateChanged;

    public bool IsRunning
    {
        get
        {
            lock (_sync)
            {
                return _process is { HasExited: false };
            }
        }
    }

    public int? EngineProcessId
    {
        get
        {
            lock (_sync)
            {
                return _process is { HasExited: false } p ? p.Id : null;
            }
        }
    }

    public string? LastErrorMessage { get; private set; }

    public async Task<bool> ApplyAndStartAsync(
        string proxiFyreExePath,
        string configJson,
        EngineExecutionMode mode,
        CancellationToken cancellationToken = default)
    {
        await StopAsync(cancellationToken).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(proxiFyreExePath) || !File.Exists(proxiFyreExePath))
        {
            LastErrorMessage = $"未找到 ProxiFyre 核心程序：{proxiFyreExePath}";
            EngineLogReceived?.Invoke(LastErrorMessage);
            return false;
        }

        var workDir = Path.GetDirectoryName(Path.GetFullPath(proxiFyreExePath))!;
        Directory.CreateDirectory(workDir);

        var configPath = Path.Combine(workDir, "app-config.json");
        if (File.Exists(configPath))
        {
            File.Copy(configPath, configPath + ".bak", overwrite: true);
        }

        var tmpPath = configPath + ".tmp";
        await File.WriteAllTextAsync(tmpPath, configJson, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        File.Move(tmpPath, configPath, overwrite: true);

        var logFilePath = Path.Combine(workDir, "logs", "logfile.txt");
        long initialLogOffset = File.Exists(logFilePath) ? new FileInfo(logFilePath).Length : 0L;

        var startInfo = new ProcessStartInfo
        {
            FileName = proxiFyreExePath,
            WorkingDirectory = workDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        if (mode == EngineExecutionMode.LimitedNonAdmin && !PrivilegeHelper.IsCurrentProcessElevated())
        {
            startInfo.ArgumentList.Add("--allow-not-admin");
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
                EngineLogReceived?.Invoke(e.Data);
            }
        };

        proc.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
            {
                LastErrorMessage = e.Data;
                EngineLogReceived?.Invoke($"[STDERR] {e.Data}");
            }
        };

        proc.Exited += (_, _) =>
        {
            EngineLogReceived?.Invoke($"ProxiFyre 核心进程已停止（退出码：{SafeExitCode(proc)}）。");
            EngineStateChanged?.Invoke(false, null);
        };

        try
        {
            if (!proc.Start())
            {
                LastErrorMessage = "无法启动 ProxiFyre.exe 进程。";
                return false;
            }

            _jobTracker.AddProcess(proc);
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            var tailCts = new CancellationTokenSource();
            lock (_sync)
            {
                _process = proc;
                _logTailCts = tailCts;
                _logTailTask = Task.Run(() => TailNLogFileLoopAsync(logFilePath, initialLogOffset, tailCts.Token), tailCts.Token);
            }

            LastErrorMessage = null;
            EngineStateChanged?.Invoke(true, proc.Id);

            // 轮询最多 1.2 秒（每 100ms 检查一次）：兼容 .NET Framework 冷启动耗时，同时准确捕获缺少 NDISAPI 驱动时的退出
            for (var attempt = 0; attempt < 12; attempt++)
            {
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
                if (proc.HasExited)
                {
                    LastErrorMessage ??= $"ProxiFyre 启动后退出（退出码 {SafeExitCode(proc)}），请确认已安装并启动 Windows Packet Filter (NDISAPI) 驱动。";
                    EngineStateChanged?.Invoke(false, null);
                    return false;
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            LastErrorMessage = $"启动 ProxiFyre 失败：{ex.Message}";
            EngineLogReceived?.Invoke(LastErrorMessage);
            proc.Dispose();
            return false;
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        Process? proc;
        CancellationTokenSource? tailCts;
        Task? tailTask;

        lock (_sync)
        {
            proc = _process;
            _process = null;
            tailCts = _logTailCts;
            _logTailCts = null;
            tailTask = _logTailTask;
            _logTailTask = null;
        }

        if (tailCts != null)
        {
            await tailCts.CancelAsync().ConfigureAwait(false);
            if (tailTask != null)
            {
                try
                {
                    await tailTask.ConfigureAwait(false);
                }
                catch
                {
                    // 忽略取消异常
                }
            }
            tailCts.Dispose();
        }

        if (proc != null)
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                    await proc.WaitForExitAsync(cancellationToken).WaitAsync(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
                }
            }
            catch
            {
                // 忽略超时或已退出
            }
            finally
            {
                proc.Dispose();
            }

            EngineStateChanged?.Invoke(false, null);
        }
    }

    public void Dispose()
    {
        try
        {
            StopAsync().GetAwaiter().GetResult();
        }
        catch
        {
            // 忽略异常
        }

        _jobTracker.Dispose();
    }

    private async Task TailNLogFileLoopAsync(string logFilePath, long startOffset, CancellationToken ct)
    {
        var offset = startOffset;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (File.Exists(logFilePath))
                {
                    var info = new FileInfo(logFilePath);
                    if (info.Length < offset)
                    {
                        offset = 0; // 日志发生轮转
                    }

                    if (info.Length > offset)
                    {
                        await using var fs = new FileStream(logFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        fs.Seek(offset, SeekOrigin.Begin);
                        using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 4096, leaveOpen: true);
                        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
                        {
                            if (!string.IsNullOrWhiteSpace(line))
                            {
                                EngineLogReceived?.Invoke(line);
                            }
                        }

                        offset = fs.Position;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // 忽略文件瞬时锁冲突
            }

            try
            {
                await Task.Delay(250, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private static int SafeExitCode(Process proc)
    {
        try
        {
            return proc.ExitCode;
        }
        catch
        {
            return -1;
        }
    }
}

/// <summary>
/// 自适应引擎运行器：
/// 当需要提权守护（ElevatedDaemon）且当前界面运行于普通用户令牌时，按需拉起单次 UAC 提权的自身后台宿主 (--engine-host)，
/// 后续开关代理均通过已建立的命名管道极速热重载，不再重复弹出 UAC，同时保证主界面启动客户端与 Chrome 始终处于普通用户身份。
/// </summary>
public sealed class AdaptiveProxiFyreRunner : IProxiFyreEngineRunner
{
    private readonly DirectProxiFyreRunner _directRunner = new();
    private readonly string _hostExecutablePath;
    private Process? _elevatedHostProcess;
    private NamedPipeClientStream? _pipeClient;
    private StreamWriter? _pipeWriter;
    private CancellationTokenSource? _pipeReaderCts;
    private string? _sessionToken;

    public event Action<string>? EngineLogReceived;
    public event Action<bool, int?>? EngineStateChanged;

    public bool IsRunning { get; private set; }
    public int? EngineProcessId { get; private set; }
    public string? LastErrorMessage { get; private set; }

    public AdaptiveProxiFyreRunner(string? hostExecutablePath = null)
    {
        _hostExecutablePath = hostExecutablePath ?? Environment.ProcessPath ?? string.Empty;

        _directRunner.EngineLogReceived += line => EngineLogReceived?.Invoke(line);
        _directRunner.EngineStateChanged += (running, pid) =>
        {
            IsRunning = running;
            EngineProcessId = pid;
            EngineStateChanged?.Invoke(running, pid);
        };
    }

    public async Task<bool> ApplyAndStartAsync(
        string proxiFyreExePath,
        string configJson,
        EngineExecutionMode mode,
        CancellationToken cancellationToken = default)
    {
        // 若当前已是管理员，或用户选择了 --allow-not-admin 受限模式，直接本地进程内托管
        if (!OperatingSystem.IsWindows() || PrivilegeHelper.IsCurrentProcessElevated() || mode == EngineExecutionMode.LimitedNonAdmin)
        {
            var ok = await _directRunner.ApplyAndStartAsync(proxiFyreExePath, configJson, mode, cancellationToken).ConfigureAwait(false);
            LastErrorMessage = _directRunner.LastErrorMessage;
            return ok;
        }

        // 普通用户 + 提权守护模式：确保提权宿主管道已连接
        if (!await EnsureElevatedHostConnectedAsync(cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        try
        {
            await SendPipeCommandAsync(new PipeEnvelope
            {
                Token = _sessionToken!,
                Command = "apply",
                ExecutablePath = Path.GetFullPath(proxiFyreExePath),
                ConfigJson = configJson
            }, cancellationToken).ConfigureAwait(false);

            // 等待守护进程回报引擎运行状态
            for (var i = 0; i < 20; i++)
            {
                await Task.Delay(120, cancellationToken).ConfigureAwait(false);
                if (IsRunning)
                {
                    return true;
                }
            }

            return IsRunning;
        }
        catch (Exception ex)
        {
            LastErrorMessage = $"与提权分流宿主通信失败：{ex.Message}";
            EngineLogReceived?.Invoke(LastErrorMessage);
            return false;
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (_directRunner.IsRunning)
        {
            await _directRunner.StopAsync(cancellationToken).ConfigureAwait(false);
        }

        if (_pipeClient is { IsConnected: true } && _sessionToken != null)
        {
            try
            {
                await SendPipeCommandAsync(new PipeEnvelope
                {
                    Token = _sessionToken,
                    Command = "stop"
                }, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // 忽略管道断开异常
            }
        }
    }

    public void Dispose()
    {
        try
        {
            if (_pipeClient is { IsConnected: true } && _sessionToken != null)
            {
                SendPipeCommandAsync(new PipeEnvelope { Token = _sessionToken, Command = "shutdown" }, CancellationToken.None)
                    .GetAwaiter().GetResult();
            }
        }
        catch
        {
            // 忽略异常
        }

        _pipeReaderCts?.Cancel();
        _pipeWriter?.Dispose();
        _pipeClient?.Dispose();

        try
        {
            if (_elevatedHostProcess is { HasExited: false })
            {
                _elevatedHostProcess.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // 忽略跨权限进程结束限制（宿主在检测到管道关闭或父进程退出后也会自动退出）
        }
        finally
        {
            _elevatedHostProcess?.Dispose();
        }

        _directRunner.Dispose();
    }

    private async Task<bool> EnsureElevatedHostConnectedAsync(CancellationToken ct)
    {
        if (_pipeClient is { IsConnected: true })
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(_hostExecutablePath) || !File.Exists(_hostExecutablePath))
        {
            LastErrorMessage = "无法定位工作台自身可执行文件路径以启动提权守护宿主。";
            return false;
        }

        var pipeName = $"pfwb-engine-{Guid.NewGuid():N}";
        _sessionToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var parentPid = Environment.ProcessId;

        EngineLogReceived?.Invoke("正在请求管理员权限以启动 ProxiFyre 分流守护宿主（本次会话仅需授权一次）...");

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = _hostExecutablePath,
                Arguments = $"--engine-host --pipe {pipeName} --parent-pid {parentPid} --token {_sessionToken}",
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };

            _elevatedHostProcess = Process.Start(psi);
            if (_elevatedHostProcess == null)
            {
                LastErrorMessage = "未能启动提权守护宿主。";
                return false;
            }

            var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await client.ConnectAsync(8000, ct).ConfigureAwait(false);

            _pipeClient = client;
            _pipeWriter = new StreamWriter(client, new UTF8Encoding(false)) { AutoFlush = true };
            _pipeReaderCts = new CancellationTokenSource();
            _ = Task.Run(() => ReadEventsFromHostLoopAsync(client, _pipeReaderCts.Token));

            LastErrorMessage = null;
            return true;
        }
        catch (Exception ex)
        {
            LastErrorMessage = $"未授予管理员权限或守护宿主启动失败：{ex.Message}";
            EngineLogReceived?.Invoke(LastErrorMessage);
            return false;
        }
    }

    private async Task SendPipeCommandAsync(PipeEnvelope envelope, CancellationToken ct)
    {
        if (_pipeWriter == null)
        {
            throw new InvalidOperationException("命名管道尚未就绪。");
        }

        var line = JsonSerializer.Serialize(envelope);
        await _pipeWriter.WriteLineAsync(line.AsMemory(), ct).ConfigureAwait(false);
    }

    private async Task ReadEventsFromHostLoopAsync(NamedPipeClientStream pipe, CancellationToken ct)
    {
        using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
        while (!ct.IsCancellationRequested && pipe.IsConnected)
        {
            try
            {
                var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (line == null)
                {
                    break;
                }

                var evt = JsonSerializer.Deserialize<PipeEventMessage>(line);
                if (evt == null)
                {
                    continue;
                }

                if (evt.Kind == "log" && !string.IsNullOrWhiteSpace(evt.Message))
                {
                    EngineLogReceived?.Invoke(evt.Message);
                }
                else if (evt.Kind == "state")
                {
                    IsRunning = evt.IsRunning;
                    EngineProcessId = evt.Pid;
                    LastErrorMessage = evt.ErrorMessage;
                    EngineStateChanged?.Invoke(evt.IsRunning, evt.Pid);
                }
            }
            catch
            {
                break;
            }
        }

        IsRunning = false;
        EngineProcessId = null;
        EngineStateChanged?.Invoke(false, null);
    }
}

/// <summary>
/// 当进程以 --engine-host 参数启动时运行的后台提权服务端。
/// 当父进程退出或收到 shutdown 指令时自动清理 ProxiFyre.exe 并退出。
/// </summary>
public static class ElevatedEngineHostDaemon
{
    public static async Task<int> RunAsync(string[] args)
    {
        string? pipeName = null;
        string? expectedToken = null;
        int parentPid = -1;

        for (var i = 0; i < args.Length - 1; i++)
        {
            switch (args[i])
            {
                case "--pipe":
                    pipeName = args[++i];
                    break;
                case "--token":
                    expectedToken = args[++i];
                    break;
                case "--parent-pid":
                    int.TryParse(args[++i], out parentPid);
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(pipeName) || string.IsNullOrWhiteSpace(expectedToken) || parentPid <= 0)
        {
            return 87;
        }

        using var runner = new DirectProxiFyreRunner();
        using var cts = new CancellationTokenSource();

        await using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var writerLock = new SemaphoreSlim(1, 1);
        StreamWriter? eventWriter = null;

        async Task EmitAsync(PipeEventMessage msg)
        {
            if (eventWriter == null || !server.IsConnected)
            {
                return;
            }

            await writerLock.WaitAsync().ConfigureAwait(false);
            try
            {
                await eventWriter.WriteLineAsync(JsonSerializer.Serialize(msg)).ConfigureAwait(false);
            }
            catch
            {
                // 忽略写入异常
            }
            finally
            {
                writerLock.Release();
            }
        }

        runner.EngineLogReceived += log => _ = EmitAsync(new PipeEventMessage { Kind = "log", Message = log });
        runner.EngineStateChanged += (running, pid) => _ = EmitAsync(new PipeEventMessage
        {
            Kind = "state",
            IsRunning = running,
            Pid = pid,
            ErrorMessage = runner.LastErrorMessage
        });

        // 监控父进程生命周期：若界面主进程异常退出，守护进程立即回收 ProxiFyre 并退出
        _ = Task.Run(async () =>
        {
            try
            {
                using var parent = Process.GetProcessById(parentPid);
                await parent.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
            catch
            {
                // 父进程已不存在
            }

            await cts.CancelAsync().ConfigureAwait(false);
        });

        try
        {
            await server.WaitForConnectionAsync(cts.Token).ConfigureAwait(false);
            eventWriter = new StreamWriter(server, new UTF8Encoding(false)) { AutoFlush = true };
            using var reader = new StreamReader(server, Encoding.UTF8, leaveOpen: true);

            while (!cts.IsCancellationRequested && server.IsConnected)
            {
                var line = await reader.ReadLineAsync(cts.Token).ConfigureAwait(false);
                if (line == null)
                {
                    break;
                }

                var cmd = JsonSerializer.Deserialize<PipeEnvelope>(line);
                if (cmd == null || !CryptographicOperations.FixedTimeEquals(
                        Encoding.UTF8.GetBytes(cmd.Token ?? string.Empty),
                        Encoding.UTF8.GetBytes(expectedToken)))
                {
                    continue;
                }

                if (cmd.Command == "apply" && !string.IsNullOrWhiteSpace(cmd.ExecutablePath) && !string.IsNullOrWhiteSpace(cmd.ConfigJson))
                {
                    // 仅允许启动名为 ProxiFyre.exe 的可执行文件，防止任意进程执行风险
                    if (!Path.GetFileName(cmd.ExecutablePath).Equals("ProxiFyre.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        await EmitAsync(new PipeEventMessage
                        {
                            Kind = "state",
                            IsRunning = false,
                            ErrorMessage = "安全限制：守护宿主仅允许启动 ProxiFyre.exe。"
                        }).ConfigureAwait(false);
                        continue;
                    }

                    var started = await runner.ApplyAndStartAsync(cmd.ExecutablePath, cmd.ConfigJson, EngineExecutionMode.ElevatedDaemon, cts.Token).ConfigureAwait(false);
                    if (!started)
                    {
                        await EmitAsync(new PipeEventMessage
                        {
                            Kind = "state",
                            IsRunning = false,
                            ErrorMessage = runner.LastErrorMessage
                        }).ConfigureAwait(false);
                    }
                }
                else if (cmd.Command == "stop")
                {
                    await runner.StopAsync(cts.Token).ConfigureAwait(false);
                }
                else if (cmd.Command == "shutdown")
                {
                    await runner.StopAsync(CancellationToken.None).ConfigureAwait(false);
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常取消退出
        }
        finally
        {
            await runner.StopAsync(CancellationToken.None).ConfigureAwait(false);
        }

        return 0;
    }
}

public static class PrivilegeHelper
{
    public static bool IsCurrentProcessElevated()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }
}

internal sealed class PipeEnvelope
{
    public string Token { get; set; } = string.Empty;
    public string Command { get; set; } = string.Empty;
    public string? ExecutablePath { get; set; }
    public string? ConfigJson { get; set; }
}

internal sealed class PipeEventMessage
{
    public string Kind { get; set; } = string.Empty;
    public bool IsRunning { get; set; }
    public int? Pid { get; set; }
    public string? Message { get; set; }
    public string? ErrorMessage { get; set; }
}
