using System.Collections.Concurrent;
using System.IO;
using System.Text;

namespace AgentDeck;

/// <summary>What the header of a GGUF file says about the model. ParameterCount is the exact sum of every tensor's element count.</summary>
internal sealed record GgufInfo(string? Architecture, string? Name, long? ContextLength, int? BlockCount, int? EmbeddingLength,
    int? HeadCount, int? HeadCountKv, int? KeyLength, int? ValueLength, int? FileType, long ParameterCount, int TensorCount, bool HasVision);

/// <summary>A bounded reader of GGUF v2 and v3 headers. It reads only the key/value and tensor tables, seeks past length-prefixed values
/// (a tokenizer's 150k strings) instead of allocating them, and returns null for a malformed or hostile file instead of throwing.</summary>
internal static class GgufMetadata
{
    internal const int MaxKeyValues = 8192, MaxTensors = 200_000, MaxDims = 8, MaxKeyBytes = 256, MaxStringBytes = 1 << 20, MaxArrayItems = 50_000_000, MaxSmallArray = 4096;
    private static readonly ConcurrentDictionary<string, (long Length, long Ticks, GgufInfo? Info)> Cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Reads the header once per file version (size and write time); the answer, null included, is remembered.</summary>
    public static GgufInfo? ReadCached(string path)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists) return null;
            if (Cache.TryGetValue(path, out var hit) && hit.Length == file.Length && hit.Ticks == file.LastWriteTimeUtc.Ticks) return hit.Info;
            var info = Read(path);
            Cache[path] = (file.Length, file.LastWriteTimeUtc.Ticks, info);
            return info;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public static GgufInfo? Read(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536, FileOptions.SequentialScan);
            return Read(stream, Path.GetFileName(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or OverflowException or ArgumentException or InvalidDataException) { return null; }
    }

    internal static GgufInfo? Read(Stream stream, string fileName = "")
    {
        try { return Parse(stream, fileName); }
        catch (Exception ex) when (ex is IOException or EndOfStreamException or FormatException or OverflowException or ArgumentException or InvalidDataException) { return null; }
    }

    private static GgufInfo? Parse(Stream stream, string fileName)
    {
        var r = new Reader(stream);
        if (r.U32() != 0x46554747u) return null; // "GGUF" little endian
        var version = r.U32();
        if (version is not (2 or 3)) return null;
        var tensorCount = r.U64();
        var kvCount = r.U64();
        if (tensorCount > MaxTensors || kvCount > MaxKeyValues) return null;

        var numbers = new Dictionary<string, long>(StringComparer.Ordinal);
        string? architecture = null, name = null;
        var vision = fileName.Contains("mmproj", StringComparison.OrdinalIgnoreCase);
        for (ulong i = 0; i < kvCount; i++)
        {
            var key = r.Key();
            var type = r.U32();
            if (key.StartsWith("clip.", StringComparison.Ordinal)) vision = true;
            if (type == 8)
            {
                var text = r.StringOrSkip(MaxStringBytes, keep: key is "general.architecture" or "general.name");
                if (key == "general.architecture") { architecture = text; if (text == "clip") vision = true; }
                else if (key == "general.name") name = text;
            }
            else if (type == 9) { if (r.Array() is { } max) numbers[key] = max; }
            else if (r.Scalar(type) is { } value) numbers[key] = value;
        }

        long parameters = 0;
        for (ulong i = 0; i < tensorCount; i++)
        {
            r.Key(); // tensor name; only its length is bounded
            var dims = r.U32();
            if (dims is 0 or > MaxDims) return null;
            long elements = 1;
            for (var d = 0; d < dims; d++)
            {
                var n = r.U64();
                if (n > long.MaxValue / 2) return null;
                elements = checked(elements * (long)n);
            }
            r.U32(); // ggml type
            r.U64(); // data offset
            parameters = checked(parameters + elements);
        }

        long? Num(string suffix) => architecture is not null && numbers.TryGetValue(architecture + "." + suffix, out var v) ? v : null;
        int? Int(string suffix) => Num(suffix) is { } v and >= 0 and <= int.MaxValue ? (int)v : null;
        return new GgufInfo(architecture, name, Num("context_length"), Int("block_count"), Int("embedding_length"),
            Int("attention.head_count"), Int("attention.head_count_kv"), Int("attention.key_length"), Int("attention.value_length"),
            numbers.TryGetValue("general.file_type", out var ft) && ft is >= 0 and <= int.MaxValue ? (int)ft : null,
            parameters, (int)tensorCount, vision);
    }

    private sealed class Reader(Stream s)
    {
        private readonly byte[] buffer = new byte[8];
        private readonly long length = s.Length;

        private void Fill(int count)
        {
            if (s.Position + count > length) throw new EndOfStreamException();
            s.ReadExactly(buffer, 0, count);
        }

        public uint U32() { Fill(4); return BitConverter.ToUInt32(buffer, 0); }
        public ulong U64() { Fill(8); return BitConverter.ToUInt64(buffer, 0); }

        private void Skip(ulong count)
        {
            if (count > (ulong)(length - s.Position)) throw new EndOfStreamException();
            s.Position += (long)count;
        }

        public string Key()
        {
            var size = U64();
            if (size > MaxKeyBytes) throw new InvalidDataException("key too long");
            var bytes = new byte[(int)size];
            if (bytes.Length != 0) { if (s.Position + bytes.Length > length) throw new EndOfStreamException(); s.ReadExactly(bytes); }
            return Encoding.UTF8.GetString(bytes);
        }

        /// <summary>Reads a string when keep is set and it is small enough; otherwise seeks past it.</summary>
        public string? StringOrSkip(int limit, bool keep)
        {
            var size = U64();
            if (!keep || size > (ulong)limit) { Skip(size); return null; }
            if (s.Position + (long)size > length) throw new EndOfStreamException();
            var bytes = new byte[(int)size];
            s.ReadExactly(bytes);
            return Encoding.UTF8.GetString(bytes);
        }

        private static int Width(uint type) => type switch { 0 or 1 or 7 => 1, 2 or 3 => 2, 4 or 5 or 6 => 4, 10 or 11 or 12 => 8, _ => 0 };

        /// <summary>An integer or bool value as long; floats are skipped (null).</summary>
        public long? Scalar(uint type)
        {
            var width = Width(type);
            if (width == 0) throw new InvalidDataException("bad value type");
            Fill(width);
            return type switch
            {
                0 or 7 => buffer[0],
                1 => (sbyte)buffer[0],
                2 => BitConverter.ToUInt16(buffer, 0),
                3 => BitConverter.ToInt16(buffer, 0),
                4 => BitConverter.ToUInt32(buffer, 0),
                5 => BitConverter.ToInt32(buffer, 0),
                10 => BitConverter.ToUInt64(buffer, 0) is var u && u <= long.MaxValue ? (long)u : null,
                11 => BitConverter.ToInt64(buffer, 0),
                _ => null
            };
        }

        /// <summary>Consumes an array. A short integer array (per-layer head counts) returns its largest value; everything else is seeked past.</summary>
        public long? Array()
        {
            var type = U32();
            var count = U64();
            if (count > MaxArrayItems) throw new InvalidDataException("array too long");
            if (type == 8)
            {
                for (ulong i = 0; i < count; i++) Skip(U64());
                return null;
            }
            var width = Width(type);
            if (width == 0) throw new InvalidDataException("bad array type");
            if (count <= MaxSmallArray && type is not (6 or 12))
            {
                long? max = null;
                for (ulong i = 0; i < count; i++) { var v = Scalar(type); if (v is { } x && (max is null || x > max)) max = x; }
                return max;
            }
            Skip(count * (ulong)width);
            return null;
        }
    }
}
