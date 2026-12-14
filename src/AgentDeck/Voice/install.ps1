# Installs one of Jarvis's large voice engines into $Destination (its own Python, pinned source, weights).
# Engines: fish-s1-mini, fish-s2-pro (Fish Speech), higgs-v2 (Higgs Audio v2). Gpu: nvidia, amd (RX 7000/9000, AMD's Windows PyTorch), cpu, or auto (default).
# Weights are licensed by their makers for non-commercial use; HF_TOKEN in the environment is only needed for gated ones (S1-mini).
param(
    [Parameter(Mandatory=$true)][string]$Destination,
    [Parameter(Mandatory=$true)][ValidateSet('fish-s1-mini','fish-s2-pro','higgs-v2','pocket-jarvis')][string]$Engine,
    [ValidateSet('auto','nvidia','amd','cpu')][string]$Gpu = 'auto'
)
$ErrorActionPreference = 'Stop'
if ($Gpu -eq 'auto') {
    $cards = (Get-CimInstance Win32_VideoController).Name -join ' '
    $Gpu = if ($cards -match 'NVIDIA') { 'nvidia' } elseif ($cards -match 'Radeon (RX [79]\d{3}|AI PRO)') { 'amd' } else { 'cpu' }
    Write-Output "Graphics: $cards -> $Gpu"
}
$root = [IO.Path]::GetFullPath($Destination)
$family = if ($Engine -like 'fish-*') { 'fish' } elseif ($Engine -eq 'pocket-jarvis') { 'pocket' } else { 'higgs' }
$pins = @{
    'fish-s1-mini' = @{ Repo = 'https://github.com/fishaudio/fish-speech.git'; Revision = 'd3df50503b36314a964f66cac1af1e19e95bcfa3' }  # last release line that runs OpenAudio S1
    'fish-s2-pro'  = @{ Repo = 'https://github.com/fishaudio/fish-speech.git'; Revision = '1ff3c3ed2f80d3106a83909dd25b83129c3d816f' }  # v3.0.0-beta
    'higgs-v2'     = @{ Repo = 'https://github.com/boson-ai/higgs-audio.git';  Revision = '05a145bb490501b534563bf51bf2f7aa2326b271' }
}
$weights = @{
    'fish-s1-mini' = @('fishaudio/s1-mini')
    'fish-s2-pro'  = @('fishaudio/s2-pro')
    'higgs-v2'     = @('bosonai/higgs-audio-v2-generation-3B-base', 'bosonai/higgs-audio-v2-tokenizer')
}
$source = Join-Path $root "$Engine-source"
$venv = Join-Path $root "$Engine-python"
$python = Join-Path $venv 'Scripts\python.exe'
if (!(Get-Command git -ErrorAction SilentlyContinue) -or !(Get-Command uv -ErrorAction SilentlyContinue)) { throw 'Install Git and uv first, then retry. See git-scm.com and docs.astral.sh/uv.' }

# 1. Pinned source (none for pocket: it is a pip package with its own public weights).
$pin = $pins[$Engine]
if ($family -eq 'pocket') { Write-Output 'Pocket needs no source download.' }
elseif (!(Test-Path -LiteralPath $source)) {
    Write-Output "Downloading $Engine source…"
    git init -q $source
    git -C $source remote add origin $pin.Repo
    git -C $source fetch -q --depth 1 origin $pin.Revision
    if ($LASTEXITCODE) { throw "Pinned $Engine source download failed." }
    git -C $source checkout -q --detach $pin.Revision
} elseif ((git -C $source rev-parse HEAD) -ne $pin.Revision) { throw "$source has a different revision. Remove it or choose another folder." }

# 2. Python 3.12 with the right PyTorch for this graphics card.
if (!(Test-Path -LiteralPath $python)) {
    Write-Output 'Creating Python 3.12…'
    uv venv -q --python 3.12 $venv
    if ($LASTEXITCODE) { throw 'Python 3.12 could not be created by uv.' }
}
$env:VIRTUAL_ENV = $venv
$overrides = Join-Path $root "$Engine-overrides.txt"
switch ($Gpu) {
    'amd' {
        # AMD's official Windows PyTorch (ROCm 7.2.1) for Radeon RX 7000/9000. Python 3.12 only.
        $amd = 'https://repo.radeon.com/rocm/windows/rocm-rel-7.2.1'
        Write-Output 'Installing AMD ROCm PyTorch (about 3 GB)…'
        uv pip install -q "$amd/rocm_sdk_core-7.2.1-py3-none-win_amd64.whl" "$amd/rocm_sdk_devel-7.2.1-py3-none-win_amd64.whl" "$amd/rocm_sdk_libraries_custom-7.2.1-py3-none-win_amd64.whl" "$amd/rocm-7.2.1.tar.gz"
        if ($LASTEXITCODE) { throw 'AMD ROCm runtime install failed.' }
        $torch = "torch @ $amd/torch-2.9.1%2Brocm7.2.1-cp312-cp312-win_amd64.whl"
        $audio = "torchaudio @ $amd/torchaudio-2.9.1%2Brocm7.2.1-cp312-cp312-win_amd64.whl"
        $vision = "torchvision @ $amd/torchvision-0.24.1%2Brocm7.2.1-cp312-cp312-win_amd64.whl"
        Set-Content -LiteralPath $overrides -Value @($torch, $audio, $vision) -Encoding ascii
        $index = @()
    }
    'nvidia' { Set-Content -LiteralPath $overrides -Value @('torch==2.8.0', 'torchaudio==2.8.0', 'torchvision==0.23.0') -Encoding ascii; $index = @('--extra-index-url', 'https://download.pytorch.org/whl/cu128', '--index-strategy', 'unsafe-best-match') }
    'cpu'    { Set-Content -LiteralPath $overrides -Value @('torch==2.8.0', 'torchaudio==2.8.0', 'torchvision==0.23.0') -Encoding ascii; $index = @('--extra-index-url', 'https://download.pytorch.org/whl/cpu', '--index-strategy', 'unsafe-best-match') }
}

# 3. The engine and its packages (PyTorch held to the build above).
Write-Output "Installing $family packages…"
if ($family -eq 'fish') { uv pip install -q --override $overrides @index -e $source huggingface_hub }
elseif ($family -eq 'pocket') { uv pip install -q --override $overrides @index pocket-tts==4.0.1 soundfile numpy huggingface_hub }
else { uv pip install -q --override $overrides @index -r (Join-Path $source 'requirements.txt') -e $source huggingface_hub pyyaml }
if ($LASTEXITCODE) { throw "$family package install failed." }
& $python -c "import torch; print('PyTorch', torch.__version__, 'GPU:', torch.cuda.get_device_name(0) if torch.cuda.is_available() else 'none (CPU)')"
if ($LASTEXITCODE) { throw 'PyTorch does not load in the new Python.' }

# 4. Weights.
foreach ($repo in $weights[$Engine]) {
    $target = Join-Path $root ('checkpoints\' + $repo.Split('/')[1])
    Write-Output "Downloading $repo…"
    & $python -c "import sys; from huggingface_hub import snapshot_download; snapshot_download(sys.argv[1], local_dir=sys.argv[2])" $repo $target
    if ($LASTEXITCODE) { throw "Download of $repo failed. Gated models need their license accepted on huggingface.co and an HF_TOKEN saved under Settings, API keys." }
}
if ($family -eq 'pocket') {
    Write-Output 'Downloading Pocket public weights (about 220 MB the first time)…'
    $env:HF_HOME = Join-Path $root 'checkpoints\hf'  # AgentDeck points the offline server at this same folder
    & $python (Join-Path $PSScriptRoot 'pocket_warmup.py')
    if ($LASTEXITCODE) { throw 'Pocket public weights download failed.' }
}
Set-Content -LiteralPath (Join-Path $root "$Engine.ready") -Value $Gpu -Encoding ascii  # AgentDeck starts the server only once this exists
Write-Output "Installed $Engine ($Gpu)."
