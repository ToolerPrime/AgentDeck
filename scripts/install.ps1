# Publishes AgentDeck as one exe, installs it for this user, and adds Start menu and desktop shortcuts.
# Data stays in %LOCALAPPDATA%\AgentDeck. Run again to update.
# Ollama and Hermes are opt-in: -WithOllama installs Ollama with winget; -WithHermes runs Hermes's own unpinned remote installer.
# Provenance: refuses a dirty git tree (-AllowDirty overrides), backs up the installed program and AgentDeck's data to
# %LOCALAPPDATA%\AgentDeck\backups\<timestamp> first, stops (never kills) if AgentDeck is running unless -CloseRunning, and
# checks that the installed exe reports the commit it was built from and can draw Watts from the installed files.
param([switch]$SkipEngines, [switch]$WithOllama, [switch]$WithHermes, [switch]$AllowDirty, [switch]$CloseRunning)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$target = Join-Path $env:LOCALAPPDATA 'Programs\AgentDeck'
$data = Join-Path $env:LOCALAPPDATA 'AgentDeck'

# Windows PowerShell 5.1 turns native stderr into a terminating error under 'Stop' when it is redirected; run git with 'Continue' and read the exit code.
$script:gitExit = 0
function Invoke-Git {
  $previous = $ErrorActionPreference
  $ErrorActionPreference = 'Continue'
  try { $output = & git -C $root @args 2>$null; $script:gitExit = $LASTEXITCODE } finally { $ErrorActionPreference = $previous }
  return $output
}

# (a) Source commit. The installed binary must map to a commit that can be pushed and reviewed.
$commit = 'unknown'
if (Get-Command git -ErrorAction SilentlyContinue) {
  $head = (Invoke-Git rev-parse HEAD)
  if ($script:gitExit -eq 0 -and $head -match '^[0-9a-f]{40}$') {
    $commit = $head
    $dirty = @(Invoke-Git status --porcelain)
    if ($script:gitExit -ne 0) { throw 'Could not read the git status, so the build cannot be traced. Pass -AllowDirty to install anyway. Nothing was changed.' }
    if ($dirty.Count -gt 0 -and -not $AllowDirty) {
      throw "The working tree has $($dirty.Count) uncommitted change(s), so the installed build could not be traced to a commit. Commit (and push) them, or pass -AllowDirty to install anyway. Nothing was changed."
    }
    if ($dirty.Count -gt 0) { Write-Warning "-AllowDirty: installing a build with $($dirty.Count) uncommitted change(s); it will not match commit $commit exactly." }
  }
}
if ($commit -eq 'unknown' -and -not $AllowDirty) { throw 'Could not read the git commit (git missing or not a checkout), so the build cannot be traced. Pass -AllowDirty to install anyway. Nothing was changed.' }
Write-Output "Source commit: $commit"

# (c) A running AgentDeck is never killed by surprise. Checked before the slow publish so the answer comes fast.
$running = @(Get-Process AgentDeck -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq (Join-Path $target 'AgentDeck.exe') })
if ($running.Count -gt 0 -and -not $CloseRunning) {
  throw 'AgentDeck is running. Close it (File > Exit, or the window close button) and run this again, or run this with -CloseRunning to ask it to close gracefully first. Nothing was changed.'
}
dotnet publish (Join-Path $root 'src\AgentDeck') -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o (Join-Path $root 'publish')
if ($LASTEXITCODE -ne 0) { throw 'Build failed; the installed AgentDeck was not changed.' }
# Before anything is closed or replaced: the published build must have Watts's pictures and draw them.
try { & (Join-Path $PSScriptRoot 'Test-Assets.ps1') -Folder (Join-Path $root 'publish') } catch { throw "$_ The installed AgentDeck was not changed." }
# AgentDeck's own llama.cpp runtime runs .gguf files from %LOCALAPPDATA%\AgentDeck\models without Ollama.
if (-not $SkipEngines) { try { & (Join-Path $PSScriptRoot 'Install-LocalRuntime.ps1') } catch { Write-Warning "Local GGUF runtime not installed: $_" } }
# -CloseRunning: ask the window to close and give it time to save, and only then stop what is left.
# /T takes Jarvis's voice server down with it; left running, it locks the voice file and the copy below fails.
# Only close the installed instance when requested. Other checkouts can be serving isolated MCP tasks.
$running = @(Get-Process AgentDeck -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq (Join-Path $target 'AgentDeck.exe') })
if ($running.Count -gt 0 -and -not $CloseRunning) { throw 'AgentDeck opened while publishing. Close it and retry.' }
foreach ($process in $running) {
  Write-Output "Asking AgentDeck (pid $($process.Id)) to close..."
  [void]$process.CloseMainWindow()
  if (-not $process.WaitForExit(30000)) {
    Write-Warning "AgentDeck (pid $($process.Id)) did not close within 30 seconds; stopping it."
    taskkill /F /T /PID $process.Id | Out-Null
    [void]$process.WaitForExit(10000)
  }
}
# A voice server orphaned by an earlier AgentDeck (it ran from the install folder) would still lock the voice file.
Get-CimInstance Win32_Process | Where-Object { $_.CommandLine -like "*$target\Voice\*" } | ForEach-Object { taskkill /F /T /PID $_.ProcessId 2>$null | Out-Null }
# (b) Back up before replacing anything. Copies only (never moves). Credentials are copied exactly as stored (DPAPI-protected), not exported or decrypted.
# Model files and large caches are skipped by folder, extension and size: models and runtime can be re-fetched, and the backup should stay small.
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$backupRoot = Join-Path $data 'backups'
# A backups folder moved to another drive is a link. Use its real place: a packaged app (Claude desktop) that runs this script cannot create folders in AppData through a link.
$link = Get-Item -LiteralPath $backupRoot -Force -ErrorAction SilentlyContinue
if ($link -and $link.LinkType) { $backupRoot = @($link.Target)[0] }
$backup = Join-Path $backupRoot $stamp
# runtimes (Ultron and Hermes Python environments) and worktrees (full git checkouts) are regenerable and large; models and runtime hold GGUF files and llama.cpp.
$skipDirs = @('backups', 'models', 'runtime', 'runtimes', 'worktrees', 'cache', 'caches', 'node_modules')
$skipExt = @('.gguf', '.safetensors', '.onnx', '.bin', '.pt', '.ckpt', '.npy', '.zip')
$skipOver = 200MB
$skipped = New-Object System.Collections.Generic.List[string]
function Copy-Backup([string]$From, [string]$To, [bool]$Filter) {
  if (-not (Test-Path -LiteralPath $From)) { return 0 }
  New-Item -ItemType Directory -Force $To | Out-Null
  $prefix = (Resolve-Path -LiteralPath $From).Path.TrimEnd('\') + '\'
  $count = 0
  $lastParent = $null
  # Skipped folders are listed once, not walked: walking backups/ and worktrees/ wrote a 23 MB SKIPPED.txt on every install.
  $files = foreach ($item in Get-ChildItem -LiteralPath $From -Force -ErrorAction SilentlyContinue) {
    if ($item.PSIsContainer -and $Filter -and $skipDirs -contains $item.Name.ToLowerInvariant()) { $skipped.Add($item.Name + '\ (folder)'); continue }
    if ($item.PSIsContainer) { Get-ChildItem -LiteralPath $item.FullName -Recurse -File -Force -ErrorAction SilentlyContinue } else { $item }
  }
  foreach ($file in $files) {
    $relative = $file.FullName.Substring($prefix.Length)
    if ($Filter) {
      # The Ollama lease can be held by a test worker even with the desktop closed. It contains no app data.
      if ($relative -eq 'ollama-inference.lock') { $skipped.Add($relative); continue }
      # SQLite rebuilds the shared-memory index. It vanishes when the last reader closes.
      if ($relative -eq 'agentdeck.db-shm') { $skipped.Add($relative); continue }
      $top = $relative.Split('\')[0]
      if (($relative.Contains('\') -and $skipDirs -contains $top.ToLowerInvariant()) -or $skipExt -contains $file.Extension.ToLowerInvariant() -or $file.Length -gt $skipOver) { $skipped.Add($relative); continue }
    }
    $destination = Join-Path $To $relative
    # Avoid PowerShell provider lookups for every file in large Hermes profiles.
    $parent = [IO.Path]::GetDirectoryName($destination)
    if ($parent -ne $lastParent) {
      [void][IO.Directory]::CreateDirectory($parent)
      $lastParent = $parent
    }
    [IO.File]::Copy($file.FullName, $destination, $true)
    $count++
  }
  return $count
}
$programCount = Copy-Backup $target (Join-Path $backup 'Program') $false
$dataCount = Copy-Backup $data (Join-Path $backup 'Data') $true
if ($programCount + $dataCount -gt 0 -or $skipped.Count -gt 0) {
  New-Item -ItemType Directory -Force $backup | Out-Null
  if ($skipped.Count -gt 0) { $skipped | Set-Content (Join-Path $backup 'SKIPPED.txt') }
  # Paths go inside single quotes in the generated script, so a quote in the path (C:\Users\O'Brien) is doubled.
  $targetQ = $target.Replace("'", "''")
  $dataQ = $data.Replace("'", "''")
  $restore = @(
    "# Restores the program and AgentDeck's data from this backup. Close AgentDeck first. Files in the backup overwrite the current ones; nothing else is deleted.",
    "if (Get-Process AgentDeck -ErrorAction SilentlyContinue) { throw 'Close AgentDeck first.' }",
    "`$here = Split-Path `$MyInvocation.MyCommand.Path -Parent",
    "if (Test-Path (Join-Path `$here 'Program')) { Copy-Item (Join-Path `$here 'Program\*') '$targetQ' -Recurse -Force }",
    "if (Test-Path (Join-Path `$here 'Data')) { Copy-Item (Join-Path `$here 'Data\*') '$dataQ' -Recurse -Force }",
    "Write-Output ('Restored from ' + `$here)")
  $restore | Set-Content -Encoding UTF8 (Join-Path $backup 'RESTORE.ps1')
  Write-Output "Backup: $backup ($programCount program file(s), $dataCount data file(s); $($skipped.Count) skipped as models/runtimes/worktrees/caches/large files, listed in SKIPPED.txt)"
} else { Write-Output 'Backup: nothing installed yet, so nothing to back up.' }

# Once a backup exists, any failure below prints how to roll back before the error surfaces.
function Show-Rollback {
  if (Test-Path -LiteralPath (Join-Path $backup 'RESTORE.ps1')) {
    Write-Output "Rollback (close AgentDeck first): & '$((Join-Path $backup 'RESTORE.ps1').Replace("'", "''"))'"
  }
}
try {
  New-Item -ItemType Directory -Force $target | Out-Null
  Copy-Item (Join-Path $root 'publish\AgentDeck.exe') $target -Force
  # The terminal page and the Hermes bridge are loose files the app loads from beside the exe.
  # Jarvis's voice-server scripts and HUD page too, and his British Kokoro voices; without voices he can't speak.
  New-Item -ItemType Directory -Force (Join-Path $target 'voices') | Out-Null
  Copy-Item (Join-Path $root 'publish\voices\bm_*.npy') (Join-Path $target 'voices') -Force
  Copy-Item (Join-Path $root 'publish\Terminal'), (Join-Path $root 'publish\Hermes'), (Join-Path $root 'publish\Ultron'), (Join-Path $root 'publish\Voice'), (Join-Path $root 'publish\Jarvis'), (Join-Path $root 'publish\SecondBrain'), (Join-Path $root 'publish\GodsEye'), (Join-Path $root 'publish\WorldMonitor'), (Join-Path $root 'publish\Blender') $target -Recurse -Force
  # Whisper.net looks for its native DLLs beside the exe, not inside the single-file bundle.
  $whisper = Join-Path $env:USERPROFILE '.nuget/packages/whisper.net.runtime/1.9.6/build/win-x64'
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

  # (d) Prove what was installed: the exe's own version must carry the commit it was built from.
  $installed = (Get-Item -LiteralPath $exe).VersionInfo.ProductVersion
  Write-Output "Installed version: $installed"
  Write-Output "Source commit:     $commit"
  if ($commit -ne 'unknown' -and $installed -notlike "*+$commit*") {
    throw "The installed exe reports '$installed', which does not carry source commit $commit. The install is NOT the build you meant; roll back with the command below."
  }
  # The installed copy too, from the installed files.
  & (Join-Path $PSScriptRoot 'Test-Assets.ps1') -Folder $target
} catch { Show-Rollback; throw }
# (e) Rollback, then keep only the newest 5 backups. Only folders named like this script's own timestamp (yyyyMMdd-HHmmss) are ever removed.
Show-Rollback
if (Test-Path -LiteralPath $backupRoot) {
  $old = @(Get-ChildItem -LiteralPath $backupRoot -Directory -Force | Where-Object { $_.Name -match '^\d{8}-\d{6}$' -and $_.Name -ne $stamp } | Sort-Object Name -Descending | Select-Object -Skip 4)
  foreach ($folder in $old) {
    Remove-Item -LiteralPath $folder.FullName -Recurse -Force
    Write-Output "Removed old backup: $($folder.FullName)"
  }
}
