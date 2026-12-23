using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;

namespace AgentDeck;

// The SSH service belongs to the instance. Never run a remote command through a Windows shell.
internal sealed record VastShell(string Instance, string Host, int Port)
{
    internal static VastShell[] Endpoints(VastInstance instance, ComputeNode node)
    {
        if (!Regex.IsMatch(instance.Id, @"\A[0-9]{1,20}\z") || instance.Status != "running" ||
            !PrivateRouting.Trustable(node) || instance.Url == null ||
            !Uri.TryCreate(instance.Url, UriKind.Absolute, out var url) || url != new Uri(node.Url) ||
            !IPAddress.TryParse(url.Host, out var ip) || IPAddress.IsLoopback(ip)) return [];
        var result = new List<VastShell>();
        if (instance.SshPort is > 0 and <= 65535) result.Add(new(instance.Id, url.Host, instance.SshPort));
        if (instance.ProxyPort is > 0 and <= 65535 && instance.ProxyHost is { } proxy &&
            Regex.IsMatch(proxy, @"\Assh[0-9]+\.vast\.ai\z"))
            result.Add(new(instance.Id, proxy, instance.ProxyPort));
        return result.ToArray();
    }

    internal ProcessStartInfo StartInfo(string key, string? command, bool files = false)
    {
        var path = Path.Combine(Environment.SystemDirectory, "OpenSSH", files ? "sftp.exe" : "ssh.exe");
        var interactive = command == null;
        var start = new ProcessStartInfo(path) { UseShellExecute = interactive, CreateNoWindow = !interactive,
            RedirectStandardOutput = !interactive, RedirectStandardError = !interactive, RedirectStandardInput = !interactive };
        var known = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", $"agentdeck-vast-{Instance}.hosts");
        foreach (var arg in new[] { "-F", "NUL", "-o", "ForwardAgent=no", "-o", "ClearAllForwardings=yes",
            "-o", "ConnectTimeout=7", "-o", "ServerAliveInterval=15", "-o", "ServerAliveCountMax=2",
            "-o", "UserKnownHostsFile=\"" + known.Replace('\\','/') + "\"", "-o", "StrictHostKeyChecking=" + (interactive ? "ask" : "yes"),
            "-o", "IdentitiesOnly=yes", "-i", key, files ? "-P" : "-p", Port.ToString() }) start.ArgumentList.Add(arg);
        if (!interactive) { start.ArgumentList.Add("-T"); start.ArgumentList.Add("-o"); start.ArgumentList.Add("BatchMode=yes"); }
        else if (!files) start.ArgumentList.Add("-t");
        start.ArgumentList.Add("root@" + Host + (files ? ":/workspace" : ""));
        if (!files) start.ArgumentList.Add("cd /workspace && " + (command ?? "exec bash -i"));
        return start;
    }

    internal async Task<string> Inspect(string key, string command, CancellationToken ct)
    {
        using var proc = Process.Start(StartInfo(key, command)) ?? throw new InvalidOperationException("OpenSSH could not start.");
        proc.StandardInput.Close();
        using var stop = ct.Register(() => { try { proc.Kill(); } catch (InvalidOperationException) { } });
        var stdout = proc.StandardOutput.ReadToEndAsync(ct);
        var stderr = proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);
        var output = await stdout;
        var error = await stderr;
        if (proc.ExitCode != 0) throw new InvalidOperationException(error.Length == 0 ? $"Remote command exited {proc.ExitCode}" : error.Trim());
        return output.Trim();
    }
}

public partial class MainWindow
{
    private Expander RemoteWorkspacePanel(ComputeNode node, string id, Window owner)
    {
        var body = new StackPanel { Margin = new Thickness(6) };
        var row = new WrapPanel();
        var check = Quiet("Check connection");
        var terminal = Quiet("Linux terminal");
        var files = Quiet("SFTP files");
        var list = Quiet("List /workspace");
        var media = Quiet("ComfyUI status");
        var proxy = new CheckBox { Content = "Use Vast SSH proxy", Margin = new Thickness(0,6,0,6) };
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
        var key = new TextBox { Text = store.Load("gpu-ssh-identity", new[] { "vast_compr", "id_ed25519", "id_rsa" }
            .Select(f => Path.Combine(folder, f)).FirstOrDefault(File.Exists) ?? "") };
        var state = Muted("Verify the server fingerprint in the terminal on first connection. Commands run as root on the rental. No local folder is synced.");
        var output = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 180,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Visibility = Visibility.Collapsed };
        body.Children.Add(Muted($"Vast #{id}   /   SSH private key path on this PC"));
        body.Children.Add(key); body.Children.Add(proxy);
        foreach (var button in new[] { check, terminal, files, list, media }) row.Children.Add(button);
        body.Children.Add(row); body.Children.Add(state); body.Children.Add(output);
        async Task Run(Button action)
        {
            if (!row.IsEnabled || settings.GoingDark || !computeNodes.Contains(node)) { state.Text = "Remote workspace unavailable in this mode."; return; }
            var identity = key.Text.Trim();
            if (!Path.IsPathFullyQualified(identity) || !File.Exists(identity)) { state.Text = "Choose the SSH key registered with this rental."; return; }
            var useProxy = proxy.IsChecked == true;
            row.IsEnabled = false; state.Text = "Checking the running instance with Vast..."; output.Visibility = Visibility.Collapsed;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(22));
            try
            {
                var items = await GpuRental.InstancesAsync(Connectors.Unprotect(store.Load("gpu-key:Vast.ai", "")), deadline.Token);
                var current = items.SingleOrDefault(x => x.Id == id) ?? throw new InvalidOperationException("Instance missing from this account.");
                var endpoint = VastShell.Endpoints(current,node).FirstOrDefault(e => e.Host.EndsWith(".vast.ai", StringComparison.Ordinal) == useProxy)
                    ?? throw new InvalidOperationException("This SSH endpoint is unavailable or the instance address changed. Verify it in Vast.");
                if (!owner.IsVisible || settings.GoingDark || !computeNodes.Contains(node)) return;
                store.Save("gpu-ssh-identity", identity);
                state.Text = $"Vast #{id}   /   {endpoint.Host} port {endpoint.Port}";
                if (action == terminal || action == files)
                {
                    using var launched = Process.Start(endpoint.StartInfo(identity, null, action == files));
                    state.Text += "   /   Check the separate OpenSSH window for login status.";
                    return;
                }
                var cmd = action == list ? "ls -1p -- . | head -n 150" :
                    action == media ? "curl -fsS --max-time 4 http://127.0.0.1:8188/system_stats | python3 -c 'import sys,json; d=json.load(sys.stdin); print(\"ComfyUI online\", d[\"system\"].get(\"comfyui_version\"), [x.get(\"name\") for x in d[\"devices\"]])'" :
                    "pwd && nvidia-smi --query-gpu=name,memory.used,memory.total --format=csv";
                output.Text = await endpoint.Inspect(identity, cmd, deadline.Token);
                output.Visibility = Visibility.Visible;
                state.Text += "   /   Completed on the rental.";
            }
            catch (OperationCanceledException) { state.Text = "Connection timed out. Check the instance or try the proxy."; }
            catch (Exception ex) { state.Text = ShortError(ex); }
            finally { row.IsEnabled = true; }
        }
        foreach (var button in new[] { check, terminal, files, list, media }) button.Click += async (_,_) => await Run(button);
        return new Expander { Header = "Remote workspace   /   SSH and files", Content = body };
    }
}
