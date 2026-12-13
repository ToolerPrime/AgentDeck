# Installs Gods Eye View (Bilawal Sidhu, MIT) for AgentDeck's Jarvis HUD and registers its MCP server.
# Clones the repo, builds the panel, and registers `gods-eye` with Claude Code and Codex (user scope).
# Run once: powershell -ExecutionPolicy Bypass -File GodsEye\install.ps1
# Full 3D imagery needs your own Cesium ion or Google Maps key, entered in the globe's POWER UP panel (kept in its local .env).
[CmdletBinding()]
param(
  [string]$Dir  = (Join-Path $env:LOCALAPPDATA 'AgentDeck\GodsEye\gods-eye-view'),
  [string]$Repo = 'https://github.com/bilawalsidhu/gods-eye-view.git',
  [string]$Branch = 'main'
)
$ErrorActionPreference = 'Stop'

# Node 24+ is required (gods-eye's engines field). Fail early with a clear message.
$node = (Get-Command node -ErrorAction SilentlyContinue)
if (-not $node) { throw 'Node.js is not installed or not on PATH. Install Node.js 24 or newer, then re-run this script.' }
$ver = (& node -v).TrimStart('v')
$major = [int]($ver.Split('.')[0])
if ($major -lt 24) { throw "Gods Eye View needs Node.js 24+, found $ver. Upgrade Node, then re-run." }

# Clone or update the checkout.
if (Test-Path (Join-Path $Dir '.git')) {
  Write-Output "Updating $Dir"
  git -C $Dir fetch --depth 1 origin $Branch
  git -C $Dir reset --hard "origin/$Branch"
} else {
  Write-Output "Cloning $Repo into $Dir"
  New-Item -ItemType Directory -Force (Split-Path $Dir) | Out-Null
  git clone --depth 1 --branch $Branch $Repo $Dir
}

Push-Location $Dir
try {
  Write-Output 'Installing dependencies (npm ci)'
  if (Test-Path 'package-lock.json') { npm ci } else { npm install }
  Write-Output 'Building the panel'
  npm run build
  npm run build:panel
} finally { Pop-Location }

# Register the shipped stdio MCP server so Claude Code and Codex can drive the globe (show_in_gods_eye_view).
$stdio = Join-Path $Dir 'server\mcp\stdio.js'
if (-not (Test-Path $stdio)) { throw "MCP server not found at $stdio after build." }

$claude = (Get-Command claude -ErrorAction SilentlyContinue)
if ($claude) {
  Write-Output 'Registering gods-eye with Claude Code (user scope)'
  # Replace any earlier registration, then add this one.
  try { claude mcp remove gods-eye -s user 2>$null } catch {}
  claude mcp add gods-eye -s user -- node $stdio --api-base ("http://localhost:{0}" -f 4173)
} else {
  Write-Output 'Claude Code CLI not found; skipping its MCP registration.'
}

$codex = (Get-Command codex -ErrorAction SilentlyContinue)
if ($codex) {
  Write-Output 'Registering gods-eye with Codex'
  try { codex mcp add gods-eye -- node $stdio --api-base ("http://localhost:{0}" -f 4173) } catch { Write-Output "Codex registration skipped: $_" }
} else {
  Write-Output 'Codex CLI not found; skipping its MCP registration.'
}

Write-Output ''
Write-Output "Done. In AgentDeck: Settings > Jarvis > turn on 'Show the Gods Eye View globe in the HUD'."
Write-Output "Gods Eye View folder: $Dir"
Write-Output "Press G in the HUD (or the globe button) to open it."
