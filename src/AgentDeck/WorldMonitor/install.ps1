# Installs World Monitor (Elie Habib, AGPL-3.0) for AgentDeck's Jarvis HUD and registers its MCP servers.
# Clones the repo into your own folder (it is never bundled into AgentDeck), installs its packages, and registers:
#   worldmonitor-free : AgentDeck's key-free MCP (WorldMonitor\mcp.mjs) over World Monitor's public data tiers.
#   worldmonitor      : World Monitor's hosted MCP with every tool, only when you pass -ApiKey (a Pro key, wm_...).
# Run once: powershell -ExecutionPolicy Bypass -File WorldMonitor\install.ps1 [-ApiKey wm_xxx]
[CmdletBinding()]
param(
  [string]$Dir  = (Join-Path $env:LOCALAPPDATA 'AgentDeck\WorldMonitor\worldmonitor'),
  [string]$Repo = 'https://github.com/koala73/worldmonitor.git',
  [string]$Branch = 'main',
  [string]$ApiKey = $env:WORLDMONITOR_API_KEY
)
$ErrorActionPreference = 'Stop'

# Node 24 is the version World Monitor pins in .nvmrc. Fail early with a clear message.
$node = (Get-Command node -ErrorAction SilentlyContinue)
if (-not $node) { throw 'Node.js is not installed or not on PATH. Install Node.js 24 or newer, then re-run this script.' }
$ver = (& node -v).TrimStart('v')
if ([int]($ver.Split('.')[0]) -lt 24) { throw "World Monitor needs Node.js 24+, found $ver. Upgrade Node, then re-run." }

if (Test-Path (Join-Path $Dir '.git')) {
  Write-Output "Updating $Dir"
  git -C $Dir fetch --depth 1 origin $Branch
  git -C $Dir reset --hard "origin/$Branch"
} else {
  Write-Output "Cloning $Repo into $Dir"
  New-Item -ItemType Directory -Force (Split-Path $Dir) | Out-Null
  git clone --depth 1 --branch $Branch $Repo $Dir
}
if ($LASTEXITCODE -ne 0) { throw "git failed (exit $LASTEXITCODE) for $Dir" }

Push-Location $Dir
try {
  Write-Output 'Installing dependencies (npm ci)'
  if (Test-Path 'package-lock.json') { npm ci } else { npm install }
  if ($LASTEXITCODE -ne 0) { throw "npm install failed (exit $LASTEXITCODE) in $Dir" }
} finally { Pop-Location }

# Copy the key-free MCP beside the checkout so its registration survives AgentDeck updates and moves.
$free = Join-Path (Split-Path $Dir) 'mcp.mjs'
Copy-Item (Join-Path $PSScriptRoot 'mcp.mjs') $free -Force
foreach ($cli in 'claude', 'codex') {
  if (-not (Get-Command $cli -ErrorAction SilentlyContinue)) { Write-Output "$cli CLI not found; skipping its MCP registration."; continue }
  Write-Output "Registering World Monitor with $cli"
  $scope = if ($cli -eq 'claude') { @('-s', 'user') } else { @() }
  try { & $cli mcp remove worldmonitor-free @scope 2>$null } catch {}
  & $cli mcp add worldmonitor-free @scope -- node $free
  if ($ApiKey) {
    try { & $cli mcp remove worldmonitor @scope 2>$null } catch {}
    if ($cli -eq 'claude') { claude mcp add --transport http worldmonitor https://worldmonitor.app/mcp -s user --header "X-WorldMonitor-Key: $ApiKey" }
    else { Write-Output 'Codex: add the hosted World Monitor MCP (https://worldmonitor.app/mcp, header X-WorldMonitor-Key) by hand.' }
  }
}

Write-Output ''
Write-Output "Done. In AgentDeck: Settings > Jarvis > turn on 'Show World Monitor in the HUD'."
Write-Output "World Monitor folder: $Dir"
if (-not $ApiKey) { Write-Output 'No API key: Jarvis answers from the public data tiers. A Pro key (worldmonitor.app/pro) adds country briefs, risk scores and search: re-run with -ApiKey wm_xxx.' }
