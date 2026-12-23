using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace AgentDeck;

/// <summary>A real Windows pseudo console (ConPTY): the shell thinks it has a terminal, so colors, line editing and full-screen programs work.</summary>
internal sealed class Pty : IDisposable
{
    public event Action<byte[]>? Output;
    public event Action? Exited;
    private nint console;
    private nint process;
    private FileStream? input;
    private bool disposed;

    public static Pty Start(string commandLine, string folder, short columns, short rows)
    {
        var pty = new Pty();
        try { pty.Open(commandLine, folder, columns, rows); }
        catch { pty.Dispose(); throw; }
        return pty;
    }

    /// <summary>The shell's environment block: AgentDeck's own variables without the connector keys it holds for the MCP clients (AGENTDECK_MCP_*),
    /// so no command an agent runs in the terminal can print one. Windows wants name=value pairs sorted by name, each ended by NUL, then one more NUL.</summary>
    internal static string EnvironmentBlock()
    {
        var variables = Environment.GetEnvironmentVariables();
        var block = new System.Text.StringBuilder();
        foreach (var name in variables.Keys.OfType<string>().Where(k => !k.StartsWith("AGENTDECK_MCP_", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.OrdinalIgnoreCase))
            block.Append(name).Append('=').Append(variables[name]).Append('\0');
        return block.Append('\0').ToString();
    }

    private void Open(string commandLine, string folder, short columns, short rows)
    {
        if (!CreatePipe(out var inRead, out var inWrite, nint.Zero, 0) || !CreatePipe(out var outRead, out var outWrite, nint.Zero, 0))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        var created = CreatePseudoConsole(new Coord { X = columns, Y = rows }, inRead, outWrite, 0, out console);
        if (created != 0) throw new Win32Exception(created, "Windows could not create a pseudo console.");
        input = new FileStream(inWrite, FileAccess.Write, 4096);

        var size = nint.Zero;
        InitializeProcThreadAttributeList(nint.Zero, 1, 0, ref size);
        var attributes = Marshal.AllocHGlobal(size);
        var environment = nint.Zero;
        try
        {
            environment = Marshal.StringToHGlobalUni(EnvironmentBlock());
            if (!InitializeProcThreadAttributeList(attributes, 1, 0, ref size) ||
                !UpdateProcThreadAttribute(attributes, 0, 0x00020016, console, nint.Size, nint.Zero, nint.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            var startup = new StartupInfoEx { Attributes = attributes };
            startup.Info.cb = Marshal.SizeOf<StartupInfoEx>();
            // Works from a process with no console, such as the desktop app. A console host (the smoke tests) hands its own console to the child instead.
            if (!CreateProcessW(null, commandLine, nint.Zero, nint.Zero, false, 0x00080000 | 0x00000400, environment, folder, ref startup, out var info))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            CloseHandle(info.hThread);
            process = info.hProcess;
            // Only now: the console and the child hold their own ends, and ours would stop EOF from ever arriving.
            inRead.Dispose();
            outWrite.Dispose();
        }
        finally
        {
            DeleteProcThreadAttributeList(attributes);
            Marshal.FreeHGlobal(attributes);
            Marshal.FreeHGlobal(environment);
        }

        var reader = new FileStream(outRead, FileAccess.Read, 4096);
        new Thread(() =>
        {
            var buffer = new byte[8192];
            try
            {
                int count;
                while ((count = reader.Read(buffer, 0, buffer.Length)) > 0)
                    Output?.Invoke(buffer[..count]);
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            if (!disposed) Exited?.Invoke();
        }) { IsBackground = true, Name = "AgentDeck terminal reader" }.Start();
    }

    public void Write(string text)
    {
        if (input is null || disposed) return;
        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
        try { lock (input) { input.Write(bytes, 0, bytes.Length); input.Flush(); } }
        catch (IOException) { }
    }

    public void Resize(short columns, short rows)
    {
        if (console != nint.Zero && !disposed && columns > 0 && rows > 0) ResizePseudoConsole(console, new Coord { X = columns, Y = rows });
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { if (process != nint.Zero) TerminateProcess(process, 0); } catch (Exception) { }
        if (process != nint.Zero) CloseHandle(process);
        if (console != nint.Zero) ClosePseudoConsole(console);
        input?.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)] private struct Coord { public short X, Y; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int cb; public nint lpReserved, lpDesktop, lpTitle; public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2; public nint lpReserved2, hStdInput, hStdOutput, hStdError;
    }
    [StructLayout(LayoutKind.Sequential)] private struct StartupInfoEx { public StartupInfo Info; public nint Attributes; }
    [StructLayout(LayoutKind.Sequential)] private struct ProcessInfo { public nint hProcess, hThread; public int dwProcessId, dwThreadId; }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CreatePipe(out SafeFileHandle read, out SafeFileHandle write, nint attributes, int size);
    [DllImport("kernel32.dll")] private static extern int CreatePseudoConsole(Coord size, SafeFileHandle input, SafeFileHandle output, uint flags, out nint console);
    [DllImport("kernel32.dll")] private static extern int ResizePseudoConsole(nint console, Coord size);
    [DllImport("kernel32.dll")] private static extern void ClosePseudoConsole(nint console);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool InitializeProcThreadAttributeList(nint list, int count, int flags, ref nint size);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool UpdateProcThreadAttribute(nint list, uint flags, nint attribute, nint value, nint size, nint previous, nint returned);
    [DllImport("kernel32.dll")] private static extern void DeleteProcThreadAttributeList(nint list);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessW(string? app, string commandLine, nint processAttributes, nint threadAttributes, bool inherit, uint flags, nint environment, string? folder, ref StartupInfoEx startup, out ProcessInfo info);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll")] private static extern bool TerminateProcess(nint process, uint code);
}
