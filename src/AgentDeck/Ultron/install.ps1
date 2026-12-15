param([Parameter(Mandatory=$true)][string]$Destination)
# Installs only what Ultron's assistant core needs: the pinned source (never built or executed as a package) and the pinned
# Python libraries in requirements.txt. No Rust, npm, models, services or upstream install scripts.
$ErrorActionPreference='Stop'
$revision='f40261a0b023b43c7fd39e9307f86046c9c84319'
$root=[IO.Path]::GetFullPath($Destination)
$source=Join-Path $root 'source'
$venv=Join-Path $root 'python'
if (!(Get-Command git -ErrorAction SilentlyContinue) -or !(Get-Command uv -ErrorAction SilentlyContinue)) { throw 'Install Git and uv first, then retry. See git-scm.com and docs.astral.sh/uv.' }
$head = if (Test-Path -LiteralPath (Join-Path $source '.git')) { git -C $source rev-parse --verify --quiet HEAD } else { $null }
if (!$head) {
    # Missing, or an earlier download stopped half way: both continue here.
    git init --quiet $source
    if ($LASTEXITCODE) { throw 'Ultron source download failed.' }
    if (!(git -C $source remote)) { git -C $source remote add origin https://github.com/codeWithNitish01/OpenUltron.git }
    git -C $source fetch --quiet --depth 1 origin $revision
    if ($LASTEXITCODE) { throw 'Pinned Ultron source download failed. Check the internet connection and retry.' }
    git -C $source -c advice.detachedHead=false checkout --quiet --detach $revision
    if ($LASTEXITCODE) { throw 'Pinned Ultron revision was not available.' }
} elseif ($head -ne $revision -or (git -C $source status --porcelain)) { throw 'The existing Ultron source has a different revision or local edits. Move that folder away, then retry.' }
$python=Join-Path $venv 'Scripts\python.exe'
if (!(Test-Path -LiteralPath $python)) {
    uv venv --quiet --python 3.12 $venv
    if ($LASTEXITCODE) { throw 'Python 3.12 could not be prepared by uv.' }
}
uv pip install --quiet --python $python --only-binary :all: -r (Join-Path $PSScriptRoot 'requirements.txt')
if ($LASTEXITCODE) { throw 'Ultron library installation failed.' }
Write-Output 'Ultron runtime installed.'
