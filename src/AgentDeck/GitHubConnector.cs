using System.Security.Cryptography;
using System.Text;

namespace AgentDeck;

internal static class GitHubConnector
{
    public const string Server = "agentdeck_github_readonly";
    public const string TokenVariable = "AGENTDECK_GITHUB_MCP_TOKEN";
    public const string Endpoint = "https://api.githubcopilot.com/mcp/readonly";
    private const string VaultKey = "credentials:github";
    public static string? Token { get; private set; }
    public static bool Configured => Token is not null;
    public static string? VaultError { get; private set; }

    public static void Load(DeckStore store)
    {
        Token = null;
        VaultError = null;
        var encrypted = store.Load<string?>(VaultKey, null);
        if (encrypted is null) return;
        try
        {
            var plaintext = ProtectedData.Unprotect(Convert.FromBase64String(encrypted), null, DataProtectionScope.CurrentUser);
            try { Token = Encoding.UTF8.GetString(plaintext); }
            finally { CryptographicOperations.ZeroMemory(plaintext); }
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            VaultError = "Windows could not unlock the saved token. Replace or remove it.";
        }
    }

    public static void Save(DeckStore store, string? value)
    {
        if (value is not null && (!value.StartsWith("github_pat_", StringComparison.Ordinal) ||
            value.Length is < 24 or > 512 || value.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_')))
            throw new InvalidOperationException("Enter a GitHub fine-grained personal access token.");
        string? encrypted = null;
        if (value is not null)
        {
            var plaintext = Encoding.UTF8.GetBytes(value);
            try { encrypted = Convert.ToBase64String(ProtectedData.Protect(plaintext, null, DataProtectionScope.CurrentUser)); }
            finally { CryptographicOperations.ZeroMemory(plaintext); }
        }
        store.Save(VaultKey, encrypted);
        Token = value;
        VaultError = null;
    }

    public static object ClaudeServer => new
    {
        type = "http", url = Endpoint,
        headers = new Dictionary<string, string> { ["Authorization"] = "Bearer ${" + TokenVariable + "}" }
    };

    public static string CodexServer => Server + " = { url = \"" + Endpoint + "\", bearer_token_env_var = \"" + TokenVariable + "\", enabled = true }";
}
