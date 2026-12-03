using System.Net;
using System.Runtime.InteropServices;
using ProxiFyreWorkbench.Core.Models;
using ProxiFyreWorkbench.Core.Services;

namespace ProxiFyreWorkbench.Core.Interop;

/// <summary>
/// 调用 Windows iphlpapi.dll (GetExtendedTcpTable / GetExtendedUdpTable) 读取当前系统活动套接字及所属 PID。
/// 用于精确核实客户端进程组、专用 Chrome 进程组以及 ProxiFyre 引擎是否产生了真实的代理连接。
/// </summary>
public sealed class WindowsNetworkTableProvider : INetworkTableProvider
{
    private const int AF_INET = 2;
    private const int AF_INET6 = 23;
    private const int TCP_TABLE_OWNER_PID_ALL = 5;
    private const int UDP_TABLE_OWNER_PID = 1;
    private const uint MIB_TCP_STATE_ESTAB = 5;

    public IReadOnlyList<TcpConnectionRecord> GetTcpConnections()
    {
        if (!OperatingSystem.IsWindows())
        {
            return Array.Empty<TcpConnectionRecord>();
        }

        var records = new List<TcpConnectionRecord>(128);
        ReadTcpIpv4Table(records);
        ReadTcpIpv6Table(records);
        return records;
    }

    public IReadOnlyList<UdpEndpointRecord> GetUdpEndpoints()
    {
        if (!OperatingSystem.IsWindows())
        {
            return Array.Empty<UdpEndpointRecord>();
        }

        var records = new List<UdpEndpointRecord>(64);
        ReadUdpIpv4Table(records);
        ReadUdpIpv6Table(records);
        return records;
    }

    private static void ReadTcpIpv4Table(List<TcpConnectionRecord> output)
    {
        int bufferSize = 0;
        GetExtendedTcpTable(IntPtr.Zero, ref bufferSize, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0);
        if (bufferSize <= 0)
        {
            return;
        }

        var buffer = Marshal.AllocHGlobal(bufferSize);
        try
        {
            if (GetExtendedTcpTable(buffer, ref bufferSize, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0) != 0)
            {
                return;
            }

            var rowCount = Marshal.ReadInt32(buffer);
            var rowPtr = IntPtr.Add(buffer, 4);
            var rowSize = Marshal.SizeOf<MIB_TCPROW_OWNER_PID>();

            for (var i = 0; i < rowCount; i++)
            {
                var row = Marshal.PtrToStructure<MIB_TCPROW_OWNER_PID>(rowPtr);
                output.Add(new TcpConnectionRecord(
                    LocalAddress: new IPAddress(row.localAddr).ToString(),
                    LocalPort: ConvertNetworkPort(row.localPort),
                    RemoteAddress: new IPAddress(row.remoteAddr).ToString(),
                    RemotePort: ConvertNetworkPort(row.remotePort),
                    OwningPid: (int)row.owningPid,
                    IsEstablished: row.state == MIB_TCP_STATE_ESTAB));

                rowPtr = IntPtr.Add(rowPtr, rowSize);
            }
        }
        catch
        {
            // 忽略瞬时缓冲区变化异常
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static void ReadTcpIpv6Table(List<TcpConnectionRecord> output)
    {
        int bufferSize = 0;
        GetExtendedTcpTable(IntPtr.Zero, ref bufferSize, false, AF_INET6, TCP_TABLE_OWNER_PID_ALL, 0);
        if (bufferSize <= 0)
        {
            return;
        }

        var buffer = Marshal.AllocHGlobal(bufferSize);
        try
        {
            if (GetExtendedTcpTable(buffer, ref bufferSize, false, AF_INET6, TCP_TABLE_OWNER_PID_ALL, 0) != 0)
            {
                return;
            }

            var rowCount = Marshal.ReadInt32(buffer);
            var rowPtr = IntPtr.Add(buffer, 4);
            var rowSize = Marshal.SizeOf<MIB_TCP6ROW_OWNER_PID>();

            for (var i = 0; i < rowCount; i++)
            {
                var row = Marshal.PtrToStructure<MIB_TCP6ROW_OWNER_PID>(rowPtr);
                output.Add(new TcpConnectionRecord(
                    LocalAddress: new IPAddress(row.localAddr).ToString(),
                    LocalPort: ConvertNetworkPort(row.localPort),
                    RemoteAddress: new IPAddress(row.remoteAddr).ToString(),
                    RemotePort: ConvertNetworkPort(row.remotePort),
                    OwningPid: (int)row.owningPid,
                    IsEstablished: row.state == MIB_TCP_STATE_ESTAB));

                rowPtr = IntPtr.Add(rowPtr, rowSize);
            }
        }
        catch
        {
            // 忽略异常
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static void ReadUdpIpv4Table(List<UdpEndpointRecord> output)
    {
        int bufferSize = 0;
        GetExtendedUdpTable(IntPtr.Zero, ref bufferSize, false, AF_INET, UDP_TABLE_OWNER_PID, 0);
        if (bufferSize <= 0)
        {
            return;
        }

        var buffer = Marshal.AllocHGlobal(bufferSize);
        try
        {
            if (GetExtendedUdpTable(buffer, ref bufferSize, false, AF_INET, UDP_TABLE_OWNER_PID, 0) != 0)
            {
                return;
            }

            var rowCount = Marshal.ReadInt32(buffer);
            var rowPtr = IntPtr.Add(buffer, 4);
            var rowSize = Marshal.SizeOf<MIB_UDPROW_OWNER_PID>();

            for (var i = 0; i < rowCount; i++)
            {
                var row = Marshal.PtrToStructure<MIB_UDPROW_OWNER_PID>(rowPtr);
                output.Add(new UdpEndpointRecord(
                    LocalAddress: new IPAddress(row.localAddr).ToString(),
                    LocalPort: ConvertNetworkPort(row.localPort),
                    OwningPid: (int)row.owningPid));

                rowPtr = IntPtr.Add(rowPtr, rowSize);
            }
        }
        catch
        {
            // 忽略异常
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static void ReadUdpIpv6Table(List<UdpEndpointRecord> output)
    {
        int bufferSize = 0;
        GetExtendedUdpTable(IntPtr.Zero, ref bufferSize, false, AF_INET6, UDP_TABLE_OWNER_PID, 0);
        if (bufferSize <= 0)
        {
            return;
        }

        var buffer = Marshal.AllocHGlobal(bufferSize);
        try
        {
            if (GetExtendedUdpTable(buffer, ref bufferSize, false, AF_INET6, UDP_TABLE_OWNER_PID, 0) != 0)
            {
                return;
            }

            var rowCount = Marshal.ReadInt32(buffer);
            var rowPtr = IntPtr.Add(buffer, 4);
            var rowSize = Marshal.SizeOf<MIB_UDP6ROW_OWNER_PID>();

            for (var i = 0; i < rowCount; i++)
            {
                var row = Marshal.PtrToStructure<MIB_UDP6ROW_OWNER_PID>(rowPtr);
                output.Add(new UdpEndpointRecord(
                    LocalAddress: new IPAddress(row.localAddr).ToString(),
                    LocalPort: ConvertNetworkPort(row.localPort),
                    OwningPid: (int)row.owningPid));

                rowPtr = IntPtr.Add(rowPtr, rowSize);
            }
        }
        catch
        {
            // 忽略异常
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static int ConvertNetworkPort(uint networkOrderPort)
        => (ushort)IPAddress.NetworkToHostOrder((short)(networkOrderPort & 0xFFFF));

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_TCPROW_OWNER_PID
    {
        public uint state;
        public uint localAddr;
        public uint localPort;
        public uint remoteAddr;
        public uint remotePort;
        public uint owningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_TCP6ROW_OWNER_PID
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public byte[] localAddr;
        public uint localScopeId;
        public uint localPort;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public byte[] remoteAddr;
        public uint remoteScopeId;
        public uint remotePort;
        public uint state;
        public uint owningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_UDPROW_OWNER_PID
    {
        public uint localAddr;
        public uint localPort;
        public uint owningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_UDP6ROW_OWNER_PID
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public byte[] localAddr;
        public uint localScopeId;
        public uint localPort;
        public uint owningPid;
    }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(
        IntPtr pTcpTable,
        ref int dwOutBufLen,
        bool sort,
        int ipVersion,
        int tblClass,
        uint reserved);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedUdpTable(
        IntPtr pUdpTable,
        ref int dwOutBufLen,
        bool sort,
        int ipVersion,
        int tblClass,
        uint reserved);
}
