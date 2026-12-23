[CmdletBinding()]
param([switch]$Launch, [switch]$FrameworkDependent, [switch]$AllowDirty)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$mode = if ($FrameworkDependent) { 'false' } else { 'true' }
$flavor = if ($FrameworkDependent) { 'framework-dependent' } else { 'self-contained' }
$project = Join-Path $repo 'src/AgentDeck/AgentDeck.csproj'
# Publishes beside the repo and only repoints a shortcut (nothing installed is overwritten), but it still records which commit it came from.
# Native stderr under 'Stop' is a terminating error in Windows PowerShell 5.1, so git runs with 'Continue' and the exit code is read.
$previousPreference = $ErrorActionPreference
$ErrorActionPreference = 'Continue'
try {
    $commit = (git -C $repo rev-parse HEAD 2>$null)
    if ($LASTEXITCODE -ne 0) { $commit = 'unknown'; $changes = @() } else { $changes = @(git -C $repo status --porcelain 2>$null) }
} finally { $ErrorActionPreference = $previousPreference }
if ($commit -ne 'unknown' -and $changes.Count -gt 0 -and -not $AllowDirty) {
    throw 'The working tree has uncommitted changes, so this build could not be traced to a commit. Commit them or pass -AllowDirty.'
}
Write-Output "Source commit: $commit"
$version = dotnet msbuild $project -nologo -getProperty:Version
if ($LASTEXITCODE -ne 0 -or $version -notmatch '^\d+\.\d+\.\d+([-.][\w.-]+)?$') {
    throw 'Unable to read the AgentDeck project version.'
}
$install = Join-Path $repo "artifacts/desktop/$version-$flavor"

dotnet publish $project -c Release -r win-x64 --self-contained $mode -o $install
if ($LASTEXITCODE -ne 0) { throw "AgentDeck publish failed with exit code $LASTEXITCODE." }
& (Join-Path $PSScriptRoot 'Test-Assets.ps1') -Folder $install

& (Join-Path $PSScriptRoot 'Install-LocalRuntime.ps1')

$desktop = [Environment]::GetFolderPath('Desktop')
$shortcutPath = Join-Path $desktop 'AgentDeck.lnk'
$shell = New-Object -ComObject WScript.Shell
$shortcut = $shell.CreateShortcut($shortcutPath)
$shortcut.TargetPath = Join-Path $install 'AgentDeck.exe'
$shortcut.WorkingDirectory = $install
$shortcut.Description = 'AgentDeck desktop workspace'
$shortcut.Save()
Write-Output "Installed $flavor x64 build: $($shortcut.TargetPath)"
Write-Output "Desktop shortcut: $shortcutPath"
if ($Launch) { Start-Process -FilePath $shortcutPath }
