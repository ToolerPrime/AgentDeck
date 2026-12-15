#!/usr/bin/env node
// Key-free World Monitor MCP for Jarvis: reads World Monitor's public bootstrap tiers (the same data its dashboard and
// terminal client read without a key) and returns one section at a time, trimmed so an answer fits in a model's context.
// Dependency-free stdio JSON-RPC. The hosted MCP (https://worldmonitor.app/mcp) has every tool but needs a Pro key.
import { createInterface } from 'node:readline';

const arg = (name, fallback) => { const i = process.argv.indexOf(name); return i > 0 ? process.argv[i + 1] : fallback; };
const BASE = (arg('--base-url', process.env.WORLDMONITOR_BASE_URL) || 'https://api.worldmonitor.app').replace(/\/+$/, '');
// Its WAF blocks generic library User-Agents; a descriptive one is what its own CLI sends.
const UA = 'agentdeck-jarvis/1.0 (+https://github.com/ToolerPrime/AgentDeck)';
const TIERS = ['fast', 'slow'];
const cache = new Map(); // tier -> { at, data }

async function tier(name) {
  const hit = cache.get(name);
  if (hit && Date.now() - hit.at < 60_000) return hit.data;
  const res = await fetch(`${BASE}/api/bootstrap?tier=${name}&public=1`, { headers: { 'user-agent': UA, accept: 'application/json' }, signal: AbortSignal.timeout(30_000) });
  if (!res.ok) throw new Error(`World Monitor ${name} tier: HTTP ${res.status}`);
  const data = (await res.json()).data ?? {};
  cache.set(name, { at: Date.now(), data });
  return data;
}

// Cuts every array to `limit` items (recursively) and the whole answer to `max` characters.
function trim(value, limit, max = 24_000) {
  const cut = (v) => Array.isArray(v) ? v.slice(0, limit).map(cut) : v && typeof v === 'object' ? Object.fromEntries(Object.entries(v).map(([k, x]) => [k, cut(x)])) : v;
  const text = JSON.stringify(cut(value));
  return text.length > max ? text.slice(0, max) + ' …(truncated)' : text;
}

const TOOLS = [{
  name: 'world_monitor_data',
  description: 'Live global-intelligence data from World Monitor (no key needed): earthquakes, outages, cyber/DDoS, markets, commodities, crypto, '
    + 'shipping and chokepoints, theater posture, country risk scores, predictions, weather alerts, wildfires, unrest, armed conflict (UCDP), '
    + 'sanctions, security advisories, disease outbreaks, energy and more. Call with no section to list the sections, then call again with one.',
  inputSchema: { type: 'object', properties: {
    section: { type: 'string', description: 'A section name from the list, e.g. earthquakes, riskScores, marketQuotes, unrestEvents, ucdpEvents.' },
    limit: { type: 'integer', description: 'Most items per list (default 15).', minimum: 1, maximum: 100 },
  } },
}];

async function call(name, args = {}) {
  if (name !== 'world_monitor_data') throw new Error(`Unknown tool ${name}`);
  const tiers = await Promise.all(TIERS.map(tier));
  if (!args.section) return 'Sections: ' + tiers.flatMap(Object.keys).sort().join(', ');
  const data = tiers.find((t) => args.section in t)?.[args.section];
  if (data === undefined) return `No section "${args.section}". Call without a section to list them.`;
  return trim(data, args.limit ?? 15);
}

function reply(id, result, error) { process.stdout.write(JSON.stringify(error ? { jsonrpc: '2.0', id, error } : { jsonrpc: '2.0', id, result }) + '\n'); }

createInterface({ input: process.stdin }).on('line', async (line) => {
  let msg; try { msg = JSON.parse(line); } catch { return; }
    const { id, method, params } = msg;
    if (id === undefined) return; // notifications need no answer
    try {
      if (method === 'initialize') reply(id, { protocolVersion: params?.protocolVersion ?? '2025-06-18', capabilities: { tools: {} }, serverInfo: { name: 'worldmonitor-free', version: '1.0.0' } });
      else if (method === 'tools/list') reply(id, { tools: TOOLS });
      else if (method === 'tools/call') {
        try { reply(id, { content: [{ type: 'text', text: await call(params.name, params.arguments) }] }); }
        catch (e) { reply(id, { content: [{ type: 'text', text: String(e.message ?? e) }], isError: true }); }
      } else if (method === 'ping') reply(id, {});
      else reply(id, undefined, { code: -32601, message: `Method not found: ${method}` });
    } catch (e) { reply(id, undefined, { code: -32603, message: String(e.message ?? e) }); }
  });
