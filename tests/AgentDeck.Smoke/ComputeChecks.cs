using AgentDeck;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

internal static class ComputeChecks
{
    private sealed class Backend : HttpMessageHandler
    {
        public int Calls;
        public JsonObject? Last;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            Last = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!.AsObject();
            return new(HttpStatusCode.OK) { Content = new StringContent("{\"message\":{\"content\":\"REMOTE_OK\"},\"done\":true,\"prompt_eval_count\":4,\"eval_count\":2}\n", Encoding.UTF8, "application/x-ndjson") };
        }
    }
    public static async Task RunAsync()
    {
        void Check(bool ok, string message) { if (!ok) throw new InvalidOperationException(message); Console.WriteLine("PASS: " + message); }
        var tcp = new TcpListener(IPAddress.Loopback, 0); tcp.Start(); var port = ((IPEndPoint)tcp.LocalEndpoint).Port; tcp.Stop();
        var key = ComputeHost.NewKey(); var backend = new Backend(); var policy = new ComputeShare(true, ["fixture"], 4096, Browser: true);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20)); var ct = timeout.Token;
        var node = new ComputeNode("home", "Home PC", $"http://127.0.0.1:{port}", Connectors.Protect(key));
        var rental = node with { Kind = "ollama", Gb = 24 };
        var tiny = new LocalModel("small", ["completion"], Bytes: 16L << 30);
        var large = tiny with { Name = "large", Bytes = 18L << 30, Loaded = true };
        var remote = new ComputeManifest(1, "rental", 80, 80, false, 65536, false, false, [tiny, large, tiny with { Bytes = 0 }]);
        ComputeProbe Rental(ComputeNode device) => new(device, remote, "ready", 1);
        Check(ComputeDevices.Models([Rental(rental)]).Single().Name == "small" && ComputeDevices.RequiredGb(tiny.Bytes) == 21.875,
            "Rental VRAM including headroom limits even resident models and excludes unknown sizes");
        Check(ComputeDevices.Models([Rental(rental with { Gb = 0 }), Rental(rental with { On = false }),
            Rental(rental) with { Manifest = remote with { AvailableRamGb = 12 } }]).Length == 0,
            "Missing capacity, disabled nodes and insufficient free rental memory exclude models");
        // Size 0 (unknown) so the check does not depend on this PC's free memory: a sized model is hidden when the device is short on RAM.
        LocalModel[] inventory = [new("fixture", ["completion", "tools"], Bytes: 0)];
        using (var host = new ComputeHost(policy, key, port, requireIdentity: false, backend, _ => Task.FromResult(inventory), _ => Task.FromResult<IDisposable?>(null)) { Tools = (name, _, _) => Task.FromResult("owner tool: " + name) })
        {
            using var wrong = new HttpClient();
            var unauthorized = await wrong.GetAsync(node.Url + "/agentdeck/node", ct);
            Check(unauthorized.StatusCode == HttpStatusCode.Unauthorized && backend.Calls == 0, "Unpaired devices cannot discover models or start inference");
            var probe = await ComputeDevices.ProbeAsync(node, ct);
            Check(probe.Manifest?.Models.Single().Name == "fixture" && ComputeDevices.Models([probe]).Single().Source == "home", "Authenticated discovery identifies the owner device and remote model source");
            ComputeDevices.Configure([node]);
            var model = ComputeDevices.Models([probe]).Single();
            var reply = await OllamaClient.RunAsync(model, "Reply REMOTE_OK", [], _ => { }, ct);
            Check(reply.Text == "REMOTE_OK" && backend.Last?["model"]?.ToString() == "fixture" && backend.Calls == 1, "Selected remote-model inference uses the paired endpoint and preserves streaming output");
            using var client = ComputeDevices.Client(node);
            var badModel = await client.PostAsJsonAsync("api/chat", new { model = "not-shared", messages = new[] { new { role = "user", content = "test" } } }, ct);
            Check(badModel.StatusCode == HttpStatusCode.BadRequest && backend.Calls == 1, "Host model allowlists are enforced before any inference");
            var forbidden = await client.PostAsJsonAsync("api/pull", new { name = "fixture" }, ct);
            Check(forbidden.StatusCode == HttpStatusCode.NotFound, "Compute host cannot proxy model installs or arbitrary endpoints");
            var control = await client.PostAsJsonAsync("agentdeck/tools", new { name = "computer_click", arguments = new { x = 1 } }, ct);
            Check(control.StatusCode == HttpStatusCode.Forbidden, "Inference/browser grants do not grant computer control");
            var allowed = await client.PostAsJsonAsync("agentdeck/tools", new { name = "browser_read", arguments = new { } }, ct);
            Check(allowed.IsSuccessStatusCode, "Remote browser calls require a separate owner grant");
            var payload = JsonNode.Parse("""{"model":"fixture","messages":[{"role":"user","content":"test"}],"options":{"num_ctx":999999,"num_predict":999999,"num_gpu":9999}}""")!.AsObject();
            ComputeHost.Validate(payload, policy);
            Check(payload["options"]?["num_ctx"]!.GetValue<int>() == 4096 && payload["options"]?["num_gpu"] is null, "Owner context/output limits replace untrusted runtime allocation options");
        }
        using (var revoked = new ComputeHost(policy, ComputeHost.NewKey(), port, requireIdentity: false, backend, _ => Task.FromResult(inventory), _ => Task.FromResult<IDisposable?>(null)))
            Check((await ComputeDevices.ProbeAsync(node, ct)).Manifest is null, "Rotating the owner's key revokes an existing pairing");
        var grant = ComputeHost.NewKey();
        var borrowed = node with { Id = "borrowed", ProtectedKey = Connectors.Protect(grant) };
        using (var granted = new ComputeHost(policy, ComputeHost.NewKey(), port, requireIdentity: false, backend, _ => Task.FromResult(inventory), _ => Task.FromResult<IDisposable?>(null), [grant]))
            Check((await ComputeDevices.ProbeAsync(borrowed, ct)).Manifest is not null && (await ComputeDevices.ProbeAsync(node, ct)).Manifest is null, "An approved borrow key works on its own; the owner's other keys stay separate");
        using (var ended = new ComputeHost(policy, ComputeHost.NewKey(), port, requireIdentity: false, backend, _ => Task.FromResult(inventory), _ => Task.FromResult<IDisposable?>(null), []))
            Check((await ComputeDevices.ProbeAsync(borrowed, ct)).Manifest is null, "Ending a borrow removes its key");
        var threw = false; try { ComputeDevices.Endpoint("http://203.0.113.5:4000"); } catch (InvalidOperationException) { threw = true; }
        Check(threw && ComputeDevices.Endpoint("http://203.0.113.5:4000", allowHttp: true).Port == 4000, "Plain HTTP stays refused for paired devices and is allowed only for rented Ollama machines");
        using (var privateHost = new ComputeHost(policy, key, port, requireIdentity: true, backend, _ => Task.FromResult(inventory), _ => Task.FromResult<IDisposable?>(null)))
        {
            using var client = ComputeDevices.Client(node);
            Check((await client.GetAsync("agentdeck/node", ct)).StatusCode == HttpStatusCode.Forbidden, "Production host also requires the Tailscale identity header");
        }
        ComputeDevices.Configure([]);
        try { ComputeDevices.Endpoint("http://192.168.1.2:11434"); Check(false, "plain LAN"); }
        catch (InvalidOperationException) { Check(true, "Pairing refuses an unencrypted LAN endpoint"); }
        await RentedVastChecks(Check, ct);
    }

    // A rented Vast.ai machine answers over HTTPS with a self-signed certificate behind a token-checking proxy.
    private static async Task RentedVastChecks(Action<bool, string> Check, CancellationToken ct)
    {
        var env = GpuRental.VastEnv("tok");
        Check(env.Keys.Count(k => k.StartsWith("-p ", StringComparison.Ordinal)) == 1 && env.ContainsKey("-p 11434:11434") && env["ENABLE_AUTH"] == "true" && env["ENABLE_HTTPS"] == "true"
            && env["OPEN_BUTTON_TOKEN"] == "tok" && !env.ContainsKey("AUTH_EXCLUDE"), "Vast rentals publish only the token-guarded Ollama port over HTTPS");

        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=vast-fixture", rsa, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        using var made = request.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(1));
        using var cert = new System.Security.Cryptography.X509Certificates.X509Certificate2(made.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pfx));
        var tcp = new TcpListener(IPAddress.Loopback, 0); tcp.Start(); var port = ((IPEndPoint)tcp.LocalEndpoint).Port;
        string? auth = null;
        var server = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                using var socket = await tcp.AcceptTcpClientAsync(ct);
                try
                {
                    using var tls = new System.Net.Security.SslStream(socket.GetStream());
                    await tls.AuthenticateAsServerAsync(cert);
                    var buffer = new byte[8192]; var read = await tls.ReadAsync(buffer, ct); var head = Encoding.ASCII.GetString(buffer, 0, read);
                    auth = head.Split("\r\n").FirstOrDefault(l => l.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase)) ?? auth;
                    await tls.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 13\r\nConnection: close\r\n\r\n{\"models\":[]}"), ct);
                }
                catch (Exception ex) when (ex is System.IO.IOException or System.Security.Authentication.AuthenticationException) { } // the client refused the certificate
            }
        }, ct);
        var node = new ComputeNode("rvast", "Rented", $"https://127.0.0.1:{port}/", Connectors.Protect("tok"), true, "ollama");
        try { using var client = ComputeDevices.Client(node); await client.GetAsync("api/tags", ct); Check(false, "unpinned self-signed"); }
        catch (HttpRequestException) { Check(true, "An unpinned self-signed certificate is refused"); }
        var pin = await ComputeDevices.FirstCertificateAsync(new Uri(node.Url), ct);
        Check(pin == ComputeDevices.Thumbprint(cert) && auth is null, "First contact records the certificate without sending the token");
        ComputeDevices.Configure([node with { Pin = pin! }]);
        using (var pinned = ComputeDevices.Client(node))
        using (var ok = await pinned.GetAsync("api/tags", ct))
            Check(ok.IsSuccessStatusCode && auth == "Authorization: Bearer tok", "The pinned machine is reached over HTTPS with its token");
        ComputeDevices.PinCertificate("127.0.0.1", new string('0', 64));
        try { using var client = ComputeDevices.Client(node); await client.GetAsync("api/tags", ct); Check(false, "swapped certificate"); }
        catch (HttpRequestException) { Check(true, "A different certificate on the pinned host is refused"); }
        ComputeDevices.Configure([]); tcp.Stop();
    }
}
