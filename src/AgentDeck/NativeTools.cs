using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace AgentDeck;

/// <summary>The file arrived but is not what was asked for: cut short, a web page instead of the file, or a checksum mismatch.</summary>
internal sealed class DownloadVerificationException(string message) : InvalidOperationException(message);

internal sealed record DriveSpace(string Name, long FreeBytes, long TotalBytes);

/// <summary>Work AgentDeck does itself, with no model involved: a model decides what is needed, AgentDeck does the fetching and checks the result.</summary>
internal static class NativeTools
{
    // Tests serve files from this PC. Agents may never fetch from this PC or the private network (router pages, local services).
    internal static bool AllowPrivateHosts;

    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = true, MaxAutomaticRedirections = 8, ConnectTimeout = TimeSpan.FromSeconds(20),
        ConnectCallback = async (context, ct) =>
        {
            // Checked at connect time, after DNS and on every redirect, so a public name cannot point at a private address.
            var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct);
            var address = addresses.FirstOrDefault(a => AllowPrivateHosts || !Private(a))
                ?? throw new HttpRequestException("That address is on this PC or the private network, which downloads may not reach.");
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try { await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), ct); return new NetworkStream(socket, true); }
            catch { socket.Dispose(); throw; }
        }
    }) { Timeout = Timeout.InfiniteTimeSpan, DefaultRequestHeaders = { { "User-Agent", "AgentDeck" } } };

    internal static bool Private(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return true;
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            return address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6UniqueLocal || address.Equals(IPAddress.IPv6Any);
        var b = address.GetAddressBytes();
        return b[0] is 0 or 10 or 127 || b[0] == 172 && b[1] is >= 16 and <= 31 || b[0] == 192 && b[1] == 168 || b[0] == 169 && b[1] == 254 || b[0] == 100 && b[1] is >= 64 and <= 127;
    }

    public static string Size(long bytes) => bytes >= 1073741824 ? $"{bytes / 1073741824d:0.0} GB" : bytes >= 1048576 ? $"{bytes / 1048576d:0.0} MB" : $"{Math.Max(1, bytes / 1024)} KB";

    /// <summary>"Download https://…" and nothing else: AgentDeck can do this without a model. Anything richer stays with an agent.</summary>
    public static Uri? DirectDownload(string prompt)
    {
        if (prompt.Length > 400) return null;
        var match = Regex.Match(prompt.Trim(), @"^(?:please\s+|can you\s+|could you\s+)?(?:download|fetch|grab|save)\b[^\n]{0,80}?(https?://\S+?)[.,)]?(?:\s+(?:for me|please|to (?:my )?downloads(?: folder)?))?\s*[.!?]?$", RegexOptions.IgnoreCase);
        return match.Success && Regex.Matches(prompt, @"https?://").Count == 1 && Uri.TryCreate(match.Groups[1].Value, UriKind.Absolute, out var url) ? url : null;
    }

    /// <summary>A project keeps its downloads in its own folder; a plain chat uses the Windows Downloads folder.</summary>
    public static string DownloadFolder(string? projectRoot) => projectRoot is not null ? Path.Combine(projectRoot, "downloads")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

    public static DriveSpace[] Drives() => DriveInfo.GetDrives().Where(d => d is { IsReady: true, DriveType: DriveType.Fixed })
        .Select(d => new DriveSpace(d.Name, d.AvailableFreeSpace, d.TotalSize)).ToArray();

    /// <summary>What a download's approval card says: the whole link with its real host name, the name the file gets and the folder.</summary>
    internal static string DownloadCard(Uri link, string? name, string folder)
    {
        // Letters of another alphabet can look like a known site's, so the card shows the name the internet uses (xn--...).
        var full = link.Host == link.IdnHost ? link.AbsoluteUri : new UriBuilder(link) { Host = link.IdnHost }.Uri.AbsoluteUri;
        return $"{full}\nSaved as {SafeName(name ?? Uri.UnescapeDataString(Path.GetFileName(link.AbsolutePath)), null)} in {folder}{(name is null ? ", unless the site gives it another name" : "")}. It is saved only, never opened or run.";
    }

    internal static string SafeName(string? name, string? contentType)
    {
        name = Path.GetFileName((name ?? "").Trim().Trim('"').Replace('/', '\\'));
        name = string.Concat(name.Where(c => !Path.GetInvalidFileNameChars().Contains(c) && !char.IsControl(c))).Trim().TrimEnd('.');
        if (name.Length > 120) name = name[..100] + Path.GetExtension(name);
        if (name.Length == 0 || Regex.IsMatch(Path.GetFileNameWithoutExtension(name), @"^(CON|PRN|AUX|NUL|COM\d|LPT\d)$", RegexOptions.IgnoreCase)) name = "download";
        if (Path.GetExtension(name).Length == 0)
            name += contentType switch { "text/html" => ".html", "application/pdf" => ".pdf", "application/zip" => ".zip", "application/json" => ".json", "text/plain" => ".txt", "image/png" => ".png", "image/jpeg" => ".jpg", _ => "" };
        return name;
    }

    private static readonly byte[] SevenZip = [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C], Rar = [0x52, 0x61, 0x72, 0x21, 0x1A, 0x07], Ole = [0xD0, 0xCF, 0x11, 0xE0], Gzip = [0x1F, 0x8B];

    /// <summary>Why a saved file is not what its name says, from its first bytes: empty, a web page (a sign-in, error or expired-link page saved
    /// under the file's name), or an archive, program or PDF without that format's header. Null when it looks right or the type is not one checked.</summary>
    internal static string? NotTheFile(string fileName, ReadOnlySpan<byte> head)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        if (ext is ".html" or ".htm" or ".xhtml" or ".mhtml" or ".txt" or ".json" or ".xml" or ".svg" or ".md" or ".csv" or ".log") return null;
        if (head.Length == 0) return "an empty file";
        if (LooksLikeHtml(head)) return "a web page";
        var kind = ext switch
        {
            ".zip" or ".jar" or ".apk" or ".nupkg" or ".vsix" or ".docx" or ".xlsx" or ".pptx" when !head.StartsWith("PK"u8) => "zip archive",
            ".7z" when !head.StartsWith(SevenZip) => "7z archive",
            ".rar" when !head.StartsWith(Rar) => "rar archive",
            ".exe" or ".dll" when !head.StartsWith("MZ"u8) => "Windows program",
            ".msi" when !head.StartsWith(Ole) => "Windows installer",
            ".gz" or ".tgz" when !head.StartsWith(Gzip) => "gzip archive",
            ".pdf" when head.IndexOf("%PDF"u8) < 0 => "PDF",
            _ => null,
        };
        return kind is null ? null : "not a real " + kind;
    }

    private static bool LooksLikeHtml(ReadOnlySpan<byte> head)
    {
        var text = Encoding.UTF8.GetString(head).TrimStart('﻿', ' ', '\r', '\n', '\t');
        return text.StartsWith("<!doctype html", StringComparison.OrdinalIgnoreCase) || text.StartsWith("<html", StringComparison.OrdinalIgnoreCase);
    }

    private static readonly HashSet<string> Writing = new(StringComparer.OrdinalIgnoreCase); // partial files a download in this process is writing
    private sealed record PartRecord(string Source, string? ETag, string? LastModified, long Total);

    /// <summary>Downloads to a partial file of its own, verifies it, then moves it into place under a free name. A named download keeps its
    /// partial with a small record of the source, its version (strong ETag or Last-Modified) and its length; the next try by the same owner
    /// resumes it only when the server confirms that version (If-Range) and sends exactly the missing range. Anything else starts over.
    /// Owner keeps tasks apart: two tasks never share a partial. Only this download's own partial is ever deleted.</summary>
    public static async Task<VerifiedDownload> DownloadAsync(Uri url, string folder, Action<string>? progress, CancellationToken ct,
        string? name = null, string? expectedSha256 = null, string? bearer = null, long? expectedBytes = null, string? owner = null)
    {
        if (url.Scheme is not ("https" or "http")) throw new InvalidOperationException("Only http and https links can be downloaded.");
        Directory.CreateDirectory(folder);
        var source = ArtifactLedger.Source(url.AbsoluteUri);
        // One partial per owner, source and name: a retry finds its own; another task, link or file never writes to it.
        var operation = name is null ? Guid.NewGuid().ToString("N")
            : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{owner}\n{source}\n{SafeName(name, null)}"))).ToLowerInvariant();
        var part = Path.Combine(folder, $"{SafeName(name, null)}.{operation[..12]}.part");
        lock (Writing) if (!Writing.Add(part)) throw new IOException("This file is already being downloaded by another request. Wait for that one to finish.");
        try { return await FetchAsync(url, folder, source, operation, part, progress, ct, name, expectedSha256, bearer, expectedBytes); }
        finally { lock (Writing) Writing.Remove(part); }
    }

    private static async Task<VerifiedDownload> FetchAsync(Uri url, string folder, string source, string operation, string part, Action<string>? progress, CancellationToken ct,
        string? name, string? expectedSha256, string? bearer, long? expectedBytes)
    {
        var clock = Stopwatch.StartNew();
        var record = part + ".json";
        for (var attempt = 1; ; attempt++)
        {
            var resume = attempt == 1 ? Resumable(part, record, source) : null;
            if (resume is null) Discard(part, record); // a partial that cannot be proven to be this file's start is this download's own; start over
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (resume is { } from)
            {
                request.Headers.Range = new RangeHeaderValue(from.Offset, null);
                request.Headers.IfRange = from.Record.ETag is { } tag ? new RangeConditionHeaderValue(EntityTagHeaderValue.Parse(tag)) : new RangeConditionHeaderValue(DateTimeOffset.Parse(from.Record.LastModified!, System.Globalization.CultureInfo.InvariantCulture));
            }
            if (bearer is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                // The partial no longer fits the file: start over once. A server that refuses a plain request too is reported, not retried.
                Discard(part, record);
                if (attempt == 1) continue;
                throw new HttpRequestException("The server refused the download even when it was started over.", null, response.StatusCode);
            }
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"The server answered {(int)response.StatusCode} {response.ReasonPhrase} for this link.", null, response.StatusCode);
            var resumed = false;
            if (response.StatusCode == HttpStatusCode.PartialContent)
            {
                // Joined only when the server sends exactly the missing part of the same version and the same total length.
                var range = response.Content.Headers.ContentRange;
                var version = response.Headers.ETag is { IsWeak: false } e ? e.ToString() : null;
                resumed = resume is { } r && range is { From: { } start, Length: { } length } && start == r.Offset && length == r.Record.Total
                    // The 206 must name the same version itself; a server that ignores If-Range and sends no validator is not trusted.
                    && (r.Record.ETag is { } tag ? version == tag
                        : response.Content.Headers.LastModified?.ToString("R", System.Globalization.CultureInfo.InvariantCulture) == r.Record.LastModified);
                if (!resumed)
                {
                    Discard(part, record);
                    if (attempt == 1) continue;
                    throw new DownloadVerificationException("The server sent a part of the file that was not asked for, so nothing was kept.");
                }
            }
            return await WriteAsync(response, resume is { } had && resumed ? had : null, url, folder, source, operation, part, record, progress, clock, ct, name, expectedSha256, expectedBytes);
        }
    }

    private static (long Offset, PartRecord Record)? Resumable(string part, string record, string source)
    {
        try
        {
            if (!File.Exists(part) || !File.Exists(record)) return null;
            var info = System.Text.Json.JsonSerializer.Deserialize<PartRecord>(File.ReadAllText(record));
            var have = new FileInfo(part).Length;
            return info is not null && info.Source == source && (info.ETag ?? info.LastModified) is not null && have > 0 && have < info.Total ? (have, info) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or FormatException) { return null; }
    }

    private static void Discard(params string[] files)
    {
        foreach (var file in files) try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static async Task<VerifiedDownload> WriteAsync(HttpResponseMessage response, (long Offset, PartRecord Record)? resume, Uri url, string folder, string source, string operation,
        string part, string record, Action<string>? progress, Stopwatch clock, CancellationToken ct, string? name, string? expectedSha256, long? expectedBytes)
    {
        var type = response.Content.Headers.ContentType?.MediaType;
        var disposition = response.Content.Headers.ContentDisposition;
        var file = SafeName(name ?? disposition?.FileNameStar ?? disposition?.FileName ?? Uri.UnescapeDataString(Path.GetFileName((response.RequestMessage?.RequestUri ?? url).AbsolutePath)), type);
        var wantsPage = Path.GetExtension(file).ToLowerInvariant() is ".html" or ".htm";
        if (type == "text/html" && !wantsPage)
            throw new DownloadVerificationException("That link returned a web page (often a sign-in, error or download-button page), not the file. Open the page and copy the direct file link.");
        var remaining = response.Content.Headers.ContentLength;
        var total = resume is { } r ? r.Record.Total : remaining;
        var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))!);
        if (remaining is { } needed && drive.AvailableFreeSpace < needed + 200 * 1048576L)
            throw new IOException($"Not enough room on {drive.Name} ({Size(drive.AvailableFreeSpace)} free, {Size(needed)} needed).");
        // A fresh named download notes what it is, so a later try can prove the partial is the start of the same file.
        var tag = response.Headers.ETag is { IsWeak: false } strong ? strong.ToString() : null;
        var modified = response.Content.Headers.LastModified?.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        if (resume is null)
        {
            if (name is not null && total is > 0 && (tag ?? modified) is not null) await File.WriteAllTextAsync(record, System.Text.Json.JsonSerializer.Serialize(new PartRecord(source, tag, modified, total.Value)), ct);
            else Discard(record);
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1 << 20];
        long written = 0;
        var head = new byte[512]; var headLength = 0;
        try
        {
            await using (var output = new FileStream(part, resume is null ? FileMode.Create : FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1 << 20, true))
            {
                if (resume is not null)
                {
                    // The earlier bytes count toward the checksum and the page check too.
                    for (int read; (read = await output.ReadAsync(buffer, ct)) > 0; written += read)
                    {
                        if (headLength < head.Length) { var take = Math.Min(head.Length - headLength, read); buffer.AsSpan(0, take).CopyTo(head.AsSpan(headLength)); headLength += take; }
                        hash.AppendData(buffer, 0, read);
                    }
                }
                await using var input = await response.Content.ReadAsStreamAsync(ct);
                var shown = Stopwatch.StartNew();
                for (int read; (read = await input.ReadAsync(buffer, ct)) > 0; written += read)
                {
                    if (headLength < head.Length) { var take = Math.Min(head.Length - headLength, read); buffer.AsSpan(0, take).CopyTo(head.AsSpan(headLength)); headLength += take; }
                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), ct);
                    if (progress is not null && shown.ElapsedMilliseconds > 400)
                    {
                        shown.Restart();
                        progress(total is > 0 ? $"Downloading {file} · {(written + read) * 100d / total:0}% · {Size(written + read)} of {Size(total.Value)}" : $"Downloading {file} · {Size(written + read)}");
                    }
                }
            }
            if (written == 0) throw new DownloadVerificationException("The server sent an empty file.");
            if (total is { } expected && written != expected)
                throw new DownloadVerificationException($"The transfer stopped early ({Size(written)} of {Size(expected)}). Try again; it resumes where it stopped.");
            if (!wantsPage && LooksLikeHtml(head.AsSpan(0, headLength)))
                throw new DownloadVerificationException("The downloaded content is a web page, not the file. Open the page and copy the direct file link.");
            if (!wantsPage && NotTheFile(file, head.AsSpan(0, headLength)) is { } wrong)
                throw new DownloadVerificationException($"The downloaded content is {wrong}, so it was not kept. The link may need a sign-in or may have expired.");
            if (expectedBytes is { } listed && written != listed)
                throw new DownloadVerificationException($"The file is {written:N0} bytes, not the {listed:N0} bytes its source lists, so it was not kept.");
            var sha = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            if (expectedSha256 is not null && !sha.Equals(expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                throw new DownloadVerificationException("The file does not match its published checksum, so it was not kept.");
            var final = ArtifactLedger.Promote(part, folder, file);
            Discard(record);
            var matched = new[] { expectedSha256 is { Length: > 0 } ? "SHA-256" : null, expectedBytes is not null ? "length" : null }.OfType<string>().ToArray();
            return new VerifiedDownload(final, written, sha, type, clock.Elapsed.TotalSeconds)
                { Source = source, Operation = operation, Identity = matched.Length == 0 ? VerifiedDownload.TransportOnly : "matched expected " + string.Join(" and ", matched) };
        }
        catch (Exception ex)
        {
            // A cut-off or cancelled named download whose version is known keeps its partial so the next try resumes. Anything else is removed.
            var keep = name is not null && File.Exists(record) && (ex is OperationCanceledException or HttpRequestException or IOException
                || ex is DownloadVerificationException && ex.Message.StartsWith("The transfer stopped early", StringComparison.Ordinal));
            if (!keep) Discard(part, record);
            throw;
        }
    }
}
