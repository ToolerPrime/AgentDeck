# Proves that a published or installed AgentDeck has Watts's pictures and can draw them. Throws if not.
# A build that compiles is not enough: big PNGs once ended up hidden inside the exe, and the app started without them.
param([Parameter(Mandatory)][string]$Folder, [string]$Repo = (Split-Path $PSScriptRoot -Parent))
$ErrorActionPreference = 'Stop'
$source = Join-Path $Repo 'src\AgentDeck\Jarvis'
$files = @(Get-ChildItem -LiteralPath $source -Recurse -File)
foreach ($needed in 'watts.png', 'watts-idle.png', 'watts-listening.png', 'watts-thinking.png', 'clips.js', 'player.js') {
  if ($files.Name -notcontains $needed) { throw "$needed is missing from the source in $source." }
}
# Same bytes as the source, so a stale or cut-off copy is caught too.
foreach ($file in $files) {
  $relative = 'Jarvis' + $file.FullName.Substring($source.Length)
  $copy = Join-Path $Folder $relative
  if (-not (Test-Path -LiteralPath $copy)) { throw "$relative is missing from $Folder." }
  if ((Get-FileHash -LiteralPath $copy).Hash -ne (Get-FileHash -LiteralPath $file.FullName).Hash) { throw "$relative in $Folder is not the same as in the source." }
}
# The program itself decodes every picture and draws every frame, from its own folder.
$report = Join-Path ([IO.Path]::GetTempPath()) ('agentdeck-watts-' + [Guid]::NewGuid().ToString('N') + '.txt')
try {
  $run = Start-Process -FilePath (Join-Path $Folder 'AgentDeck.exe') -ArgumentList '--watts-check', ('"' + $report + '"') -PassThru
  $null = $run.Handle # keeps the exit code readable after it ends
  if (-not $run.WaitForExit(60000)) { $run.Kill(); throw "The picture check of $Folder did not finish in a minute." }
  $said = if (Test-Path -LiteralPath $report) { (Get-Content -LiteralPath $report -Raw).Trim() } else { 'no report' }
  if ($run.ExitCode -ne 0 -or $said -notlike 'OK:*') { throw "Watts cannot be drawn from ${Folder}: $said" }
  Write-Output "Watts checked in ${Folder}: $($files.Count) files match the source. $said"
} finally { Remove-Item -LiteralPath $report -Force -ErrorAction SilentlyContinue }
