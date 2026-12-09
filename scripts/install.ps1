# Publishes AgentDeck as one exe, installs it for this user, and adds Start menu and desktop shortcuts.
# Data stays in %LOCALAPPDATA%\AgentDeck. Run again to update.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$target = Join-Path $env:LOCALAPPDATA 'Programs\AgentDeck'
dotnet publish (Join-Path $root 'src\AgentDeck') -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o (Join-Path $root 'publish')
if ($LASTEXITCODE -ne 0) { throw 'AgentDeck publish failed.' }
& (Join-Path $PSScriptRoot 'Install-LocalRuntime.ps1')
Get-Process AgentDeck -ErrorAction SilentlyContinue | ForEach-Object { $_.Kill(); $_.WaitForExit(10000) }
New-Item -ItemType Directory -Force $target | Out-Null
Copy-Item (Join-Path $root 'publish\AgentDeck.exe') $target -Force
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
Write-Output "Installed $exe"
