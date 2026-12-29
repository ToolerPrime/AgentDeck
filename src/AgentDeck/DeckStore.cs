using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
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
            Run("PRAGMA secure_delete=ON"); // replaced text is wiped from the file, so nothing readable stays behind once a chat is hidden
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

    /// <summary>Keys whose values are sealed with DPAPI (this Windows user only) when saved: what hidden chats leave behind.</summary>
    public Func<string, bool>? Sealed { get; set; }
    private const string SealMark = "dpapi:";
    private readonly ConcurrentDictionary<string, byte> unreadable = new();

    /// <summary>True when a sealed value could not be opened by this Windows account. Its row is kept as it is.</summary>
    public bool Unreadable(string key) => unreadable.ContainsKey(key);

    public static bool IsSealed(string line) => line.StartsWith(SealMark, StringComparison.Ordinal);
    public static string SealLine(string line) => SealMark + Vault.Protect(line);
    /// <summary>A line as it was before SealLine. A plain line comes back as it is. Throws when this Windows account cannot open a sealed one.</summary>
    public static string OpenLine(string line) => IsSealed(line) ? Vault.Unprotect(line[SealMark.Length..]) : line;

    /// <summary>Rewrites a chat's archive file with every line sealed or plain. A line that cannot be opened throws and leaves the file as it was.</summary>
    public static void SealLines(string file, bool seal)
    {
        if (!File.Exists(file)) return;
        var lines = File.ReadAllLines(file);
        if (lines.All(l => IsSealed(l) == seal)) return;
        var temp = file + ".tmp";
        File.WriteAllLines(temp, lines.Select(l => IsSealed(l) == seal ? l : seal ? SealLine(l) : Vault.Unprotect(l[SealMark.Length..])).ToArray());
        File.Move(temp, file, true);
    }

    public T Load<T>(string key, T fallback)
    {
        var result = Run("SELECT value FROM state WHERE key = ?1", key);
        if (result is null) return fallback;
        // Sealed values unseal whether or not the key is still sealed. One that fails reads as the fallback, and Save then leaves its row alone.
        if (IsSealedRow(result))
        {
            try { result = OpenRow(result); }
            catch (Exception ex) when (ex is CryptographicException or FormatException)
            {
                unreadable[key] = 0;
                return fallback;
            }
        }
        return JsonSerializer.Deserialize<T>(result) ?? fallback;
    }

    public void Save<T>(string key, T value)
    {
        if (Unreadable(key)) return;
        var json = JsonSerializer.Serialize(value);
        if (Sealed?.Invoke(key) == true) json = SealRow(json);
        Run("INSERT INTO state (key, value) VALUES (?1, ?2) ON CONFLICT(key) DO UPDATE SET value=excluded.value", key, json);
    }

    private static bool IsSealedRow(string json) => json.StartsWith("\"" + SealMark, StringComparison.Ordinal);
    private static string SealRow(string json) => JsonSerializer.Serialize(SealLine(json));
    private static string OpenRow(string json) => OpenLine(JsonSerializer.Deserialize<string>(json)!);

    /// <summary>Seals or opens the saved values whose key matches, where they are not yet as Sealed now says. One that cannot be opened stays as it is.</summary>
    public void SealAgain(string like)
    {
        foreach (var key in JsonSerializer.Deserialize<string[]>(Run("SELECT json_group_array(key) FROM state WHERE key LIKE ?1", like)!)!)
        {
            var seal = Sealed?.Invoke(key) == true;
            if (Run("SELECT value FROM state WHERE key = ?1", key) is not { } old || IsSealedRow(old) == seal) continue;
            string json;
            try { json = seal ? SealRow(old) : OpenRow(old); }
            catch (Exception ex) when (ex is CryptographicException or FormatException) { continue; }
            Run("UPDATE state SET value = ?2 WHERE key = ?1 AND value = ?3", key, json, old); // a run may have saved a newer value meanwhile: that one is right already
        }
    }

    /// <summary>Writes what was saved into the database file now and empties the log beside it. Until then either can still hold text as it was before it was sealed.</summary>
    public void Settle() => Run("PRAGMA wal_checkpoint(TRUNCATE)");

    /// <summary>Removes every saved value for one chat or agent (keys ending in ":id", such as entries:id).</summary>
    public void DeleteFor(string id) => Run("DELETE FROM state WHERE key LIKE ?1", "%:" + id);

    public void Append<T>(string kind, T value) =>
        Run("INSERT INTO journal (kind, value) VALUES (?1, ?2)", kind, JsonSerializer.Serialize(value));

    // Only kinds named here are trimmed, so vault-audit, tool-audit (allowed or denied calls) and any later audit kind are kept whole. Readers ask for at most 2,000 rows.
    private static readonly string[] Trimmed = ["route-outcome", "route-feedback", RoutePolicy.GateJournal, "mcp-delegation"];

    /// <summary>Drops all but the newest rows of each journal kind that is not a security record.</summary>
    public void TrimJournal(int keep = 5000)
    {
        foreach (var kind in Trimmed)
            Run("DELETE FROM journal WHERE kind = ?1 AND id <= (SELECT id FROM journal WHERE kind = ?1 ORDER BY id DESC LIMIT 1 OFFSET ?2)",
                kind, keep.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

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
