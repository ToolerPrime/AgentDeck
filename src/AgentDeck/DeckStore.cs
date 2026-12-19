using System.Runtime.InteropServices;
using System.Text.Json;

namespace AgentDeck;

internal sealed class DeckStore : IDisposable
{
    private nint db;

    public DeckStore(string file)
    {
        var status = Native.Open(file, out db, 6, 0);
        if (status != 0)
        {
            var message = Error();
            Dispose();
            throw new InvalidOperationException(message);
        }
        try
        {
            Check(Native.BusyTimeout(db, 5000));
            Run("PRAGMA journal_mode=WAL");
            Run("CREATE TABLE IF NOT EXISTS state (key TEXT PRIMARY KEY, value TEXT NOT NULL)");
            // Append-only rows written by other processes (the MCP server) while the desktop app holds state in memory.
            Run("CREATE TABLE IF NOT EXISTS journal (id INTEGER PRIMARY KEY, kind TEXT NOT NULL, value TEXT NOT NULL)");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>Keys whose values are sealed with DPAPI (this Windows user only) when saved: hidden chats' messages.</summary>
    public Func<string, bool>? Sealed { get; set; }
    private const string SealMark = "dpapi:";

    public T Load<T>(string key, T fallback)
    {
        var result = Run("SELECT value FROM state WHERE key = ?1", key);
        if (result is null) return fallback;
        // Sealed values unseal whether or not the key is still sealed; a failure throws rather than read as empty (a save would erase it).
        if (result.StartsWith("\"" + SealMark, StringComparison.Ordinal)) result = Vault.Unprotect(JsonSerializer.Deserialize<string>(result)![SealMark.Length..]);
        return JsonSerializer.Deserialize<T>(result) ?? fallback;
    }

    public void Save<T>(string key, T value)
    {
        var json = JsonSerializer.Serialize(value);
        if (Sealed?.Invoke(key) == true) json = JsonSerializer.Serialize(SealMark + Vault.Protect(json));
        Run("INSERT INTO state (key, value) VALUES (?1, ?2) ON CONFLICT(key) DO UPDATE SET value=excluded.value", key, json);
    }

    /// <summary>Removes every saved value for one chat or agent (keys ending in ":id", such as entries:id).</summary>
    public void DeleteFor(string id) => Run("DELETE FROM state WHERE key LIKE ?1", "%:" + id);

    public void Append<T>(string kind, T value) =>
        Run("INSERT INTO journal (kind, value) VALUES (?1, ?2)", kind, JsonSerializer.Serialize(value));

    /// <summary>Most recent journal rows of one kind, oldest first.</summary>
    public List<T> Journal<T>(string kind, int limit)
    {
        var json = Run("SELECT COALESCE(json_group_array(json(value)), '[]') FROM (SELECT value FROM (SELECT id, value FROM journal WHERE kind = ?1 ORDER BY id DESC LIMIT ?2) ORDER BY id)",
            kind, limit.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return JsonSerializer.Deserialize<List<T>>(json ?? "[]") ?? [];
    }

    private string? Run(string sql, params string[] values)
    {
        Check(Native.Prepare(db, sql, -1, out var statement, 0));
        try
        {
            for (var i = 0; i < values.Length; i++)
                Check(Native.Bind(statement, i + 1, values[i], -1, new nint(-1)));
            var step = Native.Step(statement);
            return step switch
            {
                100 => Marshal.PtrToStringUTF8(Native.Column(statement, 0)),
                101 => null,
                _ => throw new InvalidOperationException(Error())
            };
        }
        finally
        {
            Native.Finalize(statement);
        }
    }

    private void Check(int status)
    {
        if (status != 0)
            throw new InvalidOperationException(Error());
    }

    private string Error() => db == 0 ? "Unable to open the AgentDeck database." :
        Marshal.PtrToStringUTF8(Native.Error(db)) ?? "SQLite operation failed.";

    public void Dispose()
    {
        if (db != 0)
            Native.Close(db);
        db = 0;
    }

    private static class Native
    {
        private const string Library = "winsqlite3.dll";
        [DllImport(Library, EntryPoint = "sqlite3_open_v2", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string file, out nint db, int flags, nint vfs);
        [DllImport(Library, EntryPoint = "sqlite3_close", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Close(nint db);
        [DllImport(Library, EntryPoint = "sqlite3_busy_timeout", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int BusyTimeout(nint db, int milliseconds);
        [DllImport(Library, EntryPoint = "sqlite3_prepare_v2", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Prepare(nint db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, int size, out nint statement, nint tail);
        [DllImport(Library, EntryPoint = "sqlite3_bind_text", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Bind(nint statement, int index, [MarshalAs(UnmanagedType.LPUTF8Str)] string text, int size, nint destructor);
        [DllImport(Library, EntryPoint = "sqlite3_step", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Step(nint statement);
        [DllImport(Library, EntryPoint = "sqlite3_column_text", CallingConvention = CallingConvention.Cdecl)]
        internal static extern nint Column(nint statement, int column);
        [DllImport(Library, EntryPoint = "sqlite3_finalize", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Finalize(nint statement);
        [DllImport(Library, EntryPoint = "sqlite3_errmsg", CallingConvention = CallingConvention.Cdecl)]
        internal static extern nint Error(nint db);
    }
}
