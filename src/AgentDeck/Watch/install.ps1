$ErrorActionPreference = 'Stop'
$venv = Join-Path $env:LOCALAPPDATA 'AgentDeck\WatchEnv'
py -3.12 -m venv $venv
if ($LASTEXITCODE) { throw 'Python 3.12 with py launcher required.' }
& "$venv\Scripts\python.exe" -I -m pip install --only-binary=:all: 'yt-dlp==2026.12.12' 'imageio-ffmpeg==0.6.0' 'Pillow==12.2.0'
if ($LASTEXITCODE) { throw 'Video dependencies failed to install.' }
