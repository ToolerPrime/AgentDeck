using System.IO;
using System.Text.Json;
using AgentDeck;

/// <summary>Runtime attestation: a loopback port is local only when AgentDeck itself started the process behind it. Pure logic; no real process is started.</summary>
internal static class AttestationChecks
{
    private static void Check(bool ok, string text) { if (!ok) throw new InvalidOperationException(text); Console.WriteLine("PASS: " + text); }

    public static void Run()
    {
        var folder = Path.Combine(Path.GetTempPath(), "agentdeck-attest-" + Guid.NewGuid().ToString("N")[..8]);
        var runtime = Path.Combine(folder, "runtime", "llama.cpp-b13097");
        var exe = Path.Combine(runtime, "llama-server.exe");
        var model = Path.Combine(folder, "models", "qwen-test.gguf");
        const string Key = "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF";
        // The app wires the managed server's starter by default; these checks model "no way to start one" unless they set it.
        var starter = RuntimeAttestation.EnsureRunning;
        Check(starter is not null, "The managed GGUF runtime can be started for Ultron by default");
        RuntimeAttestation.EnsureRunning = null;
        var t0 = new DateTime(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc);
        var running = new Dictionary<int, DateTime> { [4242] = t0 };
        var now = t0;
        try
        {
            RuntimeAttestation.ResetForTests();
            RuntimeAttestation.StartTimeOf = pid => running.TryGetValue(pid, out var started) ? started : null;
            RuntimeAttestation.Clock = () => now;

            var a = RuntimeAttestation.Register(RuntimeAttestation.Gguf, 4242, exe, runtime, model, 50123, Key);
            Check(RuntimeAttestation.Classify(new Uri("http://127.0.0.1:50123/v1")) == EndpointClass.AttestedManaged, "A live runtime AgentDeck started is AttestedManaged");
            Check(RuntimeAttestation.Classify(new Uri("http://127.0.0.1:50123")) == EndpointClass.AttestedManaged, "The path of the endpoint does not matter, only address and port");
            Check(RuntimeAttestation.Classify(new Uri("http://127.0.0.1:50124/v1")) == EndpointClass.UnknownLoopback, "Another port on 127.0.0.1 is UnknownLoopback");
            Check(RuntimeAttestation.Classify(new Uri("https://127.0.0.1:50123/v1")) == EndpointClass.UnknownLoopback, "A different scheme on the attested port is not the attested endpoint");
            Check(RuntimeAttestation.Classify(new Uri("http://localhost:50123/v1")) == EndpointClass.UnknownLoopback, "The name localhost is never attested (a lookup can resolve to ::1 or a hosts entry); only the literal 127.0.0.1 is");
            Check(RuntimeAttestation.Classify(new Uri("http://[::1]:50123/v1")) == EndpointClass.UnknownLoopback, "IPv6 loopback on the attested port is UnknownLoopback");
            Check(a.ModelName == "GGUF · qwen-test" && RuntimeAttestation.ForModel("GGUF · qwen-test") == a, "The attested runtime is found by its model name");

            Check(RuntimeAttestation.Classify(new Uri("http://127.0.0.1:11434/v1")) == EndpointClass.OllamaDefault, "127.0.0.1:11434 stays OllamaDefault");
            Check(RuntimeAttestation.Classify(new Uri("http://localhost:11434/v1")) == EndpointClass.OllamaDefault, "Ollama keeps today's rule: localhost on its port still counts");
            Check(RuntimeAttestation.Classify(new Uri("http://127.0.0.1:20128/v1")) == EndpointClass.UnknownLoopback, "127.0.0.1:20128 (OmniRoute) is UnknownLoopback");
            Check(RuntimeAttestation.Classify(new Uri("https://api.example.com/v1")) == EndpointClass.Remote && RuntimeAttestation.Classify(new Uri("http://192.168.1.5:50123/v1")) == EndpointClass.Remote, "Remote hosts are Remote, even on the attested port");
            Check(RuntimeAttestation.IsLocal(EndpointClass.AttestedManaged) && RuntimeAttestation.IsLocal(EndpointClass.OllamaDefault)
                && !RuntimeAttestation.IsLocal(EndpointClass.UnknownLoopback) && !RuntimeAttestation.IsLocal(EndpointClass.Remote), "Local-only policy accepts only AttestedManaged and OllamaDefault");

            // The ultron option for a managed model, with the Ultron policy helpers.
            var ultron = new UltronOptions(true, "", "", a.ModelName, UltronClient.ManagedUrl);
            Check(UltronClient.IsManagedGguf(ultron) && UltronClient.OnThisPc(ultron), "A GGUF model choice with the managed address is a managed GGUF model on this PC");
            Check(!UltronClient.IsManagedGguf(ultron with { BaseUrl = "https://api.example.com/v1" }) && !UltronClient.IsManagedGguf(ultron with { BaseUrl = "http://127.0.0.1:20128/v1" }),
                "A model that merely has a GGUF name on another endpoint is not managed");
            Check(!UltronClient.OnThisPc(ultron with { BaseUrl = "http://127.0.0.1:20128/v1" }), "Local-only refuses a gateway on 127.0.0.1:20128");
            Check(!UltronClient.OnThisPc(ultron with { Model = "qwen3.5:9b", BaseUrl = "http://127.0.0.1:50123/v1" }), "Local-only refuses even the attested port when Ultron is configured with it as a plain endpoint");
            Check(UltronClient.ManagedBlocker(ultron) is null, "Blocker is null for a managed GGUF model with a live attested runtime");

            // Replaced process on the same port: different start time or different pid.
            running[4242] = t0.AddMinutes(5);
            Check(RuntimeAttestation.Classify(new Uri("http://127.0.0.1:50123/v1")) == EndpointClass.UnknownLoopback, "Same pid with a new start time (process replaced) is UnknownLoopback");
            Check(RuntimeAttestation.ForModel(a.ModelName) is null, "A replaced process is not found by model name");
            var reason = UltronClient.ManagedBlocker(ultron);
            Check(reason is not null && reason.Contains(a.ModelName) && !reason.Contains(Key), "Blocker gives a clear reason when the runtime is not attested, without the key");
            running[4242] = t0;
            Check(RuntimeAttestation.Classify(new Uri("http://127.0.0.1:50123/v1")) == EndpointClass.AttestedManaged, "Restoring the recorded start time attests again");
            running.Remove(4242);
            Check(RuntimeAttestation.Classify(new Uri("http://127.0.0.1:50123/v1")) == EndpointClass.UnknownLoopback, "A dead process is UnknownLoopback");
            running[9999] = t0.AddHours(1); // an unrelated process now listens on that port
            Check(RuntimeAttestation.Classify(new Uri("http://127.0.0.1:50123/v1")) == EndpointClass.UnknownLoopback, "A different pid on the same port is UnknownLoopback");

            // Restart on a new port with a new key: the old record is replaced and the old port is no longer trusted.
            running[4242] = t0.AddHours(2);
            var b = RuntimeAttestation.Register(RuntimeAttestation.Gguf, 4242, exe, runtime, model, 50555, Key.Replace('0', '9'));
            Check(b.KeyFingerprint != a.KeyFingerprint && RuntimeAttestation.ForModel(a.ModelName) == b, "A restart is a new attestation with a new key fingerprint");
            Check(RuntimeAttestation.Classify(new Uri("http://127.0.0.1:50123/v1")) == EndpointClass.UnknownLoopback && RuntimeAttestation.Classify(new Uri("http://127.0.0.1:50555/v1")) == EndpointClass.AttestedManaged, "Only the new port is attested after a restart");

            // The key never leaks through the record.
            var json = JsonSerializer.Serialize(a);
            Check(a.KeyFingerprint != Key && !a.KeyFingerprint.Contains(Key) && a.KeyFingerprint.Length == 16 && !Key.Contains(a.KeyFingerprint), "The key fingerprint is not the key");
            Check(!a.ToString().Contains(Key) && !json.Contains(Key) && !b.ToString().Contains(Key.Replace('0', '9')) && json.Contains(a.KeyFingerprint), "ToString and serialization never contain the key");
            Check(a.RevealKey() == Key && RuntimeAttestation.Fingerprint(Key) == a.KeyFingerprint, "The key is available only through RevealKey, for the child environment");

            // Registration refuses what AgentDeck did not pin.
            static bool Refuses(Action act) { try { act(); return false; } catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { return true; } }
            Check(Refuses(() => RuntimeAttestation.Register(RuntimeAttestation.Gguf, 4242, Path.Combine(folder, "elsewhere", "llama-server.exe"), runtime, model, 50601, Key)), "A program outside the pinned runtime folder is not attested");
            Check(Refuses(() => RuntimeAttestation.Register(RuntimeAttestation.Gguf, 4242, Path.Combine(runtime, "..", "llama.cpp-evil", "llama-server.exe"), runtime, model, 50602, Key)), "A path that climbs out of the runtime folder is not attested");
            Check(Refuses(() => RuntimeAttestation.Register(RuntimeAttestation.Gguf, 31337, exe, runtime, model, 50603, Key)), "A process that is not running is not attested");
            Check(Refuses(() => RuntimeAttestation.Register(RuntimeAttestation.Gguf, 4242, exe, runtime, model, 50604, "")), "A runtime without a key is not attested");
            Check(Refuses(() => RuntimeAttestation.Register("ollama", 4242, exe, runtime, model, 50605, Key)), "Only the gguf kind can be attested");
            Check(RuntimeAttestation.Classify(new Uri("http://127.0.0.1:50601/v1")) == EndpointClass.UnknownLoopback, "A refused registration leaves its port unattested");

            // Lease: a count, not a lock.
            Check(!RuntimeAttestation.InUse(b.Pid), "Nothing holds the runtime at first");
            var l1 = RuntimeAttestation.Acquire(b); var l2 = RuntimeAttestation.Acquire(b);
            Check(RuntimeAttestation.LeaseCount(b.Pid) == 2 && RuntimeAttestation.InUse(b.Pid), "Leases keep the runtime marked in use, and two holders share it");
            l1.Dispose(); l1.Dispose();
            Check(RuntimeAttestation.LeaseCount(b.Pid) == 1 && RuntimeAttestation.Classify(b.Endpoint) == EndpointClass.AttestedManaged, "Disposing a lease releases only that holder, and the runtime stays attested");
            now = now.AddMinutes(19); l2.Renew(); now = now.AddMinutes(19);
            Check(RuntimeAttestation.InUse(b.Pid), "Renewing a lease pushes its expiry out");
            now = now.AddMinutes(5);
            Check(!RuntimeAttestation.InUse(b.Pid), "A forgotten lease runs out by itself");
            l2.Dispose();
            var l3 = RuntimeAttestation.Acquire(b);
            Check(RuntimeAttestation.InUse(b.Pid), "A new lease marks the runtime in use again");
            l3.Dispose();
            Check(!RuntimeAttestation.InUse(b.Pid), "The runtime is free again after the last lease is released");
            var l4 = RuntimeAttestation.Acquire(b); RuntimeAttestation.Clear(b.Pid);
            Check(!RuntimeAttestation.InUse(b.Pid) && RuntimeAttestation.ForModel(b.ModelName) is null && RuntimeAttestation.Classify(b.Endpoint) == EndpointClass.UnknownLoopback, "Clearing a stopped runtime drops its record and leases");
            l4.Dispose();

            // No provider in this build: a managed model reports a clear blocker and never invents an endpoint.
            RuntimeAttestation.EnsureRunning = null;
            Check(UltronClient.ManagedBlocker(ultron) is { Length: > 0 }, "Without a live runtime or a way to start one, Ultron reports a blocker");
            RuntimeAttestation.EnsureRunning = (_, _) => Task.CompletedTask;
            Check(UltronClient.ManagedBlocker(ultron) is null, "With a way to start the managed server, routing allows it and the run re-checks the attestation");
        }
        finally
        {
            RuntimeAttestation.EnsureRunning = starter; // later groups in the full suite see the app's default
            RuntimeAttestation.ResetForTests();
        }
    }
}
