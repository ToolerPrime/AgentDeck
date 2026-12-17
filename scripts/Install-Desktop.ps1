[CmdletBinding()]
param([switch]$Launch, [switch]$FrameworkDependent)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$mode = if ($FrameworkDependent) { 'false' } else { 'true' }
$flavor = if ($FrameworkDependent) { 'framework-dependent' } else { 'self-contained' }
$project = Join-Path $repo 'src/AgentDeck/AgentDeck.csproj'
$version = dotnet msbuild $project -nologo -getProperty:Version
if ($LASTEXITCODE -ne 0 -or $version -notmatch '^\d+\.\d+\.\d+([-.][\w.-]+)?$') {
    throw 'Unable to read the AgentDeck project version.'
}
$install = Join-Path $repo "artifacts/desktop/$version-$flavor"

dotnet publish $project -c Release -r win-x64 --self-contained $mode -o $install
if ($LASTEXITCODE -ne 0) { throw "AgentDeck publish failed with exit code $LASTEXITCODE." }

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
