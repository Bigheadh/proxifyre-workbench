using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using ProxiFyreWorkbench.Core.Models;

namespace ProxiFyreWorkbench.Core.Interop;

/// <summary>
/// 高性能本机进程树与命令行快照读取器：
/// 使用 Toolhelp32 获取进程及父进程关系，使用 QueryFullProcessImageName 获取完整路径，
/// 并针对 chrome.exe 使用进程命令行信息精确区分“专用 Chrome”与“日常办公 Chrome”（毫秒级完成，避免 WMI 高延迟）。
/// </summary>
public sealed class WindowsProcessInspector
{
    private const uint TH32CS_SNAPPROCESS = 0x00000002;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint PROCESS_VM_READ = 0x0010;
    private const int ProcessCommandLineInformation = 60;

    public IReadOnlyList<ProcessNodeInfo> CaptureSnapshot()
    {
        if (!OperatingSystem.IsWindows())
        {
            return CaptureCrossPlatformFallback();
        }

        var results = new List<ProcessNodeInfo>(256);
        var snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snapshot == IntPtr.Zero || snapshot == new IntPtr(-1))
        {
            return CaptureCrossPlatformFallback();
        }

        try
        {
            var entry = new PROCESSENTRY32
            {
                dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32>()
            };

            if (!Process32First(snapshot, ref entry))
            {
                return results;
            }

            do
            {
                var pid = (int)entry.th32ProcessID;
                var ppid = (int)entry.th32ParentProcessID;
                var name = entry.szExeFile ?? string.Empty;

                if (pid <= 4)
                {
                    continue;
                }

                string? fullPath = null;
                string? cmdLine = null;

                var hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
                if (hProc != IntPtr.Zero)
                {
                    try
                    {
                        fullPath = TryQueryFullProcessImageName(hProc);
                        // 仅对 chrome.exe 读取命令行，用于区分独立配置目录与日常办公窗口，保持极低系统开销
                        if (name.Equals("chrome.exe", StringComparison.OrdinalIgnoreCase))
                        {
                            cmdLine = TryReadProcessCommandLine(hProc);
                        }
                    }
                    finally
                    {
                        CloseHandle(hProc);
                    }
                }

                results.Add(new ProcessNodeInfo(pid, ppid, name, fullPath, cmdLine));
            } while (Process32Next(snapshot, ref entry));
        }
        finally
        {
            CloseHandle(snapshot);
        }

        return results;
    }

    private static IReadOnlyList<ProcessNodeInfo> CaptureCrossPlatformFallback()
    {
        var list = new List<ProcessNodeInfo>();
        try
        {
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    string? path = null;
                    try
                    {
                        path = p.MainModule?.FileName;
                    }
                    catch
                    {
                        // 忽略无权限读取模块路径的系统进程
                    }

                    list.Add(new ProcessNodeInfo(p.Id, 0, p.ProcessName, path));
                }
                catch
                {
                    // 忽略瞬时退出进程
                }
                finally
                {
                    p.Dispose();
                }
            }
        }
        catch
        {
            // 忽略异常
        }

        return list;
    }

    private static string? TryQueryFullProcessImageName(IntPtr processHandle)
    {
        var sb = new StringBuilder(1024);
        var capacity = (uint)sb.Capacity;
        return QueryFullProcessImageName(processHandle, 0, sb, ref capacity) && capacity > 0
            ? sb.ToString(0, (int)capacity)
            : null;
    }

    /// <summary>
    /// 使用 Windows 8.1+ 原生支持的 NtQueryInformationProcess(ProcessCommandLineInformation = 60)
    /// 仅需 PROCESS_QUERY_LIMITED_INFORMATION 权限即可读取同用户进程的完整命令行，无需跨进程 ReadProcessMemory。
    /// </summary>
    private static string? TryReadProcessCommandLine(IntPtr processHandle)
    {
        int returnLength = 0;
        NtQueryInformationProcess(processHandle, ProcessCommandLineInformation, IntPtr.Zero, 0, ref returnLength);
        if (returnLength <= 0 || returnLength > 65536)
        {
            return null;
        }

        var buffer = Marshal.AllocHGlobal(returnLength);
        try
        {
            var status = NtQueryInformationProcess(processHandle, ProcessCommandLineInformation, buffer, returnLength, ref returnLength);
            if (status != 0)
            {
                return null;
            }

            var unicodeStr = Marshal.PtrToStructure<UNICODE_STRING>(buffer);
            if (unicodeStr.Buffer == IntPtr.Zero || unicodeStr.Length == 0)
            {
                return null;
            }

            return Marshal.PtrToStringUni(unicodeStr.Buffer, unicodeStr.Length / 2);
        }
        catch
        {
            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UNICODE_STRING
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32First(IntPtr hSnapshot, ref PROCESSENTRY32 lppe);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32Next(IntPtr hSnapshot, ref PROCESSENTRY32 lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(
        IntPtr processHandle,
        int processInformationClass,
        IntPtr processInformation,
        int processInformationLength,
        ref int returnLength);
}
