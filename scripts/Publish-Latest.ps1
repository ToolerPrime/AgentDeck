# Keeps the website's download on nealcaffery2 main: when main has a commit with no
# release yet, builds the installer and publishes it as the latest public release.
# The site links releases/latest/download/AgentDeck-Setup.exe, so that link follows.
# Run on a schedule from a clean checkout (the "AgentDeck Auto Release" task on JARVIS).
# Needs the .NET 8 SDK, Inno Setup 6, and gh signed in with write on nealcaffery2/AgentDeck.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$repo = 'nealcaffery2/AgentDeck'
New-Item -ItemType Directory -Force (Join-Path $root 'artifacts') | Out-Null
Start-Transcript -Append -Path (Join-Path $root 'artifacts\autorelease.log') | Out-Null
try {
  git -C $root fetch -q https://github.com/nealcaffery2/AgentDeck.git main
  if ($LASTEXITCODE -ne 0) { throw 'git fetch failed.' }
  git -C $root checkout -q --detach FETCH_HEAD
  if ($LASTEXITCODE -ne 0 -or (git -C $root status --porcelain)) { throw 'Release checkout is not clean.' }
  # Same count AgentDeck.csproj uses for its version.
  $version = "0.7.$(git -C $root rev-list --count d9b5cc9..HEAD)"
  $tag = "v$version"
  $published = gh release list -R $repo -L 100 --json tagName -q '.[].tagName'
  if ($LASTEXITCODE -ne 0) { throw 'gh release list failed.' }
  if ($published -contains $tag) { "$(Get-Date -f s) $tag already published"; return }

  & (Join-Path $PSScriptRoot 'Build-Installer.ps1') | Out-Host
  $exe = Join-Path $root 'artifacts\installer\AgentDeck-Setup.exe'
  $commit = git -C $root log -1 --format='%h %s'
  $notes = "One-click Windows installer built from AgentDeck main at $commit.`n`n" +
    "Run **AgentDeck-Setup.exe**: installs for your Windows account (no admin), adds Start menu and desktop shortcuts, and opens AgentDeck when it finishes. Run it again to update.`n`n" +
    'Website: https://agentdeck-preview.pages.dev'
  gh release create $tag $exe -R $repo --target (git -C $root rev-parse HEAD) --latest --title "AgentDeck $version" --notes $notes
  if ($LASTEXITCODE -ne 0) { throw 'gh release create failed.' }
  "$(Get-Date -f s) published $tag ($commit)"
} finally { Stop-Transcript | Out-Null }
