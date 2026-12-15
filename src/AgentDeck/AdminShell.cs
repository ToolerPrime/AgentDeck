using System.Diagnostics;
using System.IO;

namespace AgentDeck;

// Runs a user-approved script in an elevated PowerShell. UseShellExecute with "runas" shows the Windows UAC prompt;
// output cannot be piped across elevation, so the script writes it to a log that AgentDeck reads back.
internal static class AdminShell
{
    public static async Task<(int ExitCode, string Output)> RunAsync(string command, string folder)
    {
        Directory.CreateDirectory(folder);
        var id = Guid.NewGuid().ToString("N");
        var script = Path.Combine(folder, id + ".ps1");
        var log = Path.Combine(folder, id + ".log");
        await File.WriteAllTextAsync(script, command, new System.Text.UTF8Encoding(true));
        using var shell = Process.Start(new ProcessStartInfo("powershell.exe", Arguments(script, log))
        {
            // No WindowStyle.Minimized: it made the UAC consent prompt come up minimized/behind the app
            // (an invisible modal with the error ding) when the secure desktop is off. The console is hidden
            // after approval by -WindowStyle Hidden in the PowerShell arguments instead.
            UseShellExecute = true, Verb = "runas",
        }) ?? throw new InvalidOperationException("Windows did not start PowerShell.");
        try
        {
            await shell.WaitForExitAsync();
            var output = File.Exists(log) ? await File.ReadAllTextAsync(log) : "";
            return (shell.ExitCode, output.Length > 20000 ? output[..20000] + "\n… (cut at 20,000 characters)" : output.TrimEnd());
        }
        finally
        {
            // The command text and its elevated output should not pile up on disk.
            foreach (var file in new[] { script, log })
                try { File.Delete(file); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    // -EncodedCommand avoids every quoting layer between ShellExecute and PowerShell.
    internal static string Arguments(string script, string log)
    {
        // A script made only of cmdlets leaves $LASTEXITCODE empty even when they fail, so an error that reached the output also counts.
        var wrapper = $"$failed = $false; & '{script.Replace("'", "''")}' *>&1 | ForEach-Object {{ if ($_ -is [System.Management.Automation.ErrorRecord]) {{ $failed = $true }}; $_ }} | Out-File -Encoding utf8 -Width 400 '{log.Replace("'", "''")}'; if ($LASTEXITCODE) {{ exit $LASTEXITCODE }}; if ($failed) {{ exit 1 }}; exit 0";
        return "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -EncodedCommand " + Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(wrapper));
    }
}
