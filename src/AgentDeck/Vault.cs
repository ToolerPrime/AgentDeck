using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace AgentDeck;

/// <summary>A saved login. The password and the optional 2FA setup key are encrypted for this Windows user (DPAPI); the model only ever sees Label, Site and Username.</summary>
internal sealed record VaultEntry(string Label, string Site, string Username, string Secret, string? Totp = null);

/// <summary>A named API key (OPENAI_API_KEY style). Encrypted for this Windows user like passwords.</summary>
internal sealed record ApiKey(string Name, string Secret);

internal sealed record VaultAudit(DateTimeOffset At, string Label, string Host, string Field, bool Allowed, string? Reason = null);

/// <summary>
/// Login vault for browser agents. In Chrome, agents write a placeholder such as {{vault:github.password}} and the browser proxy swaps in the real value;
/// in AgentDeck's Browser tab they call browser_sign_in. Either way the value is filled only when the page belongs to the entry's site, and scrubbed from replies.
/// </summary>
internal static partial class Vault
{
    static readonly byte[] Salt = "AgentDeck.Vault.v1"u8.ToArray();

    [GeneratedRegex(@"\{\{vault:([A-Za-z0-9 _-]{1,40})\.(username|password|code)\}\}")]
    private static partial Regex Placeholder();

    public static string Protect(string secret) =>
        Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(secret), Salt, DataProtectionScope.CurrentUser));

    public static string Unprotect(string stored) =>
        Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(stored), Salt, DataProtectionScope.CurrentUser));

    public static List<VaultEntry> Load(DeckStore store) => store.Load("vault", new List<VaultEntry>());

    public static void Add(DeckStore store, string label, string site, string username, string password, string? totp = null)
    {
        label = label.Trim();
        site = NormalizeSite(site);
        if (!Regex.IsMatch(label, "^[A-Za-z0-9 _-]{1,40}$")) throw new InvalidOperationException("Use letters, numbers, spaces, dashes or underscores in the label.");
        if (site.Length == 0) throw new InvalidOperationException("Enter the site, for example github.com.");
        if (password.Length == 0) throw new InvalidOperationException("Enter a password.");
        totp = string.IsNullOrWhiteSpace(totp) ? null : totp.Trim();
        if (totp is not null) Totp(totp, DateTimeOffset.UtcNow); // throws on a key that cannot make codes
        var entries = Load(store).Where(e => !e.Label.Equals(label, StringComparison.OrdinalIgnoreCase)).ToList();
        entries.Add(new VaultEntry(label, site, username.Trim(), Protect(password), totp is null ? null : Protect(totp)));
        store.Save("vault", entries);
    }

    public static void Remove(DeckStore store, string label) =>
        store.Save("vault", Load(store).Where(e => !e.Label.Equals(label, StringComparison.OrdinalIgnoreCase)).ToList());

    /// <summary>github.com from "https://www.github.com/login". The site is what a page host must belong to.</summary>
    public static string NormalizeSite(string site)
    {
        site = site.Trim().ToLowerInvariant();
        if (Uri.TryCreate(site.Contains("://") ? site : "https://" + site, UriKind.Absolute, out var uri)) site = uri.Host;
        return site.StartsWith("www.") ? site[4..] : site;
    }

    public static bool HostMatches(string site, string host)
    {
        host = host.ToLowerInvariant();
        return host == site || host.EndsWith("." + site);
    }

    public static bool HasPlaceholder(string text) => text.Contains("{{vault:");

    /// <summary>Replaces placeholders with real values. Fails closed: unknown label, or a page that is not the entry's site, throws. made hears every one-time code, for scrubbing.</summary>
    public static string Resolve(string text, IReadOnlyList<VaultEntry> entries, string? pageHost, Action<VaultAudit> audit, Action<string>? made = null) =>
        Placeholder().Replace(text, m =>
        {
            var label = m.Groups[1].Value;
            var field = m.Groups[2].Value;
            var entry = entries.FirstOrDefault(e => e.Label.Equals(label, StringComparison.OrdinalIgnoreCase));
            if (entry is null) { audit(new(DateTimeOffset.Now, label, pageHost ?? "", field, false, "unknown label")); throw new InvalidOperationException($"No saved login named '{label}'."); }
            if (pageHost is null || !HostMatches(entry.Site, pageHost))
            {
                audit(new(DateTimeOffset.Now, label, pageHost ?? "unknown", field, false, "page does not match site"));
                throw new InvalidOperationException($"Refused: the page in {BrowserTool.Own.Name} ({pageHost ?? "unknown"}) is not {entry.Site}, so '{label}' was not filled.");
            }
            if (field == "code" && entry.Totp is null)
            {
                audit(new(DateTimeOffset.Now, label, pageHost, field, false, "no 2FA key saved"));
                throw new InvalidOperationException($"'{label}' has no 2FA key saved. Ask the person for the code, or to add the key in Settings, Saved logins.");
            }
            audit(new(DateTimeOffset.Now, label, pageHost, field, true));
            if (field != "code") return field == "username" ? entry.Username : Unprotect(entry.Secret);
            var code = Totp(Unprotect(entry.Totp!), DateTimeOffset.UtcNow);
            made?.Invoke(code); // before it is typed, so no reply can carry it
            return code;
        });

    /// <summary>RFC 6238 code from a base32 setup key or an otpauth:// link (SHA1, SHA256 or SHA512; 6 to 8 digits; any period).</summary>
    public static string Totp(string key, DateTimeOffset now)
    {
        var (secret, digits, period, algorithm) = (key.Trim(), 6, 30, "SHA1");
        if (secret.StartsWith("otpauth://", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(secret, UriKind.Absolute, out var link))
        {
            var query = System.Web.HttpUtility.ParseQueryString(link.Query);
            secret = query["secret"] ?? "";
            digits = int.TryParse(query["digits"], out var d) ? d : 6;
            period = int.TryParse(query["period"], out var p) ? p : 30;
            algorithm = (query["algorithm"] ?? "SHA1").ToUpperInvariant();
        }
        var bytes = Base32(secret);
        if (bytes.Length < 10 || digits is < 6 or > 8 || period is < 1 or > 300) throw new InvalidOperationException("That is not a 2FA setup key. Paste the key or otpauth:// link the site shows under \"can't scan the QR code\".");
        Span<byte> counter = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(counter, now.ToUnixTimeSeconds() / period);
        var hash = algorithm switch
        {
            "SHA1" => HMACSHA1.HashData(bytes, counter),
            "SHA256" => HMACSHA256.HashData(bytes, counter),
            "SHA512" => HMACSHA512.HashData(bytes, counter),
            _ => throw new InvalidOperationException($"2FA algorithm {algorithm} is not supported.")
        };
        var code = (BinaryPrimitives.ReadInt32BigEndian(hash.AsSpan(hash[^1] & 0x0F)) & 0x7FFFFFFF) % (int)Math.Pow(10, digits);
        return code.ToString().PadLeft(digits, '0');
    }

    static byte[] Base32(string text)
    {
        var output = new List<byte>();
        int buffer = 0, bits = 0;
        foreach (var c in text.ToUpperInvariant())
        {
            if (c is ' ' or '-' or '=') continue;
            var value = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567".IndexOf(c);
            if (value < 0) return [];
            buffer = (buffer << 5 | value) & 0xFFFF;
            bits += 5;
            if (bits >= 8) { bits -= 8; output.Add((byte)(buffer >> bits)); }
        }
        return [.. output];
    }

    /// <summary>Every saved secret in plain text (passwords, 2FA keys, API keys, connector keys), for scrubbing text a model will read.</summary>
    public static List<string> Secrets(DeckStore store)
    {
        var found = new List<string>(KeyValues());
        found.AddRange(Connectors.Secrets());
        foreach (var entry in Load(store))
            try
            {
                found.Add(Unprotect(entry.Secret));
                if (entry.Totp is null) continue;
                var key = Unprotect(entry.Totp);
                found.Add(key);
                if (Uri.TryCreate(key, UriKind.Absolute, out var link) && System.Web.HttpUtility.ParseQueryString(link.Query)["secret"] is { } inner) found.Add(inner);
            }
            catch (CryptographicException) { } // saved under another Windows user
        return found;
    }

    /// <summary>
    /// Page script that types one saved value into one field of AgentDeck's Browser tab. It re-checks the host inside the page, so a navigation
    /// between the check and the fill types nothing, and a password only ever goes into a password box (never a comment or search field).
    /// </summary>
    public static string FillScript(string? selector, string field, string value, string host)
    {
        static string Js(string s) => System.Text.Json.JsonSerializer.Serialize(s);
        return $$"""
            (() => {
              if (location.hostname !== {{Js(host)}}) return 'the page changed before the fill, nothing was typed';
              const field = {{Js(field)}};
              const pick = {
                password: 'input[type=password]',
                code: 'input[autocomplete="one-time-code"], input[name*="otp" i], input[id*="otp" i], input[name*="code" i], input[id*="code" i], input[inputmode=numeric]',
                username: 'input[autocomplete="username"], input[type=email], input[name*="user" i], input[name*="email" i], input[name*="login" i], input[type=text]'
              }[field];
              const el = [...document.querySelectorAll({{Js(selector ?? "")}} || pick)].find(e => e.getClientRects().length > 0 && !e.disabled && !e.readOnly);
              if (!el) return 'no matching ' + field + ' field is visible on the page';
              if (!(el instanceof HTMLInputElement)) return 'that selector is not an input box';
              if (field === 'password' && el.type !== 'password') return 'a password only goes into a password box';
              el.focus();
              const hide = [el];
              if (field === 'code') hide.push(...document.querySelectorAll(pick), ...(el.form || document).querySelectorAll('input[maxlength="1"]')); // the site may spread it over one box per digit
              if (field !== 'username') hide.forEach(e => e.style.setProperty('-webkit-text-security', 'disc', 'important'));
              Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set.call(el, {{Js(value)}});
              el.dispatchEvent(new Event('input', { bubbles: true }));
              el.dispatchEvent(new Event('change', { bubbles: true }));
              return 'ok';
            })()
            """;
    }

    /// <summary>A vault label for a site the person signs in to from the secure form: portal.acme.com becomes portal-acme-com.</summary>
    public static string LabelFor(string host, IReadOnlyList<VaultEntry> entries)
    {
        var label = NormalizeSite(host).Replace('.', '-');
        label = label[..Math.Min(36, label.Length)];
        var unique = label;
        for (var i = 2; entries.Any(e => e.Label.Equals(unique, StringComparison.OrdinalIgnoreCase)); i++) unique = label + "-" + i;
        return unique;
    }

    /// <summary>Page script: "password" when a sign-in box is visible, "code" for a one-time-code box, else "".</summary>
    public const string SignInProbe = """
        (() => {
          const shown = s => [...document.querySelectorAll(s)].some(e => e.getClientRects().length > 0 && !e.disabled);
          if (shown('input[type=password]')) return 'password';
          if (shown('input[autocomplete="one-time-code"], input[name*="otp" i], input[id*="otp" i]')) return 'code';
          return '';
        })()
        """;

    static readonly System.Text.Json.JsonSerializerOptions RelaxedJson = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Removes every saved password from text on its way back to a model.</summary>
    public static string Scrub(string text, IReadOnlyList<string> secrets)
    {
        foreach (var secret in secrets)
            if (secret.Length >= 4)
            {
                // Page scripts come back JSON-encoded, twice when the script itself returns JSON.stringify(...), so a quote or
                // backslash in a password is escaped once or more and the plain match misses. Three layers, deepest first.
                // Browsers escape the JavaScript way (\"), .NET's default the \u0022 way, so both chains are covered.
                var forms = new List<string>();
                foreach (var options in new[] { RelaxedJson, System.Text.Json.JsonSerializerOptions.Default })
                    for (var (form, layer) = (secret, 0); layer < 3; layer++)
                    {
                        var next = System.Text.Json.JsonSerializer.Serialize(form, options)[1..^1];
                        if (next == form) break;
                        forms.Add(form = next);
                    }
                foreach (var form in forms.Distinct().OrderByDescending(f => f.Length)) text = text.Replace(form, "[vault secret]");
                text = text.Replace(secret, "[vault secret]");
            }
        return text;
    }

    /// <summary>What the model is told for any browser task: how to sign in, and the saved labels, sites and usernames (never a password or key).</summary>
    public static string Prompt(IReadOnlyList<VaultEntry> entries) =>
        "\n\nSigning in: never ask the person for a password or code in chat, and never type one yourself. If a page needs a login with nothing saved for its site, " +
        "or a code the site texted or emailed, call browser_ask_login: AgentDeck asks the person in a secure form, saves the login and types it in, and you continue the task. " +
        "For a saved login, call browser_sign_in (label, and field username, password or code) in AgentDeck's Browser tab; in " + BrowserTool.Own.Name + ", type the placeholder text exactly. " +
        "AgentDeck fills real values only on the matching site. If a site needs something no form can carry (a captcha, a passkey, a new-device approval), " +
        "ask the person to finish that step in the browser and continue when they say they are done." +
        (entries.Count == 0 ? "" : "\nSaved logins:\n") +
        string.Join("\n", entries.Select(e => $"- {e.Label} ({e.Site}): {{{{vault:{e.Label}.username}}}} and {{{{vault:{e.Label}.password}}}}" +
            (e.Totp is null ? "" : $", 2FA code {{{{vault:{e.Label}.code}}}}")));

    // ---- API keys: add one, or import a whole .env file at once ----
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> Loaded = new(StringComparer.OrdinalIgnoreCase);

    public static List<ApiKey> LoadKeys(DeckStore store) => store.Load("apikeys", new List<ApiKey>());

    /// <summary>Decrypts saved keys into memory so code can read them. Call at startup and after any change.</summary>
    public static void ReloadKeys(DeckStore store)
    {
        Loaded.Clear();
        foreach (var key in LoadKeys(store))
            try { Loaded[key.Name] = Unprotect(key.Secret); } catch (System.Security.Cryptography.CryptographicException) { } // saved under another Windows user: skipped
    }

    /// <summary>A saved key, else the environment variable of the same name, else null.</summary>
    public static string? Key(string name) =>
        Loaded.TryGetValue(name, out var value) ? value : Environment.GetEnvironmentVariable(name) is { Length: > 0 } env ? env : null;

    public static IReadOnlyList<string> KeyValues() => [.. Loaded.Values];

    public static void SaveKey(DeckStore store, string name, string value)
    {
        name = name.Trim();
        if (!Regex.IsMatch(name, "^[A-Za-z_][A-Za-z0-9_]{0,63}$")) throw new InvalidOperationException("Key names use letters, numbers and underscores, like OPENAI_API_KEY.");
        if (value.Length == 0) throw new InvalidOperationException("Enter the key value.");
        var keys = LoadKeys(store).Where(k => !k.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
        keys.Add(new ApiKey(name, Protect(value)));
        store.Save("apikeys", keys.OrderBy(k => k.Name, StringComparer.OrdinalIgnoreCase).ToList());
        ReloadKeys(store);
    }

    public static void RemoveKey(DeckStore store, string name)
    {
        store.Save("apikeys", LoadKeys(store).Where(k => !k.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList());
        ReloadKeys(store);
    }

    /// <summary>Reads .env lines (NAME=value, export NAME=value, quotes, # comments) or a JSON object of names to values.</summary>
    public static List<(string Name, string Value)> ParseEnv(string text)
    {
        var found = new List<(string, string)>();
        text = text.Trim();
        if (text.StartsWith('{'))
        {
            using var doc = System.Text.Json.JsonDocument.Parse(text);
            foreach (var p in doc.RootElement.EnumerateObject())
                if (p.Value.ValueKind == System.Text.Json.JsonValueKind.String) found.Add((p.Name, p.Value.GetString()!));
            return found;
        }
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            if (line.StartsWith("export ")) line = line[7..].TrimStart();
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var value = line[(eq + 1)..].Trim();
            if (value.Length >= 2 && (value[0] == '"' || value[0] == '\'') && value[^1] == value[0]) value = value[1..^1];
            else if (value.IndexOf(" #", StringComparison.Ordinal) is var hash and > 0) value = value[..hash].TrimEnd();
            found.Add((line[..eq].Trim(), value));
        }
        return found;
    }

    /// <summary>Saves every valid entry from pasted text. Returns how many were saved and how many lines were skipped.</summary>
    public static (int Saved, int Skipped) ImportEnv(DeckStore store, string text)
    {
        int saved = 0, skipped = 0;
        foreach (var (name, value) in ParseEnv(text))
        {
            try { SaveKey(store, name, value); saved++; } catch (InvalidOperationException) { skipped++; }
        }
        return (saved, skipped);
    }

    public static string Mask(string value) => value.Length <= 8 ? "••••" : "••••" + value[^4..];
}
