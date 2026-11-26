using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace ZedPhoneShot.Infrastructure.Adb;

/// <param name="ExecutablePath">Null when Windows does not let this user read it.</param>
public sealed record PortOwner(int ProcessId, string? ExecutablePath);

public interface IAdbServerInspector
{
    /// <summary>The process listening on the ADB server port, or null when no server is running.</summary>
    PortOwner? Find(int port);
}

/// <summary>Identifies the running ADB server from the process that owns its listening port.</summary>
public sealed class AdbServerInspector : IAdbServerInspector
{
    private const int AfInet = 2;
    private const int AfInet6 = 23;
    private const int TcpTableOwnerPidListener = 3;
    private const uint ErrorInsufficientBuffer = 122;
    private const uint ProcessQueryLimitedInformation = 0x1000;

    public PortOwner? Find(int port)
    {
        // MIB_TCPROW_OWNER_PID and MIB_TCP6ROW_OWNER_PID: row size, port offset, process id offset.
        var processId = FindListener(AfInet, port, 24, 8, 20) ?? FindListener(AfInet6, port, 56, 20, 52);
        return processId is { } id ? new PortOwner(id, ExecutablePath(id)) : null;
    }

    private static int? FindListener(int family, int port, int rowSize, int portOffset, int processOffset)
    {
        var size = 0;
        GetExtendedTcpTable(IntPtr.Zero, ref size, false, family, TcpTableOwnerPidListener, 0);

        // The table can grow between the two calls.
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                var status = GetExtendedTcpTable(buffer, ref size, false, family, TcpTableOwnerPidListener, 0);
                if (status == ErrorInsufficientBuffer) continue;
                if (status != 0) throw new Win32Exception((int)status, "Could not read the TCP listener table.");

                var count = Marshal.ReadInt32(buffer);
                for (var i = 0; i < count; i++)
                {
                    var row = buffer + 4 + i * rowSize;
                    var raw = Marshal.ReadInt32(row, portOffset);
                    // The port is in network byte order.
                    var rowPort = ((raw & 0xFF) << 8) | ((raw >> 8) & 0xFF);
                    if (rowPort == port) return Marshal.ReadInt32(row, processOffset);
                }

                return null;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        throw new Win32Exception((int)ErrorInsufficientBuffer, "The TCP listener table kept changing.");
    }

    private static string? ExecutablePath(int processId)
    {
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, processId);
        if (handle == IntPtr.Zero) return null;
        try
        {
            var path = new StringBuilder(32767);
            var length = path.Capacity;
            return QueryFullProcessImageName(handle, 0, path, ref length) ? path.ToString() : null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable(
        IntPtr table, ref int size, bool order, int family, int tableClass, uint reserved);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int processId);

    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder path, ref int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
