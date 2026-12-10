using System.ComponentModel;
using System.Net;
using System.Runtime.InteropServices;

namespace Nexus.Orchestrator.Core.Processes;

/// <summary>
/// Maps a listening TCP port to its owning process, which is how the orchestrator finds the
/// real server behind `mvn spring-boot:run` / `npm run dev` (both fork a child).
/// Uses the IP Helper API instead of shelling out to netstat.
/// </summary>
public static class PortInspector
{
    private const int AfInet = 2;
    private const int AfInet6 = 23;
    private const int TcpTableOwnerPidListener = 3;
    private const uint ErrorInsufficientBuffer = 122;

    /// <summary>Returns the PID listening on <paramref name="port"/>, or null when nothing listens.</summary>
    public static int? GetListeningProcessId(int port)
    {
        if (!OperatingSystem.IsWindows() || port is <= 0 or > 65535)
        {
            return null;
        }

        foreach (var (family, rowSize) in new[] { (AfInet, Marshal.SizeOf<MibTcpRowOwnerPid>()), (AfInet6, Marshal.SizeOf<MibTcp6RowOwnerPid>()) })
        {
            var found = TryFindInTable(port, family, rowSize, out var pid);
            if (found)
            {
                return pid;
            }
        }

        return null;
    }

    /// <summary>All listening ports and their owning PIDs.</summary>
    public static IReadOnlyDictionary<int, int> GetListeners()
    {
        var result = new Dictionary<int, int>();

        if (!OperatingSystem.IsWindows())
        {
            return result;
        }

        Collect(AfInet, Marshal.SizeOf<MibTcpRowOwnerPid>(), result);
        Collect(AfInet6, Marshal.SizeOf<MibTcp6RowOwnerPid>(), result);

        return result;
    }

    private static bool TryFindInTable(int port, int family, int rowSize, out int processId)
    {
        processId = 0;
        var buffer = QueryTable(family);
        if (buffer is null)
        {
            return false;
        }

        try
        {
            var table = buffer.Value;
            var count = Marshal.ReadInt32(table);
            var row = IntPtr.Add(table, 4);

            for (var i = 0; i < count; i++)
            {
                var offset = i * rowSize;
                var localPort = (uint)Marshal.ReadInt32(row, offset + (family == AfInet ? 8 : 20));
                if (NetworkPort(localPort) != port)
                {
                    continue;
                }

                processId = Marshal.ReadInt32(row, offset + rowSize - 4);
                return processId > 0;
            }

            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer.Value);
        }
    }

    private static void Collect(int family, int rowSize, Dictionary<int, int> result)
    {
        var buffer = QueryTable(family);
        if (buffer is null)
        {
            return;
        }

        try
        {
            var table = buffer.Value;
            var count = Marshal.ReadInt32(table);
            var row = IntPtr.Add(table, 4);

            for (var i = 0; i < count; i++)
            {
                var offset = i * rowSize;
                var localPortOffset = family == AfInet ? 8 : 20;
                var localPort = (uint)Marshal.ReadInt32(row, offset + localPortOffset);
                var pid = Marshal.ReadInt32(row, offset + rowSize - 4);

                if (pid > 0)
                {
                    result[NetworkPort(localPort)] = pid;
                }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer.Value);
        }
    }

    private static int NetworkPort(uint raw) =>
        (ushort)(((raw & 0xFF) << 8) | ((raw >> 8) & 0xFF));

    private static IntPtr? QueryTable(int family)
    {
        var size = 0;
        var result = GetExtendedTcpTable(
            IntPtr.Zero,
            ref size,
            false,
            family,
            TcpTableOwnerPidListener,
            0);

        if (result != ErrorInsufficientBuffer && result != 0)
        {
            return null;
        }

        var buffer = Marshal.AllocHGlobal(size);
        result = GetExtendedTcpTable(
            buffer,
            ref size,
            false,
            family,
            TcpTableOwnerPidListener,
            0);

        if (result != 0)
        {
            Marshal.FreeHGlobal(buffer);
            return null;
        }

        return buffer;
    }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(
        IntPtr pTcpTable,
        ref int pdwSize,
        bool bOrder,
        int ulAf,
        int tableClass,
        uint reserved);

    [StructLayout(LayoutKind.Sequential)]
    private struct MibTcpRowOwnerPid
    {
        public uint State;
        public uint LocalAddress;
        public uint LocalPort;
        public uint RemoteAddress;
        public uint RemotePort;
        public uint OwningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MibTcp6RowOwnerPid
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public byte[] LocalAddress;

        public uint LocalScopeId;
        public uint LocalPort;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public byte[] RemoteAddress;

        public uint RemoteScopeId;
        public uint RemotePort;
        public uint State;
        public uint OwningPid;
    }
}
