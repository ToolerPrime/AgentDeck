using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Web.WebView2.Core;

namespace AgentDeck;

// browser_elements, browser_click and browser_type: what an agent needs to drive a real site. Scripts and querySelector miss buttons inside web
// components (Nexus Mods draws its download buttons in a shadow root) and frames, and many sites ignore a script's el.click(), so the elements
// list walks open shadow roots and same-site frames, and clicks and typing go in through the DevTools protocol as real input.
public partial class MainWindow
{
    // Shared page helpers: every element in the document, its open shadow roots and same-site frames, and how to label, place and rank them.
    private const string DomHelpers = """
        const ad = (() => {
          const all = [];
          const visit = root => {
            for (const el of root.querySelectorAll('*')) {
              all.push(el);
              if (el.shadowRoot) visit(el.shadowRoot);
              if (el.tagName === 'IFRAME' || el.tagName === 'FRAME') { try { const d = el.contentDocument; if (d && d.documentElement) visit(d); } catch (e) { } }
            }
          };
          visit(document);
          const up = x => x.parentElement || (x.parentNode && x.parentNode.host) || (x.ownerDocument && x.ownerDocument.defaultView && x.ownerDocument.defaultView.frameElement) || null;
          const roles = ['button', 'link', 'tab', 'menuitem', 'checkbox', 'radio', 'option', 'switch', 'combobox', 'textbox', 'searchbox'];
          const interactive = x => {
            const t = x.tagName, r = (x.getAttribute('role') || '').toLowerCase();
            return t === 'A' && x.hasAttribute('href') || t === 'BUTTON' || t === 'SELECT' || t === 'TEXTAREA' || t === 'SUMMARY' || t === 'INPUT' && x.type !== 'hidden'
              || roles.includes(r) || x.hasAttribute('onclick') || x.isContentEditable && !(x.parentElement && x.parentElement.isContentEditable);
          };
          const offset = x => {
            let dx = 0, dy = 0, f = x.ownerDocument.defaultView.frameElement;
            while (f) { const r = f.getBoundingClientRect(); dx += r.left; dy += r.top; f = f.ownerDocument.defaultView.frameElement; }
            return { x: dx, y: dy };
          };
          const shown = x => {
            const r = x.getBoundingClientRect();
            if (r.width < 1 || r.height < 1) return false;
            const s = x.ownerDocument.defaultView.getComputedStyle(x);
            if (s.visibility === 'hidden' || s.display === 'none') return false;
            const o = offset(x);
            return r.right + o.x > 0 && r.left + o.x < innerWidth; // off-canvas menus sit at negative x
          };
          const label = x => {
            const img = x.querySelector && x.querySelector('img[alt]');
            return (x.getAttribute('aria-label') || x.innerText || (x.type === 'password' ? '' : x.value) || x.title || x.getAttribute('placeholder') || (img ? img.alt : '') || '')
              .toString().trim().replace(/\s+/g, ' ');
          };
          const menu = x => { for (let p = x; p; p = up(p)) if (p.matches && p.matches('nav,header,footer,[role=navigation],[role=menu],[role=menubar]')) return true; return false; };
          const kind = x => {
            const r = x.getAttribute('role'); if (r) return r.toLowerCase();
            const t = x.tagName.toLowerCase();
            if (t === 'a') return 'link';
            if (t === 'input') return ['button', 'submit', 'reset', 'image'].includes(x.type) ? 'button' : ['checkbox', 'radio'].includes(x.type) ? x.type : x.type === 'password' ? 'password' : 'textbox';
            if (t === 'textarea') return 'textbox';
            if (t === 'select') return 'select';
            return t === 'button' || t === 'summary' ? 'button' : x.isContentEditable ? 'textbox' : 'clickable';
          };
          const controls = () => { const items = all.filter(x => interactive(x) && shown(x)); return [...items.filter(x => !menu(x)), ...items.filter(menu)]; };
          return { all, up, offset, label, menu, kind, controls };
        })();
        """;

    /// <summary>Lists the page's visible controls with ref numbers and keeps them in the page for browser_click, browser_type and browser_download.</summary>
    internal const string ElementsScript = "(() => {" + DomHelpers + """
          const items = ad.controls(), list = items.slice(0, 250);
          window.__agentdeckRefs = list;
          const lines = list.map((x, i) => {
            const k = ad.kind(x);
            let line = '[' + i + '] ' + k + ' "' + ad.label(x).slice(0, 80) + '"';
            if (k === 'link' && x.href && String(x.href).startsWith('http')) line += ' -> ' + String(x.href).slice(0, 140);
            if (k === 'textbox' || k === 'select') line += ' = "' + String(x.value || x.innerText || '').slice(0, 40) + '"';
            if (x.disabled || x.getAttribute('aria-disabled') === 'true') line += ' (disabled)';
            if (ad.menu(x)) line += ' (site menu)';
            return line;
          });
          return document.title + '\n' + location.href + '\n' + items.length + ' controls' + (items.length > list.length ? ', the first ' + list.length + ' listed' : '')
            + ' (site-menu links last). Click with browser_click ref, type with browser_type ref, download with browser_download ref.\n\n' + lines.join('\n');
        })()
        """;

    // Finds the target (a ref from the last list, a CSS selector, or visible text: exact, then starts with, then whole words, menus last), scrolls it
    // into view, and returns where a real click lands and whether something else (a banner, a dialog) covers that spot.
    private const string TargetScript = "((ref, q) => {" + DomHelpers + """
          let el = null;
          if (ref !== null) {
            el = (window.__agentdeckRefs || [])[ref];
            if (!el || !el.isConnected) return { error: 'ref ' + ref + ' is not on the page any more. Call browser_elements again.' };
          } else {
            try { el = document.querySelector(q); } catch (e) { }
            if (!el) {
              const t = q.trim().toLowerCase().replace(/\s+/g, ' '), esc = t.replace(/[.*+?^${}()|[\]\\]/g, '\\$&'), word = new RegExp('\\b' + esc + '\\b');
              const items = ad.controls(), lab = x => ad.label(x).toLowerCase();
              el = items.find(x => lab(x) === t) || items.find(x => lab(x).startsWith(t)) || items.find(x => word.test(lab(x)));
            }
            if (!el) return { error: 'no visible button, link or field matching "' + q + '". Call browser_elements to see what is on the page.' };
          }
          el.scrollIntoView({ block: 'center', inline: 'center' });
          const r = el.getBoundingClientRect(), o = ad.offset(el);
          const x = r.left + o.x + r.width / 2, y = r.top + o.y + r.height / 2;
          let doc = document, hx = x, hy = y, hit = null;
          for (let i = 0; i < 5; i++) {
            let h = doc.elementFromPoint(hx, hy);
            while (h && h.shadowRoot) { const d = h.shadowRoot.elementFromPoint(hx, hy); if (!d || d === h) break; h = d; }
            hit = h;
            if (h && (h.tagName === 'IFRAME' || h.tagName === 'FRAME')) { try { const fr = h.getBoundingClientRect(), d = h.contentDocument; if (!d) break; hx -= fr.left; hy -= fr.top; doc = d; continue; } catch (e) { break; } }
            break;
          }
          const inside = (a, b) => { for (let p = a; p; p = ad.up(p)) if (p === b) return true; return false; };
          const covered = hit && !inside(hit, el) && !inside(el, hit) ? (ad.label(hit) || hit.tagName.toLowerCase()).slice(0, 60) : null;
          window.__agentdeckTarget = el;
          return { x, y, label: ad.kind(el) + ' "' + ad.label(el).slice(0, 60) + '"', covered, password: el.type === 'password' };
        })
        """;

    /// <summary>A ref as the model sent it: 3, 3.0, "3" or "[3]".</summary>
    internal static int? RefArg(JsonNode? node) => node is not JsonValue v ? null
        : v.TryGetValue<int>(out var i) ? i
        : v.TryGetValue<double>(out var d) && d == Math.Floor(d) && d is >= 0 and < int.MaxValue ? (int)d
        : v.TryGetValue<string>(out var s) && int.TryParse(s.Trim().Trim('[', ']'), out var p) ? p : null;

    private sealed record Target(double X, double Y, string Label, string? Covered, bool Password);

    private static async Task<(Target? Target, string? Error)> FindTargetAsync(CoreWebView2 core, int? reference, string? text)
    {
        if (reference is null && string.IsNullOrWhiteSpace(text)) return (null, "Error: give ref (from browser_elements) or the visible text of what to use.");
        var json = await core.ExecuteScriptAsync(TargetScript + "(" + (reference is { } r ? r.ToString(System.Globalization.CultureInfo.InvariantCulture) : "null") + "," + JsonSerializer.Serialize(text ?? "") + ")");
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return (null, "Error: the page did not answer. It may still be loading; try again.");
        if (root.TryGetProperty("error", out var error)) return (null, "Error: " + error.GetString());
        return (new Target(root.GetProperty("x").GetDouble(), root.GetProperty("y").GetDouble(), root.GetProperty("label").GetString() ?? "",
            root.TryGetProperty("covered", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null, root.GetProperty("password").GetBoolean()), null);
    }

    /// <summary>Clicks like a person: real mouse events at the element's center. If something covers it, the element's own click() runs instead and the reply says what covers it.</summary>
    internal static async Task<(string? Label, string? Error)> TrustedClickAsync(CoreWebView2 core, int? reference, string? text)
    {
        var (target, error) = await FindTargetAsync(core, reference, text);
        if (target is null) return (null, error);
        if (target.Covered is { } cover)
        {
            await core.ExecuteScriptAsync("window.__agentdeckTarget && window.__agentdeckTarget.click()");
            return (target.Label + $" (it was covered by \"{cover}\", so a script click was used; if nothing happened, close that first)", null);
        }
        async Task Mouse(string type, string button) => await core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent",
            JsonSerializer.Serialize(new { type, x = target.X, y = target.Y, button, buttons = type == "mousePressed" ? 1 : 0, clickCount = type == "mouseMoved" ? 0 : 1 }));
        await Mouse("mouseMoved", "none");
        await Mouse("mousePressed", "left");
        await Mouse("mouseReleased", "left");
        return (target.Label, null);
    }

    internal async Task<string> BrowserElementsAsync()
    {
        var web = await AgentBrowser();
        var json = await web.CoreWebView2.ExecuteScriptAsync(ElementsScript);
        return JsonSerializer.Deserialize<string>(json) ?? "Error: the page did not answer.";
    }

    internal async Task<string> BrowserClickAsync(int? reference, string? text)
    {
        var core = (await AgentBrowser()).CoreWebView2;
        var navigated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = false;
        void Starting(object? s, CoreWebView2NavigationStartingEventArgs e) => started = true;
        void Completed(object? s, CoreWebView2NavigationCompletedEventArgs e) => navigated.TrySetResult();
        core.NavigationStarting += Starting;
        core.NavigationCompleted += Completed;
        try
        {
            var (label, error) = await TrustedClickAsync(core, reference, text);
            if (error is not null) return error;
            Log("Agent clicked in the Browser");
            await Task.Delay(800); // let the page react; a click that navigates gets up to 15 seconds to load
            if (started) await Task.WhenAny(navigated.Task, Task.Delay(15_000));
            else await Task.Delay(400);
            return $"Clicked {label}.\nPage: {core.DocumentTitle}\n{core.Source}\nCall browser_elements to see the page now. If a button should save a file, use browser_download with its ref instead of browser_click.";
        }
        finally { core.NavigationStarting -= Starting; core.NavigationCompleted -= Completed; }
    }

    internal async Task<string> BrowserTypeAsync(int? reference, string? field, string text, bool submit)
    {
        var core = (await AgentBrowser()).CoreWebView2;
        var (target, error) = await FindTargetAsync(core, reference, field);
        if (target is null) return error!;
        if (target.Password) return "Error: AgentDeck never types passwords for an agent. Use browser_sign_in for a saved login, or browser_ask_login to have the person sign in.";
        await core.ExecuteScriptAsync("""
            (() => { const el = window.__agentdeckTarget; if (!el) return;
              el.focus();
              if (typeof el.select === 'function' && 'value' in el) el.select();
              else if (el.isContentEditable) { const s = el.ownerDocument.getSelection(); s.selectAllChildren(el); } })()
            """);
        await core.CallDevToolsProtocolMethodAsync("Input.insertText", JsonSerializer.Serialize(new { text }));
        if (submit)
            foreach (var type in new[] { "keyDown", "keyUp" })
                await core.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", JsonSerializer.Serialize(new { type, key = "Enter", code = "Enter", windowsVirtualKeyCode = 13, nativeVirtualKeyCode = 13, text = type == "keyDown" ? "\r" : "" }));
        Log("Agent typed in the Browser"); // never the text itself
        await Task.Delay(submit ? 1500 : 200);
        return $"Typed into {target.Label}{(submit ? " and pressed Enter" : "")}.\nPage: {core.DocumentTitle}\n{core.Source}";
    }
}
