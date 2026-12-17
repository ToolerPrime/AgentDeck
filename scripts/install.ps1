# Publishes AgentDeck as one exe, installs it for this user, and adds Start menu and desktop shortcuts.
# Data stays in %LOCALAPPDATA%\AgentDeck. Run again to update.
# Ollama and Hermes are opt-in: -WithOllama installs Ollama with winget; -WithHermes runs Hermes's own unpinned remote installer.
param([switch]$SkipEngines, [switch]$WithOllama, [switch]$WithHermes)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$target = Join-Path $env:LOCALAPPDATA 'Programs\AgentDeck'
dotnet publish (Join-Path $root 'src\AgentDeck') -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o (Join-Path $root 'publish')
if ($LASTEXITCODE -ne 0) { throw 'Build failed; the installed AgentDeck was not changed.' }
# AgentDeck's own llama.cpp runtime runs .gguf files from %LOCALAPPDATA%\AgentDeck\models without Ollama.
if (-not $SkipEngines) { try { & (Join-Path $PSScriptRoot 'Install-LocalRuntime.ps1') } catch { Write-Warning "Local GGUF runtime not installed: $_" } }
# /T takes Jarvis's voice server down with it; left running, it locks the voice file and the copy below fails.
Get-Process AgentDeck -ErrorAction SilentlyContinue | ForEach-Object { taskkill /F /T /PID $_.Id | Out-Null; $_.WaitForExit(10000) }
# A voice server orphaned by an earlier AgentDeck (it ran from the install folder) would still lock the voice file.
Get-CimInstance Win32_Process | Where-Object { $_.CommandLine -like "*$target\Voice\*" } | ForEach-Object { taskkill /F /T /PID $_.ProcessId 2>$null | Out-Null }
New-Item -ItemType Directory -Force $target | Out-Null
Copy-Item (Join-Path $root 'publish\AgentDeck.exe') $target -Force
# The terminal page and the Hermes bridge are loose files the app loads from beside the exe.
# Jarvis's voice-server scripts and HUD page too, and his British Kokoro voices; without voices he can't speak.
New-Item -ItemType Directory -Force (Join-Path $target 'voices') | Out-Null
Copy-Item (Join-Path $root 'publish\voices\bm_*.npy') (Join-Path $target 'voices') -Force
Copy-Item (Join-Path $root 'publish\Terminal'), (Join-Path $root 'publish\Hermes'), (Join-Path $root 'publish\Ultron'), (Join-Path $root 'publish\Voice'), (Join-Path $root 'publish\Jarvis') $target -Recurse -Force
# Whisper.net looks for its native DLLs beside the exe, not inside the single-file bundle.
$whisper = Join-Path $env:USERPROFILE '.nuget/packages/whisper.net.runtime/1.9.1/build/win-x64'
New-Item -ItemType Directory -Force (Join-Path $target 'runtimes\win-x64') | Out-Null
Copy-Item (Join-Path $whisper '*.dll') (Join-Path $target 'runtimes\win-x64') -Force
$exe = Join-Path $target 'AgentDeck.exe'
$shell = New-Object -ComObject WScript.Shell
foreach ($folder in @([Environment]::GetFolderPath('Programs'), [Environment]::GetFolderPath('Desktop'))) {
  $link = $shell.CreateShortcut((Join-Path $folder 'AgentDeck.lnk'))
  $link.TargetPath = $exe
  $link.WorkingDirectory = $target
  $link.IconLocation = "$exe,0"
  $link.Description = 'AgentDeck: Claude, Codex and local models in one workspace'
  $link.Save()
}
# Optional engines, only when asked for: Ollama (free local models) and Hermes Agent. Codex and Claude Code sign in on their own.
if (-not $SkipEngines) {
  if ($WithOllama) {
    $ollama = (Get-Command ollama -ErrorAction SilentlyContinue) -or (Test-Path (Join-Path $env:LOCALAPPDATA 'Programs\Ollama\ollama.exe'))
    if (-not $ollama) { winget install --id Ollama.Ollama -e --silent --accept-source-agreements --accept-package-agreements }
  }
  if ($WithHermes) {
    Write-Warning '-WithHermes downloads and runs an unpinned remote script (https://hermes-agent.nousresearch.com/install.ps1). Its contents are not verified by AgentDeck.'
    $hermes = (Get-Command hermes -ErrorAction SilentlyContinue) -or (Test-Path (Join-Path $env:LOCALAPPDATA 'hermes\hermes-agent'))
    if (-not $hermes) { & ([scriptblock]::Create((Invoke-RestMethod 'https://hermes-agent.nousresearch.com/install.ps1'))) -NonInteractive -NoGatewayService }
  }
}
# Windows caches shortcut icons; refresh so a new icon shows right away.
ie4uinit.exe -show
Write-Output "Installed $exe"
