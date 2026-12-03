using System.Diagnostics;
using System.Net.Sockets;
using ProxiFyreWorkbench.Core.Models;

namespace ProxiFyreWorkbench.Core.Services;

/// <summary>
/// 本地共享 SOCKS5 代理协议级健康探测器：
/// 执行标准 RFC 1928 SOCKS5 握手（而非单纯端口连通探测），避免本地非 SOCKS 进程占用端口时假装代理可用。
/// </summary>
public sealed class Socks5HealthProbe
{
    public async Task<Socks5ProbeResult> ProbeAsync(
        string host,
        int port,
        bool allowAuthMethod = true,
        int timeoutMilliseconds = 900,
        CancellationToken cancellationToken = default)
    {
        var cleanHost = string.IsNullOrWhiteSpace(host) ? "127.0.0.1" : host.Trim();
        var endpointLabel = $"{cleanHost}:{port}";

        if (port is <= 0 or > 65535)
        {
            return new Socks5ProbeResult(
                Socks5EndpointStatus.Unavailable,
                endpointLabel,
                null,
                "端口配置无效",
                "请在设置中填写 1 ~ 65535 之间的 SOCKS5 端口号。");
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeoutMilliseconds);

        var sw = Stopwatch.StartNew();
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(cleanHost, port, cts.Token).ConfigureAwait(false);
            var stream = client.GetStream();

            // 发送 RFC 1928 SOCKS5 握手报文：VER=0x05, NMETHODS, METHODS=[0x00 无认证, 可选 0x02 用户名密码]
            byte[] greeting = allowAuthMethod
                ? new byte[] { 0x05, 0x02, 0x00, 0x02 }
                : new byte[] { 0x05, 0x01, 0x00 };

            await stream.WriteAsync(greeting, cts.Token).ConfigureAwait(false);
            await stream.FlushAsync(cts.Token).ConfigureAwait(false);

            var reply = new byte[2];
            var readTotal = 0;
            while (readTotal < 2)
            {
                var n = await stream.ReadAsync(reply.AsMemory(readTotal, 2 - readTotal), cts.Token).ConfigureAwait(false);
                if (n == 0)
                {
                    break;
                }
                readTotal += n;
            }

            sw.Stop();
            var latency = Math.Max(1, (int)sw.ElapsedMilliseconds);

            if (readTotal == 2 && reply[0] == 0x05 && (reply[1] == 0x00 || (allowAuthMethod && reply[1] == 0x02)))
            {
                return new Socks5ProbeResult(
                    Socks5EndpointStatus.Ready,
                    endpointLabel,
                    latency,
                    $"本地 SOCKS5 代理已就绪 ({endpointLabel})",
                    $"握手响应 {latency} ms");
            }

            return new Socks5ProbeResult(
                Socks5EndpointStatus.ProtocolMismatch,
                endpointLabel,
                latency,
                $"端口 {endpointLabel} 已监听但并非有效 SOCKS5 代理",
                "目标端口未返回有效的 SOCKS5 握手响应，请检查端口是否被其他服务占用或需要认证。");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new Socks5ProbeResult(
                Socks5EndpointStatus.Unavailable,
                endpointLabel,
                null,
                $"本地代理未就绪 ({endpointLabel} 连接超时)",
                "请先启动您现有的本地 SOCKS5 隧道，或使用面板右侧选择本机 SSH 主机建立隧道。");
        }
        catch (SocketException ex)
        {
            return new Socks5ProbeResult(
                Socks5EndpointStatus.Unavailable,
                endpointLabel,
                null,
                $"本地代理未就绪 ({endpointLabel} 未监听)",
                $"尚未检测到可用的 SOCKS5 服务（{ex.SocketErrorCode}）。");
        }
        catch (Exception ex)
        {
            return new Socks5ProbeResult(
                Socks5EndpointStatus.Unavailable,
                endpointLabel,
                null,
                $"本地代理不可用 ({endpointLabel})",
                ex.Message);
        }
    }
}
