namespace AgentDeck;

internal enum ResourceProfile { Eco, Balanced, Performance, Unrestricted }
internal sealed record ResourceLimits(int MaxLocal, int MaxParallel, double RamReserveGb, double VramReserveGb, double CpuCeiling);
internal sealed record ResourceSample(DateTimeOffset At, double CpuPercent, double RamTotalGb, double RamFreeGb,
    double VramTotalGb, double VramFreeGb /* -1 when unknown */, double? GpuPercent, double? GpuTempC, string[] LoadedModels)
{
    /// <summary>Graphics memory Ollama's loaded models hold. Ollama puts an idle one out to load another, so it is free for the next model when no local task is running.</summary>
    public double HeldVramGb { get; init; }
}
/// <summary>What one task needs. Fits lists the sizes its model can run at, largest first (see ModelMemory); without it VramGb is the one size.</summary>
internal sealed record ResourceNeed(string Label, bool Local, double VramGb = 0, double RamGb = 0, string? Model = null)
{
    public ModelFit[] Fits { get; init; } = [];
    public int Layers { get; init; }
    /// <summary>A run nobody watches. It waits behind everyone, and the person's own work never waits for it.</summary>
    public bool Background { get; init; }
}
internal sealed record ResourceLease(string Label, bool Local, double VramGb, double RamGb, string? Model, DateTimeOffset At, ModelFit? Fit = null, bool Background = false); // what Mission Control lists

/// <summary>Admits agent work against this PC's limits: how many tasks and local models run at once, and the CPU, RAM and
/// GPU memory a local model may take while keeping the profile's reserve free. Waiters are served first come, first served.</summary>
internal sealed class ResourceGovernor
{
    public static ResourceGovernor Shared { get; } = new(HardwareSampler.SampleAsync);
    /// <summary>True inside a swarm task that already holds a lease, so its own model call is not admitted twice.</summary>
    public static readonly AsyncLocal<bool> Covered = new();

    private static readonly TimeSpan Resample = TimeSpan.FromSeconds(2);
    private readonly Func<CancellationToken, Task<ResourceSample>> sampler;
    private readonly SemaphoreSlim sampling = new(1, 1);
    private readonly object gate = new();
    private readonly List<ResourceLease> active = [];
    private readonly List<ResourceNeed> queue = [];
    private TaskCompletionSource wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ResourceProfile profile;

    public ResourceGovernor(Func<CancellationToken, Task<ResourceSample>> sampler, ResourceProfile profile = ResourceProfile.Balanced) => (this.sampler, this.profile) = (sampler, profile);

    public ResourceProfile Profile { get => profile; set { lock (gate) { profile = value; Wake(); } Changed?.Invoke(); } }
    public ResourceLimits Limits => LimitsFor(profile);
    public ResourceSample? Latest { get; private set; }
    public IReadOnlyList<ResourceLease> Active { get { lock (gate) return active.ToArray(); } }
    public IReadOnlyList<ResourceNeed> Queued { get { lock (gate) return queue.ToArray(); } }
    public event Action? Changed;

    // Unrestricted still keeps a small reserve so the desktop and display driver never run dry.
    public static ResourceLimits LimitsFor(ResourceProfile p) => p switch
    {
        ResourceProfile.Eco => new(1, 2, 8, 2, 60),
        ResourceProfile.Performance => new(2, 6, 4, 1, 90),
        ResourceProfile.Unrestricted => new(3, 10, 2, 0.5, 97),
        _ => new(1, 4, 6, 1.5, 80),
    };

    public async Task<ResourceSample> RefreshAsync(CancellationToken ct)
    {
        await sampling.WaitAsync(ct);
        try { return await SampleAsync(ct); }
        finally { sampling.Release(); }
    }

    // Re-samples only when the latest reading is older than 2 s, so many waiters share one reading.
    private async Task FreshAsync(CancellationToken ct)
    {
        await sampling.WaitAsync(ct);
        try { if (Latest is null || DateTimeOffset.Now - Latest.At >= Resample) await SampleAsync(ct); }
        finally { sampling.Release(); }
    }

    private async Task<ResourceSample> SampleAsync(CancellationToken ct)
    {
        var sample = await sampler(ct);
        lock (gate) { Latest = sample; Wake(); }
        Changed?.Invoke();
        return sample;
    }

    public string? Refusal(ResourceNeed need)
    {
        lock (gate)
        {
            var ahead = queue.Count(q => q.Local == need.Local && !ReferenceEquals(q, need) && (need.Background || !q.Background));
            return ahead > 0 ? $"Queue: waiting behind {ahead} earlier {(need.Local ? "local " : "")}task{(ahead == 1 ? "" : "s")}" : RefusalLocked(need);
        }
    }

    public async Task<IDisposable> AdmitAsync(ResourceNeed need, CancellationToken ct)
    {
        lock (gate) queue.Add(need);
        Changed?.Invoke();
        try
        {
            while (true)
            {
                await FreshAsync(ct);
                Task woken;
                Release? admitted = null;
                lock (gate)
                {
                    if (Impossible(need) is { } never) throw new InvalidOperationException(never);
                    // References, not record equality: two identical needs are still two waiters.
                    if (ReferenceEquals(queue.First(q => q.Local == need.Local && (need.Background || !q.Background)), need) && RefusalLocked(need) is null)
                    {
                        Dequeue(need);
                        var fit = need.Local && !Loaded(need) ? FitLocked(need) : null;
                        var spill = fit?.GpuLayers is null ? 0 : need.Fits[^1].VramGb - fit.VramGb; // the layers that go to system memory
                        var lease = new ResourceLease(need.Label, need.Local, Loaded(need) ? 0 : fit?.VramGb ?? need.VramGb, need.RamGb + spill, need.Model, DateTimeOffset.Now, fit, need.Background);
                        active.Add(lease);
                        admitted = new Release(this, lease);
                    }
                    woken = wake.Task;
                }
                if (admitted is not null) { Changed?.Invoke(); return admitted; }
                await Task.WhenAny(woken, Task.Delay(Resample, ct));
                ct.ThrowIfCancellationRequested();
            }
        }
        catch
        {
            lock (gate) if (Dequeue(need)) Wake();
            Changed?.Invoke();
            throw;
        }
    }

    private string? RefusalLocked(ResourceNeed need)
    {
        var limits = LimitsFor(profile);
        var counted = active.Where(l => need.Background || !l.Background).ToArray(); // the person's own work does not queue for background runs
        if (counted.Length >= limits.MaxParallel) return $"Parallel limit: {counted.Length} of {limits.MaxParallel} tasks already running";
        if (!need.Local) return null;
        var locals = counted.Count(l => l.Local);
        if (locals >= limits.MaxLocal) return $"Local model limit: {locals} of {limits.MaxLocal} local models already running";
        if (Latest is not { } s) return null;
        if (s.CpuPercent >= limits.CpuCeiling) return $"CPU: {s.CpuPercent:0}% busy, the ceiling is {limits.CpuCeiling:0}%";
        var (vramFree, ramFree) = Free(s, limits);
        // A need of 0 states no size (a chat with a model that may already be warm): being under the reserve must not hold it.
        if (need.RamGb > 0 && need.RamGb > ramFree) return $"RAM: needs {need.RamGb:0.0} GB, {Math.Max(0, ramFree):0.0} GB free after the {limits.RamReserveGb:0.0} GB reserve";
        if (s.VramFreeGb < 0 || Loaded(need)) return null;
        if (need.Fits.Length > 0)
            return FitLocked(need) is null ? $"GPU memory: needs {need.Fits[^1].VramGb:0.0} GB, {Math.Max(0, vramFree):0.0} GB free after the {limits.VramReserveGb:0.0} GB reserve" : null;
        return need.VramGb > 0 && need.VramGb > vramFree ? $"GPU memory: needs {need.VramGb:0.0} GB, {Math.Max(0, vramFree):0.0} GB free after the {limits.VramReserveGb:0.0} GB reserve" : null;
    }

    // What is free for a new model once the reserves are kept. Leases admitted after the sample are not visible in it yet (a model still loading), so they still count against it.
    // shortcut: a sample taken mid-load sees only part of the model and the lease stops counting, so a slow load can be under-counted; upgrade by keeping leases unseen until their model shows in LoadedModels.
    private (double Vram, double Ram) Free(ResourceSample s, ResourceLimits limits)
    {
        var unseen = active.Where(l => l.Local && l.At >= s.At).ToArray();
        return (s.VramFreeGb + (active.Any(l => l.Local) ? 0 : s.HeldVramGb) - unseen.Sum(l => l.VramGb) - limits.VramReserveGb, s.RamFreeGb - unseen.Sum(l => l.RamGb) - limits.RamReserveGb);
    }

    private ModelFit? FitLocked(ResourceNeed need)
    {
        if (Latest is not { VramFreeGb: >= 0 } s) return null;
        var (vram, ram) = Free(s, LimitsFor(profile));
        return ModelMemory.Choose(need.Fits, need.Layers, vram, ram - need.RamGb);
    }

    /// <summary>The size the running task of this model was admitted at, or null when it was already loaded or no size was worked out.</summary>
    public ModelFit? FitFor(string model) { lock (gate) return active.LastOrDefault(l => l.Model == model)?.Fit; }
    public bool Holds(string model) { lock (gate) return active.Any(l => l.Model == model); }

    // A need that would not fit even with nothing else running: waiting for it would never end.
    private string? Impossible(ResourceNeed need)
    {
        if (!need.Local || Latest is not { } s) return null;
        var limits = LimitsFor(profile);
        if (s.RamTotalGb > 0 && need.RamGb > s.RamTotalGb - limits.RamReserveGb)
            return $"RAM: needs {need.RamGb:0.0} GB, but this PC has {s.RamTotalGb:0.0} GB and keeps {limits.RamReserveGb:0.0} GB in reserve";
        if (need.Fits.Length > 0)
            return s.VramTotalGb > 0 && s.VramFreeGb >= 0 && !Loaded(need) && ModelMemory.Choose(need.Fits, need.Layers, s.VramTotalGb - limits.VramReserveGb, s.RamTotalGb - limits.RamReserveGb - need.RamGb) is null
                ? $"GPU memory: needs {need.Fits[^1].VramGb:0.0} GB, but the card has {s.VramTotalGb:0.0} GB, keeps {limits.VramReserveGb:0.0} GB in reserve, and too much of the model would run from system memory" : null;
        if (s.VramTotalGb > 0 && s.VramFreeGb >= 0 && !Loaded(need) && need.VramGb > s.VramTotalGb - limits.VramReserveGb)
            return $"GPU memory: needs {need.VramGb:0.0} GB, but the card has {s.VramTotalGb:0.0} GB and keeps {limits.VramReserveGb:0.0} GB in reserve";
        return null;
    }

    private bool Loaded(ResourceNeed need) => need.Model is { } m && (Latest?.LoadedModels is { } loaded && (loaded.Contains(m) || OllamaClient.HeldByAlias(m, loaded)) || active.Any(l => l.Model == m));

    private bool Dequeue(ResourceNeed need) { var at = queue.FindIndex(q => ReferenceEquals(q, need)); if (at >= 0) queue.RemoveAt(at); return at >= 0; }

    private void Wake() { var old = wake; wake = new(TaskCreationOptions.RunContinuationsAsynchronously); old.TrySetResult(); }

    private sealed class Release(ResourceGovernor owner, ResourceLease lease) : IDisposable
    {
        private int done;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref done, 1) == 1) return;
            lock (owner.gate) { owner.active.Remove(lease); owner.Wake(); }
            owner.Changed?.Invoke();
        }
    }
}
