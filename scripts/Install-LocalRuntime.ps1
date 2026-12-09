# Installs the official Windows x64 runtime shared by the desktop and MCP clients.
$ErrorActionPreference = 'Stop'
$tag = 'b13097'
$archive = "llama-$tag-bin-win-vulkan-x64.zip"
$hash = 'eefb0e6c7ebb5af521d68ea5733dba62e89f30c503e2fd0a4d8706b015653de4'
$runtime = Join-Path $env:LOCALAPPDATA 'AgentDeck/runtime'
$target = Join-Path $runtime "llama.cpp-$tag"
if (Test-Path -LiteralPath (Join-Path $target 'llama-server.exe') -PathType Leaf) { return }

$cache = Join-Path (Split-Path $PSScriptRoot -Parent) 'artifacts/llama.cpp'
New-Item -ItemType Directory -Force -Path $cache, $runtime | Out-Null
$zip = Join-Path $cache $archive
if (-not (Test-Path -LiteralPath $zip)) {
    Invoke-WebRequest "https://github.com/ggml-org/llama.cpp/releases/download/$tag/$archive" -OutFile $zip
}
if ((Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash -ne $hash) {
    throw "llama.cpp checksum verification failed for $zip."
}
$staging = Join-Path $runtime "llama.cpp-$tag-$([Guid]::NewGuid().ToString('N'))"
Expand-Archive -LiteralPath $zip -DestinationPath $staging
if (-not (Test-Path -LiteralPath (Join-Path $staging 'llama-server.exe') -PathType Leaf)) {
    throw 'The llama.cpp archive did not include llama-server.exe.'
}
[IO.Directory]::Move($staging, $target)
Write-Output "Installed portable llama.cpp $tag."
