-- Connect apps: one house Composio project, one Composio user (and Tool Router session) per AgentDeck account.
-- composio_keys: SHA-256 of each device key the app sends to the MCP proxy (the key itself is never stored).
-- Service role only: the composio function reads and writes them; no client policies.
create table if not exists public.composio_users (
  user_id uuid primary key references auth.users (id) on delete cascade,
  session_id text,
  mcp_url text,
  created_at timestamptz not null default now()
);
create table if not exists public.composio_keys (
  key_hash text primary key,
  user_id uuid not null references auth.users (id) on delete cascade,
  created_at timestamptz not null default now()
);
alter table public.composio_users enable row level security;
alter table public.composio_keys enable row level security;
