using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Balsoft.Hive.BDC.Hosting;

/// <summary>Whether a TCP port is taken on this machine, and on Windows by which program.</summary>
public static class PortOwner
{
    public static bool InUse(int port)
    {
        try
        {
            if (IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(e => e.Port == port)) return true;
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or NetworkInformationException) { }
        foreach (var address in new[] { IPAddress.Loopback, IPAddress.Any })
        {
            var probe = new TcpListener(address, port);
            if (OperatingSystem.IsWindows()) probe.ExclusiveAddressUse = true;
            try { probe.Start(); }
            catch (SocketException) { return true; }
            finally { probe.Stop(); }
        }
        return false;
    }

    /// <summary>The name of the program that listens on the port; null when unknown (not Windows, no listener, no access).</summary>
    public static string? Name(int port)
    {
        if (!OperatingSystem.IsWindows()) return null;
        int? pid = ListeningProcess(port);
        if (pid is null) return null;
        try
        {
            using var process = Process.GetProcessById(pid.Value);
            return $"{process.ProcessName} (process {pid})";
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return $"process {pid}"; }
    }

    private const int AfInet = 2;
    private const int TcpTableOwnerPidListener = 3;

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool order, int family, int tableClass, uint reserved);

    private static int? ListeningProcess(int port)
    {
        int size = 0;
        GetExtendedTcpTable(IntPtr.Zero, ref size, false, AfInet, TcpTableOwnerPidListener, 0);
        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedTcpTable(buffer, ref size, false, AfInet, TcpTableOwnerPidListener, 0) != 0) return null;
            int rows = Marshal.ReadInt32(buffer);
            // MIB_TCPROW_OWNER_PID: state, local address, local port, remote address, remote port, owning pid (six DWORDs).
            for (int i = 0; i < rows; i++)
            {
                IntPtr row = buffer + 4 + i * 24;
                int raw = Marshal.ReadInt32(row + 8);
                int rowPort = ((raw & 0xFF) << 8) | ((raw >> 8) & 0xFF);
                if (rowPort == port) return Marshal.ReadInt32(row + 20);
            }
            return null;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }
}