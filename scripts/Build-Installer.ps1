# Builds artifacts\installer\AgentDeck-Setup.exe from this checkout.
# Needs the .NET 8 SDK and Inno Setup 6 (winget install JRSoftware.InnoSetup).
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$publish = Join-Path $root 'publish'
Remove-Item $publish -Recurse -Force -ErrorAction SilentlyContinue
dotnet publish (Join-Path $root 'src\AgentDeck') -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o $publish
if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
& (Join-Path $PSScriptRoot 'Test-Assets.ps1') -Folder $publish
# Whisper.net looks for its native DLLs beside the exe, not inside the single-file bundle.
$whisper = Join-Path $env:USERPROFILE '.nuget/packages/whisper.net.runtime/1.9.6/build/win-x64'
New-Item -ItemType Directory -Force (Join-Path $publish 'runtimes\win-x64') | Out-Null
Copy-Item (Join-Path $whisper '*.dll') (Join-Path $publish 'runtimes\win-x64') -Force
$version = (Get-Item (Join-Path $publish 'AgentDeck.exe')).VersionInfo.ProductVersion -replace '\+.*$', ''
$iscc = @("$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe", "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { throw 'Inno Setup 6 not found.' }
$commit = git -C $root rev-parse HEAD
if ($LASTEXITCODE -ne 0) { throw 'Cannot identify the installer source commit.' }
& $iscc "/DAppVersion=$version" "/DAppCommit=$commit" (Join-Path $root 'installer\AgentDeck.iss')
if ($LASTEXITCODE -ne 0) { throw 'Installer build failed.' }
Get-Item (Join-Path $root 'artifacts\installer\AgentDeck-Setup.exe')
