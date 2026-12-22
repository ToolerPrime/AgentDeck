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

            // Who holds the port is part of the rule now (ScopeChecks covers the real IP Helper lookup); here a scripted listener table.
            RuntimeAttestation.ListenersOn = port => port == 11434 ? [new(77, "ollama")] : [];
            Check(RuntimeAttestation.Classify(new Uri("http://127.0.0.1:11434/v1")) == EndpointClass.OllamaDefault, "127.0.0.1:11434 held by an Ollama process is OllamaDefault");
            Check(RuntimeAttestation.Classify(new Uri("http://localhost:11434/v1")) == EndpointClass.OllamaDefault, "localhost on Ollama's port counts when every loopback listener there is Ollama");
            RuntimeAttestation.ListenersOn = port => port == 11434 ? [new(78, "omniroute")] : [];
            Check(RuntimeAttestation.Classify(new Uri("http://127.0.0.1:11434/v1")) == EndpointClass.UnknownLoopback, "A gateway listening on Ollama's default port is not OllamaDefault");
            RuntimeAttestation.ListenersOn = port => port == 11434 ? [new(77, "ollama")] : [];
            Check(RuntimeAttestation.Classify(new Uri("http://127.0.0.1:20128/v1")) == EndpointClass.UnknownLoopback, "127.0.0.1:20128 (OmniRoute) is UnknownLoopback");
            Check(RuntimeAttestation.Classify(new Uri("https://api.example.com/v1")) == EndpointClass.Remote && RuntimeAttestation.Classify(new Uri("http://192.168.1.5:50123/v1")) == EndpointClass.Remote, "Remote hosts are Remote, even on the attested port");
            Check(RuntimeAttestation.IsLocal(EndpointClass.AttestedManaged) && RuntimeAttestation.IsLocal(EndpointClass.OllamaDefault)
                && !RuntimeAttestation.IsLocal(EndpointClass.UnknownLoopback) && !RuntimeAttestation.IsLocal(EndpointClass.Remote), "Local-only policy accepts only AttestedManaged and OllamaDefault");
            // A listed local server: loopback alone is not proof, the program holding the port must be an inference server.
            string? Listed(params RuntimeAttestation.Listener[] on)
            {
                RuntimeAttestation.ListenersOn = port => port == 8080 ? on : [];
                var listed = new LocalModel("llama.cpp · qwen", ["completion"]) { Server = new OpenAiServer("llama.cpp", new Uri("http://127.0.0.1:8080/v1/"), "qwen") };
                return RuntimeAttestation.LocalDispatchBlockerAsync(listed, new Uri("http://127.0.0.1:11434"), default).GetAwaiter().GetResult();
            }
            Check(Listed(new RuntimeAttestation.Listener(5, "llama-server")) is null, "A listed loopback server held by llama-server may take a local-only chat");
            Check(Listed(new RuntimeAttestation.Listener(6, "ssh")) is { } tunnel && tunnel.Contains("tunnel"), "A listed loopback server that is an ssh tunnel is refused for a local-only chat");
            Check(Listed() is not null && Listed(new RuntimeAttestation.Listener(5, "llama-server"), new RuntimeAttestation.Listener(-1, "")) is not null, "Nobody listening, or a listener table that could not be read, is refused (fails closed)");
            RuntimeAttestation.ListenersOn = port => port == 11434 ? [new(77, "ollama")] : [];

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

            // Ultron on the managed server holds the shared inference slot and a lease; it gives the slot back on every path.
            var srv = RuntimeAttestation.Register(RuntimeAttestation.Gguf, 4242, exe, runtime, model, 50556, Key);
            var slotsHeld = 0; var slotsTaken = 0;
            var slotter = UltronClient.ManagedHold.Slot;
            var waitWas = LocalInference.LeaseWait;
            try
            {
                UltronClient.ManagedHold.Slot = _ => { slotsHeld++; slotsTaken++; return Task.FromResult<IDisposable>(new Releaser(() => slotsHeld--)); };
                RuntimeAttestation.EnsureRunning = (_, _) => Task.CompletedTask;
                var ultronB = ultron with { Model = srv.ModelName };
                var hold = UltronClient.ManagedHold.AcquireAsync(ultronB, CancellationToken.None).GetAwaiter().GetResult();
                Check(slotsHeld == 1 && hold.HoldsSlot && RuntimeAttestation.InUse(srv.Pid) && hold.Runtime == srv, "A managed Ultron run takes the local inference slot and a lease on the attested runtime");
                hold.Pause();
                Check(slotsHeld == 0 && RuntimeAttestation.InUse(srv.Pid), "While Ultron waits for an approval or tool the slot is free (its own calls cannot deadlock) and the lease stays");
                hold.ResumeAsync(ultronB, CancellationToken.None).GetAwaiter().GetResult();
                Check(slotsHeld == 1 && slotsTaken == 2, "Ultron takes the slot again when it resumes");
                hold.Dispose(); hold.Dispose();
                Check(slotsHeld == 0 && !RuntimeAttestation.InUse(srv.Pid), "Disposing the hold frees the slot and the lease, twice is harmless");

                // A tool of the paused run that needs the GPU gets it at once, and the run moves to the server that is started afterwards.
                LocalInference.LeaseWait = TimeSpan.Zero;
                var gpu = UltronClient.ManagedHold.AcquireAsync(ultronB, CancellationToken.None).GetAwaiter().GetResult();
                UltronClient.ManagedHold.Mine = gpu;
                Check(Refuses(() => LocalInference.WaitUnleasedAsync(srv.Pid, CancellationToken.None).GetAwaiter().GetResult()) && RuntimeAttestation.InUse(srv.Pid), "Nothing takes the GPU while Ultron is generating");
                gpu.Pause(); UltronClient.ManagedHold.Mine = null;
                Check(Refuses(() => LocalInference.WaitUnleasedAsync(srv.Pid, CancellationToken.None).GetAwaiter().GetResult()), "Another chat cannot take the GPU from a paused Ultron run");
                Check(gpu.ResumeAsync(ultronB, CancellationToken.None).GetAwaiter().GetResult() is null, "A tool that left the GPU alone costs no restart and no move");
                gpu.Pause(); UltronClient.ManagedHold.Mine = gpu;
                LocalInference.WaitUnleasedAsync(srv.Pid, CancellationToken.None).GetAwaiter().GetResult();
                Check(!RuntimeAttestation.InUse(srv.Pid), "A tool of the paused run takes the GPU without waiting");
                RuntimeAttestation.Clear(srv.Pid);
                RuntimeAttestation.EnsureRunning = (_, _) => { srv = RuntimeAttestation.Register(RuntimeAttestation.Gguf, 4242, exe, runtime, model, 50557, Key.Replace('0', '9')); return Task.CompletedTask; };
                var moved = gpu.ResumeAsync(ultronB, CancellationToken.None).GetAwaiter().GetResult();
                Check(moved == srv && gpu.Runtime == srv && moved.Port == 50557 && gpu.HoldsSlot && RuntimeAttestation.InUse(srv.Pid), "Ultron resumes on the restarted server, with its new address, a slot and a lease");
                gpu.Pause(); gpu.Yield();
                RuntimeAttestation.EnsureRunning = (_, _) => throw new InvalidOperationException("start failed");
                Check(Refuses(() => gpu.ResumeAsync(ultronB, CancellationToken.None).GetAwaiter().GetResult()) && slotsHeld == 0, "A server that does not start again releases the slot");
                gpu.Dispose(); UltronClient.ManagedHold.Mine = null; LocalInference.LeaseWait = waitWas;
                RuntimeAttestation.EnsureRunning = (_, _) => Task.CompletedTask;

                // A runtime replaced while Ultron waited is refused, and the slot is not left held.
                var held2 = UltronClient.ManagedHold.AcquireAsync(ultronB, CancellationToken.None).GetAwaiter().GetResult();
                held2.Pause();
                running[srv.Pid] = t0.AddHours(2).AddSeconds(99);
                Check(Refuses(() => held2.ResumeAsync(ultronB, CancellationToken.None).GetAwaiter().GetResult()) && slotsHeld == 0, "A server that restarted while Ultron waited is refused and the slot is released");
                held2.Dispose(); running[srv.Pid] = t0.AddHours(2);
                Check(RuntimeAttestation.Classify(srv.Endpoint) == EndpointClass.AttestedManaged, "The runtime record is intact after the refused resume");

                // Exceptions and cancellation never leak the slot or a lease.
                RuntimeAttestation.EnsureRunning = (_, _) => throw new InvalidOperationException("start failed");
                var before = slotsTaken;
                Check(Refuses(() => UltronClient.ManagedHold.AcquireAsync(ultronB, CancellationToken.None).GetAwaiter().GetResult()) && slotsTaken == before + 1 && slotsHeld == 0 && !RuntimeAttestation.InUse(srv.Pid), "A failed start releases the slot");
                RuntimeAttestation.EnsureRunning = (_, _) => Task.CompletedTask;
                Check(Refuses(() => UltronClient.ManagedHold.AcquireAsync(ultronB with { Model = "GGUF · other" }, CancellationToken.None).GetAwaiter().GetResult()) && slotsHeld == 0, "A model that did not attest releases the slot");
                using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
                UltronClient.ManagedHold.Slot = ct => { ct.ThrowIfCancellationRequested(); return Task.FromResult<IDisposable>(new Releaser(() => { })); };
                var wasCancelled = false; try { UltronClient.ManagedHold.AcquireAsync(ultronB, cancelled.Token).GetAwaiter().GetResult(); } catch (OperationCanceledException) { wasCancelled = true; }
                Check(wasCancelled && !RuntimeAttestation.InUse(srv.Pid), "A cancelled run never takes a lease");

                // A model switch or GPU release waits for a lease and then refuses; a free runtime does not wait.
                LocalInference.LeaseWait = TimeSpan.FromMilliseconds(150);
                var lease = RuntimeAttestation.Acquire(srv);
                var started = DateTime.UtcNow;
                Check(Refuses(() => LocalInference.WaitUnleasedAsync(srv.Pid, CancellationToken.None).GetAwaiter().GetResult()) && DateTime.UtcNow - started >= TimeSpan.FromMilliseconds(100), "A restart waits while a lease is held, then refuses");
                var release = Task.Run(async () => { await Task.Delay(60); lease.Dispose(); });
                LocalInference.WaitUnleasedAsync(srv.Pid, CancellationToken.None).GetAwaiter().GetResult(); release.GetAwaiter().GetResult();
                Check(!RuntimeAttestation.InUse(srv.Pid), "A restart goes ahead once the lease is released");
                LocalInference.WaitUnleasedAsync(srv.Pid, CancellationToken.None).GetAwaiter().GetResult();
                Check(true, "A runtime nobody holds does not make a restart wait");
            }
            finally { UltronClient.ManagedHold.Mine = null; UltronClient.ManagedHold.Slot = slotter; LocalInference.LeaseWait = waitWas; RuntimeAttestation.Clear(srv.Pid); }

            // The context Ultron plans for never exceeds what the server was started with.
            running[4343] = t0; running[4344] = t0; running[4345] = t0;
            var small = RuntimeAttestation.Register(RuntimeAttestation.Gguf, 4343, exe, runtime, model, 50777, Key, 16384);
            Check(small.ContextTokens == 16384 && UltronClient.ContextFor(small) == 16384, "Ultron is told the server's real context when it is smaller than its own budget");
            var large = RuntimeAttestation.Register(RuntimeAttestation.Gguf, 4344, exe, runtime, model, 50778, Key, 65536);
            Check(UltronClient.ContextFor(large) == 32768 && UltronClient.ContextFor(null) == 32768, "Ultron never plans for more than its own budget, and keeps it when nothing is known");
            var unknown = RuntimeAttestation.Register(RuntimeAttestation.Gguf, 4345, exe, runtime, model, 50779, Key);
            Check(unknown.ContextTokens == 0 && UltronClient.ContextFor(unknown) == 32768, "A runtime with no recorded context leaves the default budget");
            RuntimeAttestation.Clear(4343); RuntimeAttestation.Clear(4344); RuntimeAttestation.Clear(4345);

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

    private sealed class Releaser(Action release) : IDisposable
    {
        private bool done;
        public void Dispose() { if (!done) { done = true; release(); } }
    }
}
