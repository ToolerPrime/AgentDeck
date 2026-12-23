using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;

namespace AgentDeck;

// Phone access listens on loopback and trusts the identity header Tailscale Serve adds. Any program on this PC could send
// that header itself, so the listener also checks who opened the connection: Tailscale's proxy is a Windows service
// (session 0), and programs a signed-in user starts never are.
internal static class LoopbackPeer
{
    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool sort, int family, int tableClass, uint reserved);

    /// <summary>The process that owns the client end of a loopback connection, or null when it cannot be found.</summary>
    internal static int? OwnerPid(IPEndPoint? client, IPEndPoint? server) => client is null || server is null ? null : Find(4 /* connections */, (local, remote) => local == client.Port && remote == server.Port);

    /// <summary>The process that listens on a local IPv4 port, or null when none does.</summary>
    internal static int? ListenerPid(int port) => Find(3 /* listeners */, (local, _) => local == port);

    private static int? Find(int ownerPidConnections, Func<int, int, bool> match)
    {
        const int ipv4 = 2;
        var size = 0;
        GetExtendedTcpTable(IntPtr.Zero, ref size, false, ipv4, ownerPidConnections, 0);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (GetExtendedTcpTable(buffer, ref size, false, ipv4, ownerPidConnections, 0) != 0) continue; // table grew: retry with the new size
                var rows = Marshal.ReadInt32(buffer);
                for (var i = 0; i < rows; i++)
                {
                    // MIB_TCPROW_OWNER_PID: state, local address, local port, remote address, remote port, owning pid (6 x 32-bit).
                    var row = buffer + 4 + i * 24;
                    if (match(Port(Marshal.ReadInt32(row + 8)), Port(Marshal.ReadInt32(row + 16))))
                        return Marshal.ReadInt32(row + 20);
                }
                return null;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        return null;
    }

    internal static bool FromService(IPEndPoint? client, IPEndPoint? server)
    {
        if (OwnerPid(client, server) is not { } pid) return false;
        try { using var process = Process.GetProcessById(pid); return process.SessionId == 0; }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }

    private static int Port(int raw) => ((raw & 0xFF) << 8) | ((raw >> 8) & 0xFF); // network byte order in the low 16 bits
}
