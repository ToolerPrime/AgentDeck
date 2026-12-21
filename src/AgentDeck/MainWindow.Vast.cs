using System.Windows;
using System.Windows.Controls;

namespace AgentDeck;

internal sealed record VastLimit(DateTimeOffset Start, double Rate, double Dollars, int Minutes)
{
    internal DateTimeOffset? IdleSince;
    internal bool Due(DateTimeOffset now, double? utilization, bool working)
    {
        if (Dollars > 0 && (now-Start).TotalHours * Rate >= Dollars) return true;
        if (working || utilization != 0 || Minutes <= 0) { IdleSince = null; return false; }
        IdleSince ??= now;
        return now-IdleSince.Value >= TimeSpan.FromMinutes(Minutes);
    }
}

public partial class MainWindow
{
    private readonly Dictionary<string,VastLimit> limits = [];
    private readonly HashSet<string> gpuJobs = [];
    private readonly Dictionary<string,TextBlock> gauges = [];
    private readonly Dictionary<string,double> liveRates = [];
    private bool checkingVast;
    private DateTimeOffset nextVastPoll;
    private VastInstance[] unpairedVast = [];
    private async Task RefreshPairedModelsAsync()
    {
        var peers = computeNodes.Where(PrivateRouting.Trustable).ToArray();
        if (peers.Length == 0 || settings.GoingDark || settings.LocalPaused || preparing || activeRun != null) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var generation = healthGeneration;
        var probes = await Task.WhenAll(peers.Select(n => ComputeDevices.ProbeAsync(n, timeout.Token)));
        if (generation != healthGeneration || preparing || activeRun != null || settings.GoingDark || settings.LocalPaused) return;
        var current = probes.Where(p => computeNodes.Contains(p.Node)).ToArray();
        var ids = current.Select(p => p.Node.Id).ToHashSet();
        computeProbes = computeProbes.Where(p => !ids.Contains(p.Node.Id)).Concat(current).ToArray();
        var fresh = ComputeDevices.Models(current);
        var previous = roster.Models.Where(m => ids.Contains(m.Source));
        static string Signature(LocalModel m) => m.Id + "|" + m.Label + "|" + m.Bytes + "|" + string.Join(",", m.Capabilities);
        if (previous.Select(Signature).Order().SequenceEqual(fresh.Select(Signature).Order())) return;
        roster = roster with { Models = roster.Models.Where(m => !ids.Contains(m.Source)).Concat(fresh).ToArray() };
        RefreshLocalModels();
        RefreshAgents();
    }
    private void AddVastControls(StackPanel panel, ComputeNode node, Window owner)
    {
        var id = node.Id;
        var gauge = Muted("Reading Vast.ai telemetry...");
        panel.Children.Add(gauge);
        panel.Loaded += async (_,_) => { gauges[id] = gauge; await MonitorVastAsync(); };
        panel.Unloaded += (_,_) => { if (gauges.GetValueOrDefault(id)==gauge) gauges.Remove(id); };
        var box = new StackPanel();
        box.Children.Add(Muted("Optional session limits. Zero disables a field. Idle requires 0% GPU and no AgentDeck work. Other apps and downloads can appear idle. A USD limit can interrupt active jobs."));
        var row = new WrapPanel();
        var dollars = new TextBox { Width=65, Text="0" };
        var minutes = new TextBox { Width=65, Text="0" };
        row.Children.Add(Muted("USD from now  ")); row.Children.Add(dollars);
        row.Children.Add(Muted("    Idle minutes  ")); row.Children.Add(minutes);
        var arm = Quiet("Enable auto-stop"); var cancel = Quiet("Disable");
        row.Children.Add(arm); row.Children.Add(cancel); box.Children.Add(row);
        var state = Muted("");
        box.Children.Add(state);
        void ShowLimit() => state.Text = limits.TryGetValue(id,out var l)
            ? $"Enabled since {l.Start:t} | USD {l.Dollars:0.00} | Idle {l.Minutes} min. Keep AgentDeck open and online." : "Auto-stop off";
        ShowLimit();
        cancel.Click += (_,_) => { limits.Remove(id); ShowLimit(); };
        arm.Click += (_,_) =>
        {
            var rate = liveRates.GetValueOrDefault(id);
            if (!double.TryParse(dollars.Text,out var cap) || !double.IsFinite(cap) || cap < 0 || !int.TryParse(minutes.Text,out var idle) || idle < 0 || (cap == 0 && idle == 0))
            { state.Text = "Enter a positive limit. Existing settings unchanged."; return; }
            if (rate <= 0) { state.Text = "Wait for a running instance and rate. Existing settings unchanged."; return; }
            if (DeckBox.Show(owner,$"Enable stop for {node.Name} at USD {cap:0.00} estimated runtime from now or {idle} idle minutes (zero disables)? This can interrupt downloads or jobs. Checks run about every 20 seconds while open and online. Storage continues and costs can exceed estimates.", "Enable Vast.ai stop", MessageBoxButton.OKCancel,MessageBoxImage.Question) != MessageBoxResult.OK) return;
            limits[id] = new(DateTimeOffset.Now,rate,cap,idle); ShowLimit();
        };
        panel.Children.Add(new Expander { Header="Cost controls | " + (limits.ContainsKey(id) ? "Enabled" : "Session auto-stop"), Content=box });
    }

    private async Task MonitorVastAsync()
    {
        if (checkingVast) return;
        var discover = !settings.GoingDark && DateTimeOffset.UtcNow >= nextVastPoll;
        if (!discover && limits.Count == 0 && gauges.Count == 0) return;
        if (discover) nextVastPoll = DateTimeOffset.UtcNow.AddMinutes(1);
        checkingVast = true;
        var initial = limits.ToArray();
        try
        {
            var savedKey = store.Load("gpu-key:Vast.ai","");
            if (savedKey.Length == 0) { unpairedVast = []; return; }
            var key = Connectors.Unprotect(savedKey);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(18));
            var list = await GpuRental.InstancesAsync(key,timeout.Token);
            if (discover && !settings.GoingDark)
            {
                unpairedVast = GpuRental.Unpaired(list, computeNodes, Rentals());
                ShowGpu();
            }
            // Destroyed on the Vast website: forget it here too, so the pill, the cost counter and model routing stop pointing at a machine that is gone.
            var forgot = false;
            foreach (var gone in Rentals().Where(r => r.Provider == "Vast.ai" && DateTimeOffset.Now - r.Started > TimeSpan.FromMinutes(3) && !gpuJobs.Contains(r.NodeId) && !list.Any(x => x.Id == r.Id)).ToArray())
            {
                store.Save("gpu-rentals", Rentals().Where(r => r.Id != gone.Id).ToList());
                computeNodes.RemoveAll(n => n.Id == gone.NodeId); forgot = true;
                Notify(NotifyEvent.Notification, $"{gone.Gpu} #{gone.Id} is no longer on Vast.ai. Removed from AgentDeck.");
            }
            if (computeNodes.RemoveAll(n => n.Id.StartsWith("vast-existing-", StringComparison.Ordinal) && !list.Any(x => "vast-existing-" + x.Id == n.Id)) > 0 || forgot)
            { store.Save("compute-nodes", computeNodes); ComputeDevices.Configure(computeNodes); ShowGpu(); }
            foreach (var id in gauges.Keys.Concat(limits.Keys).Distinct().ToArray())
            {
                var instance = list.FirstOrDefault(x => "vast-existing-"+x.Id == id);
                var gauge = gauges.GetValueOrDefault(id);
                liveRates.Remove(id);
                if (instance == null || instance.Status != "running")
                {
                    if (gauge != null) gauge.Text = instance?.Status ?? "Rental unavailable";
                    if (limits.Remove(id)) Notify(NotifyEvent.Notification,"Session limit disarmed. Verify instance status on Vast.ai.");
                    continue;
                }
                liveRates[id] = instance.PerHour;
                if (gauge != null) gauge.Text = $"Vast.ai  |  GPU {(instance.Utilization is double u ? $"{u:0.#}%" : "unreported")}  |  ${instance.PerHour:0.000}/hr  |  {DateTime.Now:T}";
                if (!limits.TryGetValue(id,out var limit) || !initial.Any(x=>x.Key==id && ReferenceEquals(x.Value,limit))) continue;
                var busy = routineRunning || preparing || activeRun != null || teamWorkerBusy || objectivesRunning > 0 || gpuJobs.Contains(id);
                if (!limit.Due(DateTimeOffset.Now,instance.Utilization,busy)) continue;
                try
                {
                    using var stopping = new CancellationTokenSource(TimeSpan.FromSeconds(40)); // its own budget, and the limit stays armed until Vast confirms
                    await GpuRental.PauseExistingAsync(instance.Id,key,stopping.Token);
                    limits.Remove(id);
                    Notify(NotifyEvent.Notification,$"Vast.ai acknowledged stop for #{instance.Id}. Verify billing in the console.");
                }
                catch (Exception) { Notify(NotifyEvent.Notification,$"Stop unconfirmed for #{instance.Id}. Check Vast.ai immediately."); }
            }
        }
        catch (Exception)
        {
            unpairedVast = [];
            liveRates.Clear();
            foreach (var gauge in gauges.Values) gauge.Text = "Vast telemetry unavailable. Check billing on Vast.ai.";
            foreach (var limit in limits.Values) limit.IdleSince = null;
            if (limits.Count > 0 && !vastWarned) Notify(NotifyEvent.Notification,"Vast.ai unreachable. Auto-stop may be delayed. Check billing.");
            vastWarned = true;
        }
        finally { checkingVast=false; }
        if (discover)
            try { await RefreshPairedModelsAsync(); }
            catch (Exception ex) { Log("GPU inventory refresh: " + ShortError(ex)); }
    }
    private bool vastWarned;
}
