// Connect apps for AgentDeck: the house Composio key stays here; the app never sees it.
// POST {action:"catalog"}            every Composio toolkit: slug, name, description, logo, categories (cached 1 h)
// POST {action:"connections"}        toolkit slugs this account has connected
// POST {action:"link", toolkit}      a sign-in page for one app (opens in the user's browser)
// POST {action:"disconnect", toolkit} remove this account's connection to one app
// POST {action:"enable"}             a device key for the MCP proxy (returned once, stored hashed)
// POST /composio/mcp                 MCP proxy: the app's agents talk to their own Composio session through here
// Auth: an AgentDeck session (Authorization: Bearer <jwt>) or the device key (x-agentdeck-key). Deploy with --no-verify-jwt.
import { createClient } from "jsr:@supabase/supabase-js@2";

const API = "https://backend.composio.dev/api/v3.1";
const KEY = Deno.env.get("COMPOSIO_API_KEY") ?? "";
const admin = createClient(Deno.env.get("SUPABASE_URL")!, Deno.env.get("SUPABASE_SERVICE_ROLE_KEY")!, { auth: { persistSession: false } });
const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } });
const sha = async (text: string) => Array.from(new Uint8Array(await crypto.subtle.digest("SHA-256", new TextEncoder().encode(text))), (b) => b.toString(16).padStart(2, "0")).join("");

async function composio(path: string, init: RequestInit = {}) {
  const res = await fetch(API + path, { ...init, headers: { "x-api-key": KEY, "Content-Type": "application/json", ...(init.headers ?? {}) } });
  const body = await res.json().catch(() => ({}));
  if (!res.ok) throw new Error(body?.error?.message ?? `Composio ${res.status}`);
  return body;
}

async function who(req: Request): Promise<string | null> {
  const device = req.headers.get("x-agentdeck-key");
  if (device) {
    const row = await admin.from("composio_keys").select("user_id").eq("key_hash", await sha(device)).maybeSingle();
    return row.data?.user_id ?? null;
  }
  const jwt = req.headers.get("Authorization")?.replace(/^Bearer /, "");
  if (!jwt) return null;
  const user = await admin.auth.getUser(jwt);
  return user.data.user?.id ?? null;
}

// One Tool Router session per account, reused; recreated when Composio forgets it.
async function session(userId: string, fresh = false): Promise<{ id: string; url: string; headers: Record<string, string> }> {
  const row = (await admin.from("composio_users").select("session_id, mcp_url").eq("user_id", userId).maybeSingle()).data;
  if (!fresh && row?.session_id && row.mcp_url) return { id: row.session_id, url: row.mcp_url, headers: {} };
  const s = await composio("/tool_router/session", { method: "POST", body: JSON.stringify({ user_id: userId }) });
  const id = s.session_id ?? s.id ?? s.session?.id;
  const mcp = s.mcp ?? s.session?.mcp;
  if (!id || !mcp?.url) throw new Error("Composio did not return a session");
  await admin.from("composio_users").upsert({ user_id: userId, session_id: id, mcp_url: mcp.url });
  return { id, url: mcp.url, headers: mcp.headers ?? {} };
}

let catalog: { at: number; items: unknown[] } | null = null;
async function allToolkits() {
  if (catalog && Date.now() - catalog.at < 3_600_000) return catalog.items;
  const items: unknown[] = [];
  let cursor = "";
  for (let page = 0; page < 10; page++) { // 1,000 a page; 10 pages is far past today's catalog
    const r = await composio(`/toolkits?limit=1000&sort_by=usage${cursor ? "&cursor=" + encodeURIComponent(cursor) : ""}`);
    for (const t of r.items ?? []) {
      items.push({ slug: t.slug, name: t.name, description: t.meta?.description ?? "", logo: t.meta?.logo ?? "", url: t.meta?.app_url ?? "",
        categories: (t.meta?.categories ?? []).map((c: { name: string }) => c.name), tools: t.meta?.tools_count ?? 0, noAuth: !!t.no_auth });
    }
    if (!r.next_cursor || (r.items ?? []).length === 0) break;
    cursor = r.next_cursor;
  }
  catalog = { at: Date.now(), items };
  return items;
}

Deno.serve(async (req) => {
  if (!KEY) return json({ error: "Connect apps is not set up on this server yet (COMPOSIO_API_KEY)." }, 503);
  const userId = await who(req);
  if (!userId) return json({ error: "Sign in to your AgentDeck account first." }, 401);
  try {
    if (new URL(req.url).pathname.endsWith("/mcp")) {
      let s = await session(userId);
      const forward = (url: string, extra: Record<string, string>) => fetch(url, {
        method: req.method, body: req.method === "GET" ? undefined : body,
        headers: { ...extra, "x-api-key": KEY, "Content-Type": req.headers.get("Content-Type") ?? "application/json",
          Accept: req.headers.get("Accept") ?? "application/json, text/event-stream", ...(req.headers.get("mcp-session-id") ? { "mcp-session-id": req.headers.get("mcp-session-id")! } : {}) },
      });
      const body = req.method === "GET" ? undefined : await req.text();
      let up = await forward(s.url, s.headers);
      if (up.status === 404) { s = await session(userId, true); up = await forward(s.url, s.headers); }
      const headers = new Headers({ "Content-Type": up.headers.get("Content-Type") ?? "application/json" });
      if (up.headers.get("mcp-session-id")) headers.set("mcp-session-id", up.headers.get("mcp-session-id")!);
      return new Response(up.body, { status: up.status, headers });
    }
    const { action, toolkit } = await req.json().catch(() => ({}));
    if (action === "catalog") return json({ items: await allToolkits() });
    if (action === "connections") {
      const r = await composio(`/connected_accounts?user_ids=${encodeURIComponent(userId)}&statuses=ACTIVE&limit=1000`);
      return json({ connected: [...new Set((r.items ?? []).map((a: { toolkit?: { slug?: string } }) => a.toolkit?.slug).filter(Boolean))] });
    }
    if (action === "link") {
      if (typeof toolkit !== "string" || !/^[a-z0-9_-]{1,80}$/i.test(toolkit)) return json({ error: "toolkit required" }, 400);
      const go = async (fresh: boolean) => composio(`/tool_router/session/${(await session(userId, fresh)).id}/link`, { method: "POST", body: JSON.stringify({ toolkit }) });
      const r = await go(false).catch(() => go(true));
      const url = r.redirect_url ?? r.redirectUrl;
      return url ? json({ url }) : json({ error: "Composio did not return a sign-in page" }, 502);
    }
    if (action === "disconnect") {
      if (typeof toolkit !== "string" || !/^[a-z0-9_-]{1,80}$/i.test(toolkit)) return json({ error: "toolkit required" }, 400);
      const r = await composio(`/connected_accounts?user_ids=${encodeURIComponent(userId)}&toolkit_slugs=${encodeURIComponent(toolkit)}&limit=100`);
      for (const a of r.items ?? []) await composio(`/connected_accounts/${a.id}`, { method: "DELETE" });
      return json({ ok: true });
    }
    if (action === "enable") {
      const key = crypto.randomUUID() + crypto.randomUUID();
      const saved = await admin.from("composio_keys").insert({ key_hash: await sha(key), user_id: userId });
      if (saved.error) throw new Error(saved.error.message);
      return json({ key, mcp_url: Deno.env.get("SUPABASE_URL") + "/functions/v1/composio/mcp" });
    }
    return json({ error: "unknown action" }, 400);
  } catch (e) {
    return json({ error: (e as Error).message }, 502);
  }
});
