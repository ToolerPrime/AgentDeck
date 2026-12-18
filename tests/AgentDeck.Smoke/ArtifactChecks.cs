using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AgentDeck;

// A1/A2/A5 artifact identity. SCRIPTED UNIT: the ledger, request identity and late-file routing as pure functions.
// LOCAL FIXTURE: NativeTools against a loopback HTTP server that cuts, changes, refuses and mis-ranges on purpose.
// REAL WEBVIEW2 cases (late files, replaced requests, closing popups) live in ReleaseBrowserChecks (--browser-live).
internal static class ArtifactChecks
{
    private static void Check(bool ok, string message) { if (!ok) throw new InvalidOperationException(message); Console.WriteLine("PASS: " + message); }
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private static VerifiedDownload Receipt(string path, string sha = "aa", long bytes = 10, string? device = null) => new(path, bytes, sha, "", 0) { Device = device };

    public static async Task RunAsync()
    {
        try { Ledger(); Requests(); Files(); await HttpAsync(); }
        finally { try { Directory.Delete(Path.Combine(Path.GetTempPath(), "AgentDeck-artifacts"), true); } catch (IOException) { } }
    }

    private static void Ledger()
    {
        var wrongArchive = ArtifactLedger.Unmet([new("mod.zip", Sha256: "bb")], [Receipt(@"C:\d\mod.zip", "aa")]);
        Check(wrongArchive.Length == 1, "SCRIPTED UNIT: a file with the right name but another checksum does not satisfy the expected file");
        Check(ArtifactLedger.Unmet([new("mod.zip", Bytes: 99)], [Receipt(@"C:\d\mod.zip", bytes: 10)]).Length == 1, "SCRIPTED UNIT: a file of another length than the listing does not satisfy it");
        Check(ArtifactLedger.Unmet([new("a.zip"), new("b.zip")], [Receipt(@"C:\d\a.zip")]) is [{ Name: "b.zip" }], "SCRIPTED UNIT: two required files with one saved leave the other one missing, by name");
        Check(ArtifactLedger.Unmet([new("mod-*.zip"), new("mod-core.zip")], [Receipt(@"C:\d\mod-core.zip")]).Length == 1, "SCRIPTED UNIT: one file never counts for two expected items, even when a wildcard fits it too");
        Check(ArtifactLedger.Unmet([new("mod-*.zip"), new("mod-core.zip")], [Receipt(@"C:\d\mod-core.zip"), Receipt(@"C:\d\mod-extra.zip")]).Length == 0, "SCRIPTED UNIT: with both files saved, the wildcard takes the other file, so both items are met");
        Check(ArtifactLedger.Unmet([new()], [Receipt(@"C:\d\tool.zip", device: "pc-2")]).Length == 1 && ArtifactLedger.Unmet([new(AnyDevice: true)], [Receipt(@"C:\d\tool.zip", device: "pc-2")]).Length == 0,
            "SCRIPTED UNIT: a file verified on a paired PC never satisfies a file needed on this PC, only a task that downloads on that PC");
        Check(Receipt(@"C:\d\tool.zip", device: "pc-2").Describe().Contains("not transferred") && Receipt(@"C:\d\tool.zip", new string('a', 64)).Describe().Contains("transfer check only"),
            "SCRIPTED UNIT: a remote receipt says it was verified on that device and not transferred; a local one says a computed hash is a transfer check only");
    }

    private static void Requests()
    {
        var first = new DownloadRequest("Download", "https://site/a", @"C:\d", null, null);
        var tighter = first with { Sha256 = new string('1', 64) };
        Check(first.SameAs(tighter) && first.Tighten(tighter).Sha256 == tighter.Sha256, "SCRIPTED UNIT: a retry that adds a checksum is the same request, and the checksum then applies to its file");
        Check(!tighter.SameAs(first with { Sha256 = new string('2', 64) }), "SCRIPTED UNIT: a retry with another checksum is another request");
        Check(!first.SameAs(first with { Page = "https://site/b" }) && !(first with { Name = "x.zip" }).SameAs(first with { Name = "y.zip" }) && first.SameAs(first with { Name = "x.zip" }),
            "SCRIPTED UNIT: the same click text on another page, or for another file name, is a different request and inherits no late file; naming the file on a retry is the same request");
        var late = first with { Name = "late.zip" };
        Check(ArtifactLedger.Owner("late.zip", first with { Name = "new.zip" }, [late]) == 0 && ArtifactLedger.Owner("new.zip", first with { Name = "new.zip" }, [late]) == -1
            && ArtifactLedger.Owner("x.zip", first with { Name = "new.zip" }, [late]) == -2 && ArtifactLedger.Owner("any.zip", first, [first]) == 0,
            "SCRIPTED UNIT: a file that fits an earlier, replaced request goes to that one (and is stopped), a file only the new request fits goes to it, a file both could claim goes to the earlier one");
    }

    private static string Fresh() { var folder = Path.Combine(Path.GetTempPath(), "AgentDeck-artifacts", Guid.NewGuid().ToString("N")[..8]); Directory.CreateDirectory(folder); return folder; }

    private static void Files()
    {
        var folder = Fresh();
        try
        {
            var path = Path.Combine(folder, "tool.zip");
            byte[] bytes = [0x50, 0x4B, 3, 4, 1, 2, 3, 4];
            File.WriteAllBytes(path, bytes);
            var receipt = new VerifiedDownload(path, bytes.Length, Hash(bytes), "", 0);
            using var session = new WorkspaceSession { Goal = "x", Needs = TaskNeeds.Analyze("Download the tool zip from the site", null, false), Invoke = (_, _, _) => Task.FromResult("") };
            session.RecordDownload(receipt);
            Check(session.Needs is { Download: true, ExecutionRequired: true } && !session.DownloadMissing && ArtifactLedger.StillValid(receipt), "SCRIPTED UNIT: a saved file that is still on disk unchanged satisfies the task");
            File.WriteAllBytes(path, [0x50, 0x4B, 3, 4, 9, 9, 9, 9]);
            Check(!ArtifactLedger.StillValid(receipt) && session.DownloadMissing, "SCRIPTED UNIT: a file changed after it was saved (same length) no longer counts at handoff");
            File.Delete(path);
            Check(!ArtifactLedger.StillValid(receipt) && session.DownloadMissing, "SCRIPTED UNIT: a file deleted after it was saved no longer counts at handoff");
            session.RecordDownload("""{"saved":"C:\\Users\\x\\Downloads\\tool.zip","bytes":8,"sha256":"aa","device":"pc-2","machine":"Desk"}""");
            Check(session.Downloads[^1] is { Device: "pc-2", Path: @"C:\Users\x\Downloads\tool.zip" } && session.DownloadMissing, "SCRIPTED UNIT: a paired PC's receipt keeps its device and path there, and does not satisfy a file needed here");
            session.Expect(new("tool.zip", Hash(bytes)));
            session.Expect(new("tool.zip", Hash(bytes)));
            Check(session.Expected.Length == 1, "SCRIPTED UNIT: declaring the same expected file twice expects it once");

            // Promotion never overwrites: the person saved a file under the name while the download ran.
            var staged = ArtifactLedger.Staging(folder, "report.pdf", Guid.NewGuid().ToString("N"));
            File.WriteAllText(staged, "agent bytes");
            File.WriteAllText(Path.Combine(folder, "report.pdf"), "person's file");
            var final = ArtifactLedger.Promote(staged, folder, "report.pdf");
            Check(Path.GetExtension(staged) == ".pdf" && Path.GetFileName(final) == "report (2).pdf" && File.ReadAllText(Path.Combine(folder, "report.pdf")) == "person's file" && !File.Exists(staged),
                "SCRIPTED UNIT: a checked file takes a free name and never replaces a file someone saved meanwhile; while it downloads it keeps its real extension");
        }
        finally { Directory.Delete(folder, true); }
    }

    /// <summary>A loopback server whose answer to each request is scripted per test. It records every request's path and Range headers.</summary>
    private sealed class Server : IDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource stop = new();
        public readonly ConcurrentQueue<(string Path, string? Range, string? IfRange)> Seen = new();
        public Func<string, string?, string?, Reply> Answer = (_, _, _) => new(404, "", []);
        public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
        public Uri Link(string path) => new($"http://127.0.0.1:{Port}{path}");
        public sealed record Reply(int Status, string Headers, byte[] Body, int CutAt = -1, Task? Hold = null);

        public Server()
        {
            listener.Start();
            _ = Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    TcpClient client;
                    try { client = await listener.AcceptTcpClientAsync(stop.Token); } catch (OperationCanceledException) { return; } catch (SocketException) { return; }
                    _ = Task.Run(() => Serve(client));
                }
            });
        }

        private async Task Serve(TcpClient client)
        {
            using var _ = client;
            try
            {
                var stream = client.GetStream();
                var text = new StringBuilder(); var one = new byte[1];
                while (!text.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal) && await stream.ReadAsync(one, stop.Token) == 1) text.Append((char)one[0]);
                var lines = text.ToString().Split("\r\n");
                string? Header(string name) => lines.FirstOrDefault(l => l.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase))?[(name.Length + 1)..].Trim();
                var path = lines[0].Split(' ')[1];
                var (range, ifRange) = (Header("Range"), Header("If-Range"));
                Seen.Enqueue((path, range, ifRange));
                var reply = Answer(path, range, ifRange);
                var reason = reply.Status switch { 200 => "OK", 206 => "Partial Content", 416 => "Range Not Satisfiable", _ => "Not Found" };
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {reply.Status} {reason}\r\nConnection: close\r\n{reply.Headers}\r\n"), stop.Token);
                var body = reply.CutAt >= 0 ? reply.Body[..reply.CutAt] : reply.Body;
                var half = reply.Hold is null ? body.Length : body.Length / 2;
                await stream.WriteAsync(body.AsMemory(0, half), stop.Token);
                if (reply.Hold is not null) { await stream.FlushAsync(stop.Token); await reply.Hold; await stream.WriteAsync(body.AsMemory(half), stop.Token); }
                await stream.FlushAsync(stop.Token);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException) { }
        }

        public void Dispose() { stop.Cancel(); listener.Stop(); }
    }

    private static Server.Reply Whole(byte[] body, string etag, string type = "application/zip") => new(200, $"Content-Type: {type}\r\nContent-Length: {body.Length}\r\nETag: \"{etag}\"\r\n", body);
    private static Server.Reply Cut(byte[] body, string etag) => Whole(body, etag) with { CutAt = body.Length / 3 };
    private static Server.Reply Part(byte[] body, long from, string etag, long? total = null) =>
        new(206, $"Content-Type: application/zip\r\nContent-Length: {body.Length - from}\r\nContent-Range: bytes {from}-{body.Length - 1}/{total ?? body.Length}\r\nETag: \"{etag}\"\r\n", body[(int)from..]);
    private static byte[] Zip(int size, byte fill) { var b = new byte[size]; Array.Fill(b, fill); b[0] = 0x50; b[1] = 0x4B; return b; }
    private static string[] Listing(string folder) => Directory.GetFiles(folder).Select(Path.GetFileName).Order().ToArray()!;

    private static async Task<Exception?> Fails(Func<Task> act) { try { await act(); return null; } catch (Exception ex) { return ex; } }

    private static async Task HttpAsync()
    {
        var allowed = NativeTools.AllowPrivateHosts;
        NativeTools.AllowPrivateHosts = true;
        using var server = new Server();
        var stop = new CancellationTokenSource(TimeSpan.FromSeconds(90)).Token;
        try
        {
            // Two different assets with the same file name, at the same time, for the same task.
            var folder = Fresh();
            byte[] a = Zip(200_000, 1), b = Zip(150_000, 2);
            server.Answer = (path, _, _) => path == "/a/mod.zip" ? Whole(a, "a1") : Whole(b, "b1");
            var both = await Task.WhenAll(NativeTools.DownloadAsync(server.Link("/a/mod.zip"), folder, null, stop, "mod.zip", owner: "t1"), NativeTools.DownloadAsync(server.Link("/b/mod.zip"), folder, null, stop, "mod.zip", owner: "t1"));
            Check(both.Select(f => f.Path).Distinct().Count() == 2 && both.Any(f => File.ReadAllBytes(f.Path).SequenceEqual(a)) && both.Any(f => File.ReadAllBytes(f.Path).SequenceEqual(b))
                && Listing(folder).SequenceEqual(["mod (2).zip", "mod.zip"]) && both.All(f => f.Identity == VerifiedDownload.TransportOnly && f.Source.EndsWith("/mod.zip")),
                "LOCAL FIXTURE: two different files with the same name download side by side into their own names, byte for byte, with no shared partial left");

            // The same request twice at once: the second is refused and does not touch the first one's partial.
            folder = Fresh();
            var release = new TaskCompletionSource();
            server.Answer = (_, _, _) => Whole(a, "a1") with { Hold = release.Task };
            var running = NativeTools.DownloadAsync(server.Link("/a/mod.zip"), folder, null, stop, "mod.zip", owner: "t1");
            while (server.Seen.Count(s => s.Path == "/a/mod.zip") < 2) await Task.Delay(20, stop); // the first request of this case is the third one seen
            var twice = await Fails(() => NativeTools.DownloadAsync(server.Link("/a/mod.zip"), folder, null, stop, "mod.zip", owner: "t1"));
            File.WriteAllText(Path.Combine(folder, "mod.zip"), "the person's own file"); // saved by the person while the download runs
            release.SetResult();
            var first = await running;
            Check(twice is IOException && twice.Message.Contains("already being downloaded") && File.ReadAllBytes(first.Path).SequenceEqual(a) && Path.GetFileName(first.Path) == "mod (2).zip"
                && File.ReadAllText(Path.Combine(folder, "mod.zip")) == "the person's own file" && Listing(folder).Length == 2,
                "LOCAL FIXTURE: a second writer of the same partial is refused, and a file the person saved under the name meanwhile is neither overwritten nor deleted");

            // Cut off, then resumed: the retry asks only for the rest, for the same version, and the result is byte for byte.
            folder = Fresh();
            var big = Zip(300_000, 3);
            server.Answer = (_, range, _) => range is null ? Cut(big, "v1") : Part(big, long.Parse(range[6..^1]), "v1");
            var cut = await Fails(() => NativeTools.DownloadAsync(server.Link("/r/big.zip"), folder, null, stop, "big.zip", owner: "t1"));
            var kept = Directory.GetFiles(folder, "*.part").Single();
            var had = new FileInfo(kept).Length;
            var resumed = await NativeTools.DownloadAsync(server.Link("/r/big.zip"), folder, null, stop, "big.zip", owner: "t1");
            var last = server.Seen.Last();
            Check(cut is IOException && had == big.Length / 3 && last.Range == $"bytes={had}-" && last.IfRange == "\"v1\"" && File.ReadAllBytes(resumed.Path).SequenceEqual(big) && Listing(folder).SequenceEqual(["big.zip"]),
                "LOCAL FIXTURE: a cut-off download resumes with Range and If-Range for its version and ends byte for byte, with its partial and record gone");

            // Another task never resumes this task's partial.
            folder = Fresh();
            server.Answer = (_, range, _) => range is null ? Cut(big, "v1") : Part(big, long.Parse(range[6..^1]), "v1");
            await Fails(() => NativeTools.DownloadAsync(server.Link("/r/big.zip"), folder, null, stop, "big.zip", owner: "t1"));
            server.Answer = (_, _, _) => Whole(big, "v1");
            var other = await NativeTools.DownloadAsync(server.Link("/r/big.zip"), folder, null, stop, "big.zip", owner: "t2");
            Check(server.Seen.Last().Range is null && File.ReadAllBytes(other.Path).SequenceEqual(big) && Directory.GetFiles(folder, "*.part").Length == 1,
                "LOCAL FIXTURE: another task starts its own download and never reads or deletes this task's partial");

            // The file changed on the server: If-Range fails, the server sends the new version whole, and that is what is saved.
            folder = Fresh();
            var changed = Zip(300_000, 4);
            server.Answer = (_, _, _) => Cut(big, "v1");
            await Fails(() => NativeTools.DownloadAsync(server.Link("/r/big.zip"), folder, null, stop, "big.zip", owner: "t1"));
            server.Answer = (_, _, ifRange) => ifRange == "\"v2\"" ? Part(changed, 0, "v2") : Whole(changed, "v2");
            var fresh = await NativeTools.DownloadAsync(server.Link("/r/big.zip"), folder, null, stop, "big.zip", owner: "t1");
            Check(server.Seen.Last().IfRange == "\"v1\"" && File.ReadAllBytes(fresh.Path).SequenceEqual(changed) && Listing(folder).SequenceEqual(["big.zip"]),
                "LOCAL FIXTURE: a partial of an older version is not joined to new content; the changed file is saved whole");

            // A stale partial for another address is not resumed against this one.
            folder = Fresh();
            server.Answer = (_, _, _) => Cut(big, "v1");
            await Fails(() => NativeTools.DownloadAsync(server.Link("/old/big.zip"), folder, null, stop, "big.zip", owner: "t1"));
            server.Answer = (_, _, _) => Whole(changed, "v9");
            var moved = await NativeTools.DownloadAsync(server.Link("/new/big.zip"), folder, null, stop, "big.zip", owner: "t1");
            Check(server.Seen.Last() is { Path: "/new/big.zip", Range: null } && File.ReadAllBytes(moved.Path).SequenceEqual(changed), "LOCAL FIXTURE: a partial from another address is never resumed against this one");

            // A 206 that starts at the wrong byte, or claims another total: start over once, and the file is still right.
            foreach (var (label, wrong) in new (string, Func<long, Server.Reply>)[] { ("starts at the wrong byte", from => Part(big, Math.Max(0, from - 1000), "v1")), ("claims another total length", from => Part(big, from, "v1", big.Length + 5)) })
            {
                folder = Fresh();
                server.Answer = (_, _, _) => Cut(big, "v1");
                await Fails(() => NativeTools.DownloadAsync(server.Link("/r/big.zip"), folder, null, stop, "big.zip", owner: "t1"));
                var before = server.Seen.Count;
                server.Answer = (_, range, _) => range is null ? Whole(big, "v1") : wrong(long.Parse(range[6..^1]));
                var right = await NativeTools.DownloadAsync(server.Link("/r/big.zip"), folder, null, stop, "big.zip", owner: "t1");
                Check(server.Seen.Count - before == 2 && server.Seen.Last().Range is null && File.ReadAllBytes(right.Path).SequenceEqual(big) && Listing(folder).SequenceEqual(["big.zip"]),
                    $"LOCAL FIXTURE: a partial answer that {label} is not appended; the download starts over once (2 requests) and is byte for byte");
            }

            // A server that always answers 416: one restart, then an error. No endless retry, nothing left behind.
            folder = Fresh();
            server.Answer = (_, _, _) => Cut(big, "v1");
            await Fails(() => NativeTools.DownloadAsync(server.Link("/r/big.zip"), folder, null, stop, "big.zip", owner: "t1"));
            var count = server.Seen.Count;
            server.Answer = (_, _, _) => new(416, "Content-Length: 0\r\n", []);
            var refused = await Fails(() => NativeTools.DownloadAsync(server.Link("/r/big.zip"), folder, null, stop, "big.zip", owner: "t1"));
            Check(refused is HttpRequestException && server.Seen.Count - count == 2 && Listing(folder).Length == 0, "LOCAL FIXTURE: a server that always answers 416 gets exactly 2 requests, then an error, and leaves no partial");

            // Identity: a listed size or checksum that matches is recorded as such; a wrong one keeps nothing.
            folder = Fresh();
            server.Answer = (_, _, _) => Whole(a, "a1");
            var listed = await NativeTools.DownloadAsync(server.Link("/a/mod.zip"), folder, null, stop, "mod.zip", Hash(a), expectedBytes: a.Length, owner: "t1");
            var wrongSize = await Fails(() => NativeTools.DownloadAsync(server.Link("/a/mod.zip"), folder, null, stop, "mod.zip", expectedBytes: a.Length + 1, owner: "t1"));
            Check(listed.Identity == "matched expected SHA-256 and length" && wrongSize is DownloadVerificationException && wrongSize.Message.Contains($"{a.Length + 1:N0} bytes") && Listing(folder).SequenceEqual(["mod.zip"]),
                "LOCAL FIXTURE: a matching published checksum and length are recorded as identity; a file of another length than listed is never moved into place");

            // A malformed archive and a reserved Windows name.
            folder = Fresh();
            server.Answer = (_, _, _) => Whole(Encoding.ASCII.GetBytes("not a zip at all"), "m1");
            var malformed = await Fails(() => NativeTools.DownloadAsync(server.Link("/m/x.zip"), folder, null, stop, "x.zip", owner: "t1"));
            server.Answer = (_, _, _) => Whole(a, "a1");
            var reserved = await NativeTools.DownloadAsync(server.Link("/a/mod.zip"), folder, null, stop, "NUL", owner: "t1");
            Check(malformed is DownloadVerificationException && Path.GetFileName(reserved.Path) == "download.zip" && Listing(folder).SequenceEqual(["download.zip"]),
                "LOCAL FIXTURE: a .zip that is not a zip is not kept, and a reserved Windows name is saved under a safe one");
        }
        finally { NativeTools.AllowPrivateHosts = allowed; }
    }
}
