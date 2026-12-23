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
    public static void RentalSearchChecks()
    {
        void Check(bool ok, string message) { if (!ok) throw new InvalidOperationException(message); Console.WriteLine("PASS: " + message); }
        var tag = "huihui_ai/Qwen4-abliterated:35b-a3b-Q8_0";
        var q = new LocalModel(tag, ["completion","vision","tools"], Source:"vast-existing-42",Bytes:61000000000);
        Check(Enumerable.Range(0,4).All(i=>GpuWorkflows.Supports(q,i)), "All four workflows accept a capable remote model");
        Check(!GpuWorkflows.Supports(q with {Capabilities=["completion","vision"]},3) && !GpuWorkflows.Supports(q with {Capabilities=["completion"]},2), "Vision and tool gates reject missing capabilities");
        var node = new ComputeNode("vast-existing-42","H200","https://example.invalid","",true,"ollama",140);
        var empty = new ComputeManifest(1,"H200",140,140,false,65536,false,false,[]);
        Check(ComputeDevices.Models([new(node,empty,"",0)]).Length==0,"Empty paired server offers no model");
        Check(ComputeDevices.Models([new(node,empty with {Models=[q]},"",0)]).Single().Id==node.Id+"::"+tag,"61 GB Q8 model fits H200 and retains remote identity");
        var answer = System.Text.Json.JsonSerializer.SerializeToElement(new {model=tag,done=true,message=new {content="OK"}});
        Check(GpuWorkflows.ValidReply(answer,tag) && !GpuWorkflows.ValidReply(answer,"wrong"),"Text test requires selected model identity");
        Check(!GpuWorkflows.ValidReply(System.Text.Json.JsonSerializer.SerializeToElement(new {model=tag,done=false,message=new {content="OK"}}),tag),"Incomplete stream cannot pass");
        var start = DateTimeOffset.UtcNow;
        var guard = new VastLimit(start,2,1,5);
        Check(!guard.Due(start,0,false) && !guard.Due(start.AddMinutes(6),null,false), "Unknown telemetry never counts as idle");
        Check(!guard.Due(start.AddMinutes(7),0,false) && !guard.Due(start.AddMinutes(13),0,true), "Active work resets idle countdown");
        Check(!guard.Due(start.AddMinutes(14),0,false) && !guard.Due(start.AddMinutes(19),5,false), "GPU use resets idle countdown");
        Check(!guard.Due(start.AddMinutes(20),0,false) && guard.Due(start.AddMinutes(25),0,false),"Continuous observed idle triggers configured limit");
        Check(!guard.Due(start.AddMinutes(29),100,true) && guard.Due(start.AddMinutes(30),100,true),"Explicit spend limit applies at estimated threshold even if busy");
        Check(!new VastLimit(start,2,0,0).Due(start.AddDays(5),0,false),"Disabled limits do not stop rentals");
        var telemetry = GpuRental.ParseInstances(JsonNode.Parse("""{"instances":[{"id":1,"gpu_util":67.5},{"id":2,"gpu_util":null}]}"""));
        Check(telemetry[0].Utilization==67.5 && telemetry[1].Utilization==null,"GPU utilization preserves missing readings");
        var query = System.Text.Json.JsonSerializer.SerializeToNode(GpuRental.VastOfferQuery(48, "RTX 5090", true))!;
        Check(query["geolocation"]?["in"]?[0]?.ToString() == "US" && query["gpu_name"]?["eq"]?.ToString() == "RTX_5090", "Vast search sends region and GPU filter to the marketplace");
        Check(query["gpu_ram"]?["gte"]?.GetValue<double>() == 49152 && query["type"]?.ToString() == "ondemand", "Vast search requests 48 GiB and on-demand inventory");
        Check(!GpuRental.VastOfferQuery(24, "", false).ContainsKey("geolocation") && GpuRental.IsUs("Texas, US") && !GpuRental.IsUs("China, CN") && !GpuRental.IsUs(""), "US filtering rejects unknown and foreign hosts; worldwide remains optional");
        var instances = GpuRental.ParseInstances(JsonNode.Parse("""{"instances":[{"id":42,"gpu_name":"RTX 6000 Ada","gpu_ram":49152,"geolocation":"Texas, US","actual_status":"running","dph_total":0.5,"public_ipaddr":"192.0.2.9","ports":{"11434/tcp":[{"HostPort":"12345"}]}},{"id":43,"actual_status":"loading","gpu_ram":32768}]}"""));
        Check(instances.Length == 2 && instances[0].Url == "https://192.0.2.9:12345/" && instances[0].VramGb == 48 && instances[1].Url is null, "Existing rental list maps HTTPS port and status without creating a rental");
        bool rejected = false; try { GpuRental.ParseInstances(JsonNode.Parse("""{"success":false,"error":"deprecated_endpoint"}""")); } catch (InvalidOperationException) { rejected = true; }
        Check(rejected, "Malformed instance list fails visibly instead of hiding billed rentals");
        Check(GpuRental.LaunchedId(JsonNode.Parse("""[{"id":7,"label":null},{"id":8,"label":"mine"}]"""), "mine") == "8" && GpuRental.LaunchedId(JsonNode.Parse("""[{"id":"pod1","name":"mine"}]"""), "mine") == "pod1"
            && GpuRental.LaunchedId(JsonNode.Parse("""[{"id":9,"label":"other"}]"""), "mine") is null, "A rental whose create reply was lost is found by its own label, never someone else's machine");
        var cloud = System.IO.File.ReadAllText(RoutingIntentChecks.SourceFile("MainWindow.Cloud.cs"));
        var stopAt = cloud.IndexOf("stop.Click += async (_, _) =>", StringComparison.Ordinal); var removeAt = cloud.IndexOf("remove.Click += (_, _) =>", StringComparison.Ordinal);
        Check(stopAt > 0 && removeAt > stopAt && cloud[stopAt..removeAt] is var stopping && stopping.Contains("MessageBoxResult.OK) return;") && stopping.Contains("PauseExistingAsync(instance.Id") && stopping.Contains("Stop unconfirmed")
            && !stopping.Contains("computeNodes.RemoveAll") && !stopping.Contains("Children.Remove(row)"), "A paired Vast rental stops only after a confirmation, and a failed stop shows an error and keeps its row");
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
        var lanRefused = false;
        try { ComputeDevices.Endpoint("http://192.168.1.2:11434"); }
        catch (InvalidOperationException) { lanRefused = true; }
        Check(lanRefused, "Pairing refuses an unencrypted LAN endpoint");
        await RentedVastChecks(Check, ct);
    }

    // A rented Vast.ai machine answers over HTTPS with a self-signed certificate behind a token-checking proxy.
    internal static async Task RentedVastChecks(Action<bool, string> Check, CancellationToken ct)
    {
        static InvalidOperationException Refused(HttpStatusCode code) => new("refused", new HttpRequestException(null, null, code));
        Check(GpuRental.Transient(Refused(HttpStatusCode.TooManyRequests), ct) && GpuRental.Transient(Refused(HttpStatusCode.BadGateway), ct) && GpuRental.Transient(new HttpRequestException(), ct)
            && !GpuRental.Transient(Refused(HttpStatusCode.Unauthorized), ct) && !GpuRental.Transient(new InvalidOperationException("stopped"), ct), "A busy provider does not end a booting rental");
        var env = GpuRental.VastEnv("tok");
        Check(env.Keys.Count(k => k.StartsWith("-p ", StringComparison.Ordinal)) == 1 && env.ContainsKey("-p 11434:11434") && env["ENABLE_AUTH"] == "true" && env["ENABLE_HTTPS"] == "true"
            && env["OPEN_BUTTON_TOKEN"] == "tok" && env["WEB_PASSWORD"] == "tok" && !env.ContainsKey("AUTH_EXCLUDE"), "Vast rentals publish only the token-guarded Ollama port over HTTPS");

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
                    var bearer = head.Contains("Authorization: Bearer fixture-test-123456789",StringComparison.OrdinalIgnoreCase);
                    var status = bearer || head.Contains("Authorization: Bearer tok",StringComparison.OrdinalIgnoreCase) ? "200 OK" : "401 Unauthorized";
                    var payload = !bearer ? """{"models":[]}""" : head.StartsWith("POST /api/show") ? """{"capabilities":["completion","vision","tools"]}""" :
                        head.StartsWith("POST /api/chat") ? """{"model":"fixture","message":{"role":"assistant","content":"REMOTE_OK"},"done":true}""" :
                        """{"models":[{"name":"fixture","size":61000000000,"details":{"parameter_size":"35B"}}]}""";
                    await tls.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n{payload}"), ct);
                }
                catch (Exception ex) when (ex is System.IO.IOException or System.Security.Authentication.AuthenticationException) { } // the client refused the certificate
            }
        }, ct);
        var node = new ComputeNode("rvast", "Rented", $"https://127.0.0.1:{port}/", Connectors.Protect("tok"), true, "ollama");
        try { using var client = ComputeDevices.Client(node); await client.GetAsync("api/tags", ct); Check(false, "unpinned self-signed"); }
        catch (HttpRequestException ex) { Console.WriteLine(ex.GetBaseException().Message); Check(true, "An unpinned self-signed certificate is refused"); }
        if (server.IsFaulted) throw server.Exception!; var pin = await ComputeDevices.FirstCertificateAsync(new Uri(node.Url), ct);
        if (server.IsFaulted) throw server.Exception!; Check(pin == ComputeDevices.Thumbprint(cert) && auth is null, "First contact records the certificate without sending the token");
        ComputeDevices.Configure([node with { Pin = pin! }]);
        using (var pinned = ComputeDevices.Client(node with { Pin = pin! }))
        using (var ok = await pinned.GetAsync("api/tags", ct))
            Check(ok.IsSuccessStatusCode && auth == "Authorization: Bearer tok", "The pinned machine is reached over HTTPS with its token");
        ComputeDevices.PinCertificate("127.0.0.1", new string('0', 64));
        try { using var client = ComputeDevices.Client(node with { Pin = new string('0',64) }); await client.GetAsync("api/tags", ct); Check(false, "swapped certificate"); }
        catch (HttpRequestException) { Check(true, "A different certificate on the pinned host is refused"); }
        var instance = new VastInstance("42","H200",140,"US","running",2.449,node.Url);
        var paired = await GpuRental.ConnectExistingAsync(instance,"fixture-test-123456789",pin,ct);
        ComputeDevices.Configure([paired]);
        var probe = await ComputeDevices.ProbeAsync(paired,ct);
        var model = ComputeDevices.Models([probe]).Single();
        Check(model.Source=="vast-existing-42" && model.Vision && model.Capabilities.Contains("tools"),"Authenticated HTTPS pairing discovers remote model and capabilities");
        var result = await OllamaClient.ChatAsync(model,[new {role="user",content="Reply REMOTE_OK"}],[],ct);
        Check(result.Message.Str("content")=="REMOTE_OK","Remote chat uses the authenticated rental client without local fallback");
        ComputeDevices.Configure([]); tcp.Stop();
    }
}
