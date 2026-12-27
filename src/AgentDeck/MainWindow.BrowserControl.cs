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
          // The words of a field's own <label>, without the text of the controls inside it (a dropdown's choices, for one).
          const caption = x => [...(x.labels || [])].map(l => { const c = l.cloneNode(true); c.querySelectorAll('input,select,textarea,button,script,style').forEach(e => e.remove()); return c.textContent; }).join(' ').trim();
          // A password or one-time code, also one spread over a box per digit: its value is never listed.
          const secret = x => x.tagName === 'INPUT' && (x.type === 'password' || x.maxLength === 1 || (x.getAttribute('autocomplete') || '').includes('one-time-code') || x.style.getPropertyValue('-webkit-text-security') === 'disc');
          const label = x => {
            const img = x.querySelector && x.querySelector('img[alt]');
            return (x.getAttribute('aria-label') || caption(x) || x.innerText || (secret(x) ? '' : x.value) || x.title || x.getAttribute('placeholder') || (img ? img.alt : '') || '')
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
          const one = t => (t || '').trim().replace(/\s+/g, ' ');
          // What tells two controls with the same name apart: the text of the row or card around one, and the heading above it.
          const inside = (a, b) => { for (let p = a; p; p = up(p)) if (p === b) return true; return false; };
          let twins = null;
          const around = x => {
            const own = label(x); let best = '';
            if (!twins) { twins = new Map(); for (const c of all) if (interactive(c) && shown(c)) { const n = label(c); twins.has(n) ? twins.get(n).push(c) : twins.set(n, [c]); } }
            // A container that also holds the next control of the same name says the same about both, so the search stops below it.
            const same = twins.get(own) || [], at = same.indexOf(x), near = [same[at - 1], same[at + 1]].filter(Boolean);
            for (let p = up(x), i = 0; p && i < 6 && p.tagName !== 'BODY'; p = up(p), i++) {
              const t = one(p.innerText);
              if (t.length > 260 || near.some(n => inside(n, p))) break;
              if (t.length > own.length) best = t;
            }
            // A flat list has no row of its own: what stands between the control before it and this one belongs to it.
            if (!best && near.length) {
              let t = '';
              for (let s = x.previousSibling; s && t.length < 120 && !(s.nodeType === 1 && (interactive(s) || near.some(n => inside(n, s)))); s = s.previousSibling) t = one(s.innerText || s.textContent) + ' ' + t;
              best = one(t).slice(-120);
            }
            for (let p = x, i = 0; p && i < 12; p = up(p), i++)
              for (let s = p.previousElementSibling, n = 0; s && n < 200; s = s.previousElementSibling, n++)
                if (/^(H[1-6]|SUMMARY)$/.test(s.tagName)) return (one(s.innerText).slice(0, 80) + (best ? ' > ' + best : ''));
            return best;
          };
          // What a ref stands for. A field keeps its identity while its value changes; a running countdown does not change a button's.
          const print = x => {
            const k = kind(x);
            if (['textbox', 'password', 'select', 'checkbox', 'radio'].includes(k))
              return [k, x.getAttribute('aria-label') || '', x.name || '', x.id || '', x.getAttribute('placeholder') || ''].join('|');
            return [k, label(x), String(x.href || ''), around(x)].join('|').replace(/\b\d{1,2}:\d{2}(:\d{2})?\b/g, '#').replace(/\b\d+\s*(s|secs?|seconds?|mins?|minutes?|%)(?![a-z0-9])/gi, '#');
          };
          const live = x => x.isConnected && !!x.ownerDocument.defaultView;
          const refs = () => window.__agentdeckRefs && window.__agentdeckRefs.byRef ? window.__agentdeckRefs : (window.__agentdeckRefs = { byRef: new Map(), byEl: new WeakMap(), next: 0 });
          return { all, up, offset, label, secret, menu, kind, controls, around, print, live, refs };
        })();
        """;

    /// <summary>Lists the page's visible controls, whole records only, a page at a time or by search words, and keeps each ref in the page for
    /// browser_click, browser_type and browser_download. A ref number is never used twice, in any tab or document, and a control that now says
    /// something else gets a new one, so an old ref can only ever mean the control it was given for.</summary>
    private const string ElementsScript = "((start, query, from, budget) => {" + DomHelpers + """
          const refs = ad.refs();
          refs.next = Math.max(refs.next, start);
          for (const [n, r] of refs.byRef) if (!ad.live(r.el)) refs.byRef.delete(n);
          const all = ad.controls();
          let items = all, full = 0;
          const terms = query.toLowerCase().split(/\s+/).filter(Boolean).map(t => new RegExp((/^\d/.test(t) ? '(?<![0-9.])' : '') + t.replace(/[.*+?^${}()|[\]\\]/g, '\\$&') + (/\d$/.test(t) ? '(?![0-9])' : ''), 'i'));
          if (terms.length) {
            const scored = all.map((x, i) => {
              const own = ad.kind(x) + ' ' + ad.label(x), hay = own + ' ' + ad.around(x) + ' ' + String(x.href || '');
              return { x, i, hit: terms.filter(t => t.test(hay)).length, own: terms.filter(t => t.test(own)).length };
            }).filter(r => r.hit > 0).sort((a, b) => b.hit - a.hit || b.own - a.own || a.i - b.i);
            full = scored.filter(r => r.hit === terms.length).length;
            items = scored.filter(r => r.hit === (full ? terms.length : scored[0].hit)).map(r => r.x); // one common word must not bring the whole page back
          }
          const names = new Map();
          for (const x of all) { const n = ad.label(x); names.set(n, (names.get(n) || 0) + 1); }
          const refOf = x => {
            const print = ad.print(x), old = refs.byEl.get(x);
            if (old !== undefined && refs.byRef.has(old) && refs.byRef.get(old).print === print) return old;
            if (old !== undefined) refs.byRef.delete(old);
            const n = refs.next++;
            refs.byRef.set(n, { el: x, print }); refs.byEl.set(x, n);
            return n;
          };
          const record = x => {
            const k = ad.kind(x), name = ad.label(x);
            let line = '[' + refOf(x) + '] ' + k + ' "' + name.slice(0, 80) + '"';
            if (terms.length || names.get(name) > 1) { const where = ad.around(x); if (where && where !== name) line += ' in "' + where.slice(0, 180) + '"'; }
            if (k === 'link' && x.href && String(x.href).startsWith('http')) line += ' -> ' + String(x.href).slice(0, 140);
            if (k === 'textbox' || k === 'select') line += ad.secret(x) && x.value ? ' (filled)' : ' = "' + String(x.value || x.innerText || '').slice(0, 40) + '"';
            if (x.disabled || x.getAttribute('aria-disabled') === 'true') line += ' (disabled)';
            if (ad.menu(x)) line += ' (site menu)';
            return line;
          };
          const lines = []; let used = 0, at = Math.min(from, items.length);
          for (const first = at; at < items.length; at++) {
            const line = record(items[at]);
            if (at > first && used + line.length > budget) break;
            lines.push(line); used += line.length + 1;
          }
          const what = terms.length ? items.length + ' of ' + all.length + ' controls match ' + (full ? 'all of' : 'some of') + ' "' + query + '"' : items.length + ' controls (site-menu links last)';
          const shown = lines.length === items.length ? '' : ', showing ' + (at - lines.length + 1) + ' to ' + at;
          const more = at < items.length ? '\n\nMore controls follow: call again with from: ' + at + ', or narrow the list with query (a name, version or platform).' : '';
          const none = all.length === 0 ? '\nNothing to click was found in the page itself. If its buttons are drawn as a picture, a model that can see images can take a screenshot and click by x and y.' : '';
          return JSON.stringify({ count: items.length, full: terms.length === 0 || full > 0, next: refs.next, text: document.title + '\n' + location.href + '\n' + what + shown + '. Use a ref to click, type or download.\n\n' + lines.join('\n') + more + none });
        })
        """;

    // Finds the target (a ref from the last list, a CSS selector, or visible text: exact, then starts with, then whole words, menus last), scrolls it
    // into view, and returns where a real click lands and whether something else (a banner, a dialog) covers that spot.
    private static readonly string TargetScript = "((ref, q) => { const submitWords = new RegExp(" + JsonSerializer.Serialize(ActionLedger.SubmitWords) + ", 'i');" + DomHelpers + """
          let el = null;
          // Small models put the ref number in the text field. Refs start at 1000, so a page-number link is not mistaken for one.
          const loose = ref === null && /^\[?(\d{4,9})\]?$/.exec(q.trim());
          if (loose && ad.refs().byRef.has(+loose[1])) ref = +loose[1];
          if (ref !== null) {
            const kept = ad.refs().byRef.get(ref);
            if (!kept || !ad.live(kept.el)) return { error: 'ref ' + ref + ' is not on the page any more. Call browser_elements again.' };
            if (ad.print(kept.el) !== kept.print) return { error: 'ref ' + ref + ' now says "' + ad.label(kept.el).slice(0, 60) + '", not what it was listed as, so nothing was clicked. Call browser_elements again.' };
            el = kept.el;
          } else {
            try { el = document.querySelector(q); } catch (e) { }
            if (!el) {
              const t = q.trim().toLowerCase().replace(/\s+/g, ' '), esc = t.replace(/[.*+?^${}()|[\]\\]/g, '\\$&'), word = new RegExp('\\b' + esc + '\\b');
              const items = ad.controls(), lab = x => ad.label(x).toLowerCase();
              const same = items.filter(x => lab(x) === t && !ad.menu(x));
              if (same.length > 1 && new Set(same.map(x => x.href ? String(x.href) : ad.print(x))).size > 1)
                return { error: same.length + ' controls say "' + q + '" and they are not the same. Call browser_elements with query to see what is around each one, then use a ref.' };
              el = items.find(x => lab(x) === t) || items.find(x => lab(x).startsWith(t)) || items.find(x => word.test(lab(x)));
            }
            if (!el) return { error: 'no visible button, link or field matching "' + q + '". Call browser_elements to see what is on the page.' };
          }
          el.scrollIntoView({ block: 'center', inline: 'center', behavior: 'instant' });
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
          // A submit: a form's own button, or a button named for an action that changes something. Repeating one could send it twice.
          const k = ad.kind(el), type = (el.getAttribute('type') || '').toLowerCase();
          const submit = el.tagName === 'INPUT' ? ['submit', 'image'].includes(el.type) : el.tagName === 'BUTTON' && el.form && !['button', 'reset'].includes(type)
            || ['button', 'clickable', 'menuitem'].includes(k) && submitWords.test(ad.label(el));
          return { x, y, label: k + ' "' + ad.label(el).slice(0, 60) + '"', covered, password: el.type === 'password', disabled: !!(el.disabled || el.getAttribute('aria-disabled') === 'true'), submit: !!submit, print: ad.print(el) };
        })
        """;

    /// <summary>A ref as the model sent it: 3, 3.0, "3" or "[3]".</summary>
    internal static int? RefArg(JsonNode? node) => node is not JsonValue v ? null
        : v.TryGetValue<int>(out var i) ? i
        : v.TryGetValue<double>(out var d) && d == Math.Floor(d) && d is >= 0 and < int.MaxValue ? (int)d
        : v.TryGetValue<string>(out var s) && int.TryParse(s.Trim().Trim('[', ']'), out var p) ? p : null;

    private sealed record Target(double X, double Y, string Label, string? Covered, bool Password, bool Disabled, bool Submit, string Print)
    {
        public string Name => Label[(Label.IndexOf('"') + 1)..].TrimEnd('"');
    }

    private static async Task<(Target? Target, string? Error)> FindTargetAsync(CoreWebView2 core, int? reference, string? text)
    {
        if (reference is null && string.IsNullOrWhiteSpace(text)) return (null, "Error: give ref (from browser_elements) or the visible text of what to use.");
        var json = await core.ExecuteScriptAsync(TargetScript + "(" + (reference is { } r ? r.ToString(System.Globalization.CultureInfo.InvariantCulture) : "null") + "," + JsonSerializer.Serialize(text ?? "") + ")");
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return (null, "Error: the page did not answer. It may still be loading; try again.");
        if (root.TryGetProperty("error", out var error)) return (null, "Error: " + error.GetString());
        return (new Target(root.GetProperty("x").GetDouble(), root.GetProperty("y").GetDouble(), root.GetProperty("label").GetString() ?? "",
            root.TryGetProperty("covered", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null, root.GetProperty("password").GetBoolean(),
            root.GetProperty("disabled").GetBoolean(), root.GetProperty("submit").GetBoolean(), root.GetProperty("print").GetString() ?? ""), null);
    }

    /// <summary>Clicks like a person: real mouse events at the element's center. If something covers it, the element's own click() runs instead and the reply says what covers it.</summary>
    internal static async Task<(string? Label, string? Error)> TrustedClickAsync(CoreWebView2 core, int? reference, string? text)
    {
        var (target, error) = await FindTargetAsync(core, reference, text);
        return target is null ? (null, error) : await ClickTargetAsync(core, target, reference);
    }

    private static async Task<(string? Label, string? Error)> ClickTargetAsync(CoreWebView2 core, Target target, int? reference)
    {
        if (target.Covered is { } cover)
        {
            await core.ExecuteScriptAsync("window.__agentdeckTarget && window.__agentdeckTarget.click()");
            return (target.Label + $" (it was covered by \"{cover}\", so a script click was used; if nothing happened, close that first)", null);
        }
        // A dropdown's list is drawn by Windows, where no click of the agent can reach it.
        if (target.Label.StartsWith("select \"", StringComparison.Ordinal)) return (target.Label, $"Error: {target.Label} is a dropdown, so it was not clicked. Choose in it with browser_type: the same {(reference is null ? "field" : "ref")}, and the choice as text.");
        await MouseClickAsync(core, target.X, target.Y);
        return (target.Label, null);
    }

    /// <summary>Waits until the page has been drawn. The browser drops keys and clicks sent to a new page before its first picture, and says nothing.</summary>
    private static async Task DrawnAsync(CoreWebView2 core)
    {
        // A page that is not being shown draws nothing, so the wait ends by itself.
        await core.CallDevToolsProtocolMethodAsync("Runtime.evaluate", JsonSerializer.Serialize(new { awaitPromise = true,
            expression = "new Promise(done => { requestAnimationFrame(() => requestAnimationFrame(() => done())); setTimeout(done, 1000); })" }));
    }

    private static async Task MouseClickAsync(CoreWebView2 core, double x, double y)
    {
        await DrawnAsync(core);
        async Task Mouse(string type, string button) => await core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent",
            JsonSerializer.Serialize(new { type, x, y, button, buttons = type == "mousePressed" ? 1 : 0, clickCount = type == "mouseMoved" ? 0 : 1 }));
        await Mouse("mouseMoved", "none");
        await Mouse("mousePressed", "left");
        await Mouse("mouseReleased", "left");
    }

    /// <summary>A click at a spot in the last screenshot, for a page whose controls are only a picture. Screenshot pixels become page pixels here.</summary>
    internal static async Task<(string? Label, string? Error)> ClickAtAsync(CoreWebView2 core, double x, double y)
    {
        var (point, outside) = await PagePointAsync(core, x, y);
        if (outside is not null) return (null, outside);
        await MouseClickAsync(core, point.X, point.Y);
        return ($"the page at {x:0},{y:0}", null);
    }

    private static async Task<((double X, double Y) Point, string? Error)> PagePointAsync(CoreWebView2 core, double x, double y)
    {
        using var size = JsonDocument.Parse(await core.ExecuteScriptAsync("({ w: innerWidth, h: innerHeight, d: devicePixelRatio || 1 })"));
        var (w, h, scale) = (size.RootElement.GetProperty("w").GetDouble(), size.RootElement.GetProperty("h").GetDouble(), size.RootElement.GetProperty("d").GetDouble());
        if (x < 0 || y < 0 || x / scale > w || y / scale > h) return (default, $"Error: {x:0},{y:0} is outside the screenshot ({w * scale:0} by {h * scale:0}).");
        return ((x / scale, y / scale), null);
    }

    private static int nextRef = 1000; // ref numbers are handed out in blocks, so no two tabs or documents ever share one
    internal const int ControlsBudget = 7000; // characters of records in one reply; with its heading it fits every loop's result limit

    /// <summary>The page's controls, or the ones matching query. A query that matches nothing yet is looked for again until wait runs out, so a
    /// control the page adds late is found without a fixed pause.</summary>
    internal static async Task<string> ListControlsAsync(CoreWebView2 core, string? query, int from, TimeSpan wait, int budget = ControlsBudget, CancellationToken ct = default)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var start = Interlocked.Add(ref nextRef, 1000) - 1000;
            var json = JsonSerializer.Deserialize<string?>(await core.ExecuteScriptAsync(ElementsScript + $"({start},{JsonSerializer.Serialize(query?.Trim() ?? "")},{Math.Max(0, from)},{budget})"));
            if (json is null) { if (clock.Elapsed < wait) { await Task.Delay(250, ct); continue; } return "Error: the page did not answer. It may still be loading; try again."; }
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.GetProperty("full").GetBoolean() && clock.Elapsed < wait) { await Task.Delay(250, ct); continue; }
            // A page that already counted past the block moves the shared number up, so the next document starts above it.
            for (int seen = Volatile.Read(ref nextRef), used = root.GetProperty("next").GetInt32(); used > seen; seen = Volatile.Read(ref nextRef))
                Interlocked.CompareExchange(ref nextRef, used, seen);
            return root.GetProperty("text").GetString()!;
        }
    }

    /// <summary>The page's title, address and text from a character offset, cut at a line end, with where to continue.</summary>
    internal static async Task<string> PageTextAsync(CoreWebView2 core, int from, int max)
    {
        var json = JsonSerializer.Deserialize<string?>(await core.ExecuteScriptAsync(PageTextScript + $"({Math.Max(0, from)},{max})"));
        return json ?? "Error: the page did not answer. It may still be loading; try again.";
    }

    internal const string PageTextScript = """
        ((from, max) => {
          const seen = new Set(), links = [];
          const t = document.body ? document.body.innerText : '';
          let more = 0, used = 0;
          if (from === 0) for (const a of document.querySelectorAll('a[href]')) {
            const text = (a.title || a.getAttribute('aria-label') || a.innerText || '').trim().replace(/\s+/g, ' ');
            if (!text || !a.href.startsWith('http') || seen.has(a.href) || !a.getClientRects().length) continue;
            seen.add(a.href);
            const line = '- ' + text.slice(0, 100) + ' -> ' + a.href;
            if (links.length < 60 && used + line.length < max / 4) { links.push(line); used += line.length + 1; } else more++;
          }
          let end = Math.min(t.length, from + max - used);
          if (end < t.length) { const line = t.lastIndexOf('\n', end); if (line > from + max / 2) end = line; }
          return document.title + '\n' + location.href + '\n\n' + t.slice(from, end)
            + (end < t.length || from > 0 ? '\n\n[Characters ' + Math.min(from, t.length) + ' to ' + end + ' of ' + t.length + (end < t.length ? '. Continue with from: ' + end : '') + ']' : '')
            + (links.length ? '\n\nLinks (open one with browser_open):\n' + links.join('\n') + (more ? '\n[' + more + ' more links; find one with browser_elements and query]' : '') : '');
        })
        """;

    internal async Task<string> BrowserElementsAsync(string? query = null, int from = 0, double waitSeconds = 3, CancellationToken ct = default, string? find = null)
    {
        var tab = await AgentTabAsync();
        var list = await ListControlsAsync(tab.Web.CoreWebView2, query, from, TimeSpan.FromSeconds(Math.Clamp(waitSeconds, 0, 30)), ct: ct);
        // The answer goes first, so a long list that is cut short cannot take it along.
        return ScreenFinder.Installed && ScreenFinder.Phrase(find ?? "") is { Length: > 0 } what ? await FindInPageAsync(tab, what, ct) + "\n\n" + list : list;
    }

    internal async Task<string> BrowserClickAsync(int? reference, string? text, (double X, double Y)? at = null) =>
        await ClickAndSettleAsync(await AgentTabAsync(), reference, text, at);

    /// <summary>Whether an action made the tab load something, and when that finished. Action is the ledger entry of the click or Enter it watches.</summary>
    private sealed class NavigationWatch : IDisposable
    {
        private readonly CoreWebView2 core;
        private readonly TaskCompletionSource done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Started { get; private set; }
        public Task Done => done.Task;
        public bool Pending => Started && !done.Task.IsCompleted;
        public BrowserAction? Action { get; init; }
        public NavigationWatch(CoreWebView2 core) { this.core = core; core.NavigationStarting += Starting; core.NavigationCompleted += Completed; }
        private void Starting(object? s, CoreWebView2NavigationStartingEventArgs e) => Started = true;
        private void Completed(object? s, CoreWebView2NavigationCompletedEventArgs e) => done.TrySetResult();
        public void Dispose()
        {
            try { core.NavigationStarting -= Starting; core.NavigationCompleted -= Completed; }
            catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { } // the tab was closed
        }
    }

    /// <summary>What one tab's pages send, through that tab's own DevTools session (no debugging port, no other tab). Each request that can change
    /// something on a server goes to the action that was given last in this tab, so a click's reply says what the site answered, not only that it was clicked.
    /// A form or fetch that sends without loading a new page is seen the same as one that does.</summary>
    private sealed class TabNetwork
    {
        private readonly Dictionary<string, BrowserAction> byRequest = [];
        public BrowserAction? Current { get; set; }

        public static async Task<TabNetwork?> StartAsync(CoreWebView2 core)
        {
            var net = new TabNetwork();
            try
            {
                foreach (var (name, handle) in new (string, Action<JsonElement>)[] { ("Network.requestWillBeSent", net.Sending), ("Network.responseReceived", net.Answered), ("Network.loadingFailed", net.Failed) })
                    core.GetDevToolsProtocolEventReceiver(name).DevToolsProtocolEventReceived += (_, e) =>
                    {
                        try { using var doc = JsonDocument.Parse(e.ParameterObjectAsJson); handle(doc.RootElement); } catch (JsonException) { }
                    };
                // Small buffers: only methods, addresses and status codes are read, never bodies.
                await core.CallDevToolsProtocolMethodAsync("Network.enable", """{"maxTotalBufferSize":1048576,"maxResourceBufferSize":65536}""");
                return net;
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { return null; } // the tab was closed
        }

        private static string Id(JsonElement p) => p.GetProperty("requestId").GetString() ?? "";

        private void Sending(JsonElement p)
        {
            if (p.TryGetProperty("redirectResponse", out var moved)) Answer(Id(p), moved.GetProperty("status").GetInt32()); // a POST answered with a redirect was answered
            if (Current is not { } action || p.TryGetProperty("type", out var type) && type.GetString() is "Ping" or "CSPViolationReport") return; // beacons and reports are not the action
            var request = p.GetProperty("request");
            if (action.Sent(Id(p), request.GetProperty("method").GetString() ?? "", request.GetProperty("url").GetString() ?? "")) byRequest.TryAdd(Id(p), action);
        }

        private void Answered(JsonElement p) => Answer(Id(p), p.GetProperty("response").GetProperty("status").GetInt32());
        private void Answer(string id, int status) { if (byRequest.TryGetValue(id, out var a)) a.Answered(id, status); }

        private void Failed(JsonElement p)
        {
            if (!byRequest.TryGetValue(Id(p), out var a)) return;
            a.Broke(Id(p), p.TryGetProperty("canceled", out var c) && c.GetBoolean() ? "cancelled by the page" : p.TryGetProperty("errorText", out var t) ? t.GetString() ?? "" : "");
        }
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<BrowserTab, Task<TabNetwork?>> tabNetworks = new();
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, ActionLedger> ledgers = new();
    private static Task<TabNetwork?> NetworkAsync(BrowserTab tab) => tabNetworks.GetValue(tab, t => TabNetwork.StartAsync(t.Web.CoreWebView2));
    /// <summary>The page actions of one task (its tool session or browser run), or of the person's own tab when no task asks.</summary>
    internal static ActionLedger LedgerOf(object owner) => ledgers.GetValue(owner, _ => new ActionLedger());

    /// <summary>Records a click or Enter in the task's ledger, or says why an identical earlier one blocks it. No await between the check and the record,
    /// so two calls at once cannot both pass.</summary>
    private static BrowserAction? BeginAction(BrowserTab tab, TabNetwork? net, string key, string what, bool consequential, out string refused)
    {
        var ledger = LedgerOf(BrowserUser ?? tab);
        refused = ledger.Blocking(key) is { } earlier ? ActionLedger.Refusal(earlier) : "";
        if (refused.Length > 0) return null;
        var action = ledger.Begin(key, what, consequential);
        if (net is not null) net.Current = action;
        return action;
    }

    /// <summary>Waits for the page to react: a load it started, or requests it sent, up to the settle limit.</summary>
    private static async Task SettleAsync(NavigationWatch page)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        bool Busy() => (page.Pending || page.Action?.Open == true) && clock.Elapsed < SettleLimit;
        await Task.Delay(800);
        while (Busy()) await Task.Delay(100);
        await Task.Delay(page.Started ? 0 : 400); // a request a script sends a moment later still belongs to this action
        while (Busy()) await Task.Delay(100);
    }

    /// <summary>What the site was sent, for the reply. Empty for a plain click that sent nothing.</summary>
    private static string Outcome(BrowserAction? action) => action is null ? ""
        : action.Requests.Length > 0 ? $"; {action.Describe()} (operation {action.Id})"
        : action.Consequential ? "; no request to the site was seen, so nothing appears to have been sent" : "";

    internal static TimeSpan SettleLimit = TimeSpan.FromSeconds(15);

    /// <summary>Settles an earlier click or Enter whose page was still loading. Returns what happened to it instead of acting again, or null when there is none.</summary>
    private static async Task<string?> SettleEarlierAsync(BrowserTab tab)
    {
        if (tab.Unsettled is not { } earlier) return null;
        if (earlier.Page.Pending) await Task.WhenAny(earlier.Page.Done, Task.Delay(SettleLimit));
        if (earlier.Page.Pending) return $"Error: nothing was done, because the page is still working on {earlier.What}{Outcome(earlier.Page.Action)}. Doing it again could send it twice. Check with browser_read in a moment.";
        earlier.Page.Dispose();
        tab.Unsettled = null;
        return $"Nothing new was done: {earlier.What} only finished now{Outcome(earlier.Page.Action)}.\nPage: {tab.Web.CoreWebView2.DocumentTitle}\n{tab.Web.CoreWebView2.Source}\nLook at the page with browser_read before you act again.";
    }

    private async Task<string> ClickAndSettleAsync(BrowserTab tab, int? reference, string? text, (double X, double Y)? at)
    {
        if (await SettleEarlierAsync(tab) is { } earlier) return earlier;
        var core = tab.Web.CoreWebView2;
        var spot = at is { } xy && reference is null && string.IsNullOrWhiteSpace(text) ? xy : ((double X, double Y)?)null;
        Target? target = null;
        if (spot is null)
        {
            (target, var missing) = await FindTargetAsync(core, reference, text);
            if (target is null) return missing!;
            if (target.Disabled) return $"Error: {target.Label} is disabled, so it was not clicked. The page may still be working on an earlier action, or something else must be done first. Look with browser_read or browser_elements.";
        }
        var (point, outside) = target is null ? await PagePointAsync(core, spot!.Value.X, spot.Value.Y) : ((target.X, target.Y), null);
        if (outside is not null) return outside;
        if (await GuessRefusalAsync(tab, point.X, point.Y, target?.Print, target?.Name, listed: target is not null) is { } declined) return declined;
        var net = await NetworkAsync(tab);
        var what = "the click on " + (target?.Label ?? $"the page at {spot!.Value.X:0},{spot.Value.Y:0}");
        if (BeginAction(tab, net, ActionLedger.Key(core.Source, target?.Print ?? what), what, target?.Submit == true, out var refused) is not { } action) return refused;
        // A file this click starts would skip the download approval and its checks, so it is stopped. A download still awaited keeps its claim.
        var guard = tab.Watch is null ? tab.Watch = new DownloadWatch { Refuse = true } : null;
        var page = new NavigationWatch(core) { Action = action };
        try
        {
            string? label, error;
            try { (label, error) = target is null ? await ClickAtAsync(core, spot!.Value.X, spot.Value.Y) : await ClickTargetAsync(core, target, reference); }
            finally { action.Acting = false; }
            if (error is not null) return error;
            Log("Agent clicked in the Browser");
            await SettleAsync(page);
            Log($"Browser action {action.Id}: {action.Status}"); // never the page or what was sent
            if (guard?.Stopped is { Count: > 0 } files)
                return $"Error: clicking {label} saves a file ({string.Join(", ", files)}), so it was stopped and nothing was saved. Call browser_download with {(reference is { } r ? "ref " + r : "the same button")} to save and verify it.";
            if (page.Pending)
            {
                tab.Unsettled = ("the click on " + label, page);
                return $"Clicked {label}, and the page has not answered yet{Outcome(action)}. It may still go through, so do not click it again. Check with browser_read in a moment.";
            }
            core = (OwnTab() ?? tab).Web.CoreWebView2 ?? core; // a click that opened a new tab moved the task there
            if (action.Open) return $"Clicked {label}{Outcome(action)}. It may still go through, so do not click it again. Check with browser_read or browser_elements in a moment.\nPage: {core.DocumentTitle}\n{core.Source}";
            return $"Clicked {label}{Outcome(action)}.\nPage: {core.DocumentTitle}\n{core.Source}\nCall browser_elements to see the page now. If a button should save a file, use browser_download with its ref instead of browser_click.";
        }
        finally
        {
            if (guard is not null) Unwatch(guard);
            if (tab.Unsettled?.Page != page) page.Dispose();
        }
    }

    internal async Task<string> BrowserTypeAsync(int? reference, string? field, string text, bool submit)
    {
        var tab = await AgentTabAsync();
        if (await SettleEarlierAsync(tab) is { } earlier) return earlier;
        var core = tab.Web.CoreWebView2;
        BrowserAction? action = null;
        if (submit)
        {
            // Enter sends the form. The same text sent again in the same field is the same action; the text itself is only hashed.
            var (target, missing) = await FindTargetAsync(core, reference, field);
            if (target is null) return missing!;
            var net = await NetworkAsync(tab);
            action = BeginAction(tab, net, ActionLedger.Key(core.Source, target.Print, text), "pressing Enter in " + target.Label, true, out var refused);
            if (action is null) return refused;
        }
        var page = new NavigationWatch(core) { Action = action };
        try
        {
            string result;
            try { result = await TypeAsync(core, reference, field, text, submit); }
            finally { if (action is not null) action.Acting = false; }
            if (action is null || result.StartsWith("Error:", StringComparison.Ordinal)) return result;
            await SettleAsync(page);
            Log($"Browser action {action.Id}: {action.Status}");
            var typed = result.Split('\n')[0].TrimEnd('.') + Outcome(action) + ".";
            if (page.Pending)
            {
                tab.Unsettled = ("the Enter key", page);
                return typed + " The page has not answered yet. It may still go through, so do not send it again. Check with browser_read in a moment.";
            }
            return typed + (action.Open ? " It may still go through, so do not send it again. Check with browser_read in a moment." : "") + $"\nPage: {core.DocumentTitle}\n{core.Source}";
        }
        finally { if (tab.Unsettled?.Page != page) page.Dispose(); }
    }

    internal async Task<string> TypeAsync(CoreWebView2 core, int? reference, string? field, string text, bool submit)
    {
        var (target, error) = await FindTargetAsync(core, reference, field);
        if (target is null) return error!;
        if (target.Password) return "Error: AgentDeck never types passwords for an agent. Use browser_sign_in for a saved login, or browser_ask_login to have the person sign in.";
        // A dropdown takes one of its choices, not keystrokes; keys sent to it, or to a button, can land in another field.
        var picked = JsonSerializer.Deserialize<string?>(await core.ExecuteScriptAsync("(want => {" + """
              const el = window.__agentdeckTarget; if (!el) return null;
              if (['BUTTON', 'A', 'SUMMARY'].includes(el.tagName) || el.tagName === 'INPUT' && ['checkbox', 'radio', 'button', 'submit', 'reset', 'image', 'file'].includes(el.type)) return 'Error: that is not a field to type in. Use browser_click for it.';
              if (el.tagName !== 'SELECT') return null;
              const clean = t => (t || '').trim().replace(/\s+/g, ' ').toLowerCase(), w = clean(want), all = [...el.options].filter(o => !o.disabled);
              let hits = all.filter(o => clean(o.text) === w || clean(o.value) === w);
              if (!hits.length && w) hits = all.filter(o => clean(o.text).includes(w));
              if (hits.length !== 1) return 'Error: ' + (hits.length ? 'several choices match' : 'no such choice') + ' in this dropdown. The choices are: ' + all.slice(0, 40).map(o => '"' + o.text.trim().slice(0, 60) + '"').join(', ') + '.';
              el.focus(); el.value = hits[0].value;
              if (!hits[0].selected) hits[0].selected = true;
              el.dispatchEvent(new Event('input', { bubbles: true })); el.dispatchEvent(new Event('change', { bubbles: true }));
              return 'Chose "' + hits[0].text.trim().slice(0, 80) + '" in ';
            """ + "})(" + JsonSerializer.Serialize(text) + ")"));
        if (picked?.StartsWith("Error:", StringComparison.Ordinal) == true) return picked;
        if (picked is null)
        {
            await core.ExecuteScriptAsync("""
            (() => { const el = window.__agentdeckTarget; if (!el) return;
              el.focus();
              if (typeof el.select === 'function' && 'value' in el) el.select();
              else if (el.isContentEditable) { const s = el.ownerDocument.getSelection(); s.selectAllChildren(el); } })()
            """);
            await core.CallDevToolsProtocolMethodAsync("Input.insertText", JsonSerializer.Serialize(new { text }));
        }
        if (submit) await DrawnAsync(core);
        if (submit)
            foreach (var type in new[] { "keyDown", "keyUp" })
                await core.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", JsonSerializer.Serialize(new { type, key = "Enter", code = "Enter", windowsVirtualKeyCode = 13, nativeVirtualKeyCode = 13, text = type == "keyDown" ? "\r" : "" }));
        Log("Agent typed in the Browser"); // never the text itself
        await Task.Delay(200); // after Enter, BrowserTypeAsync waits for the page and what it sent
        return $"{picked ?? "Typed into "}{target.Label}{(submit ? " and pressed Enter" : "")}.\nPage: {core.DocumentTitle}\n{core.Source}";
    }
}
