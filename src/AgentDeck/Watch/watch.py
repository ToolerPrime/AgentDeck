"""Prepare private, local image sheets for the AgentDeck composer."""
import argparse
from io import BytesIO
from pathlib import Path
import re
import subprocess
import sys
import wave
import tempfile
from urllib.parse import urlsplit

import imageio_ffmpeg
from PIL import Image, ImageDraw

LIMIT = 200 * 1024 * 1024
HOSTS = ('tiktok.com', 'instagram.com', 'youtube.com', 'youtu.be', 'x.com',
         'twitter.com', 'facebook.com', 'fb.watch', 'vimeo.com')


def allowed(url):
    p = urlsplit(url)
    return (p.scheme == 'https' and not p.username and not p.password and
            p.port in (443, None) and any(p.hostname == h or
            (p.hostname or '').endswith('.' + h) for h in HOSTS))


def fetch(url, work):
    if not allowed(url):
        raise ValueError('Unsupported link')
    subprocess.run([sys.executable, '-I', '-m', 'yt_dlp', '--ignore-config',
                    '--no-plugin-dirs', '--no-playlist', '--playlist-end', '1',
                    '--max-filesize', '200M', '--socket-timeout', '12',
                    '--retries', '1', '--no-cache-dir', '--no-progress',
                    '-f', 'b[height<=1920]/b/bv', '-o', 'input.%(ext)s', '--', url],
                   cwd=work, check=True, timeout=115, stdout=subprocess.DEVNULL,
                   stderr=subprocess.DEVNULL)
    return next(work.glob('input.*'))


def media(path, *args, required=True):
    cmd = [imageio_ffmpeg.get_ffmpeg_exe(), '-nostdin', '-hide_banner',
           '-protocol_whitelist', 'file,pipe', '-format_whitelist',
           'mov,matroska,webm,avi,asf,flv,mpegts,mpeg', *args]
    i = cmd.index('-i')
    cmd.insert(i + 1, str(path))
    return subprocess.run(cmd, capture_output=True, check=required, timeout=25)


def prepare(source, folder, offline=False):
    with tempfile.TemporaryDirectory(dir=folder.parent) as temp:
        if source.lower().startswith('https://'):
            if offline:
                raise ValueError('Offline mode')
            path = fetch(source, Path(temp))
        else:
            if source.startswith(('\\\\', '//')) or '://' in source:
                raise ValueError('Use a local media file')
            path = Path(source).resolve(strict=True)
        if not path.is_file() or path.stat().st_size > LIMIT:
            raise ValueError('File missing or too large')
        probe = media(path, '-i', required=False).stderr.decode(errors='replace')
        match = re.search(r'Duration: (\d+):(\d+):([\d.]+)', probe)
        if not match or 'Video:' not in probe:
            raise ValueError('No usable video')
        h, m, s = map(float, match.groups())
        duration = h * 3600 + m * 60 + s
        if not 0 < duration <= 600:
            raise ValueError('Clip must be under 10 minutes')
        # Never discard a shot just because its luminance hash matches another.
        times = sorted({round(i * min(3, duration) / 6, 3) for i in range(6)} |
                       {round(3 + i * (duration - 3) / 12, 3) for i in range(12)
                        if duration > 3} | {round(max(0, duration - .12), 3)})
        frames = []
        for t in times:
            data = media(path, '-ss', str(t), '-i', '-frames:v', '1', '-vf',
                         'scale=600:700:force_original_aspect_ratio=decrease',
                         '-f', 'image2pipe', '-c:v', 'mjpeg', '-').stdout
            if data:
                frames.append((t, Image.open(BytesIO(data)).convert('RGB')))
        if not frames:
            raise ValueError('No frames decoded')
        folder.mkdir(parents=True, exist_ok=True)
        for n in range(0, len(frames), 6):
            batch = frames[n:n+6]
            w, h = batch[0][1].size
            sheet = Image.new('RGB', (3*w, ((len(batch)+2)//3)*(h+40)))
            draw = ImageDraw.Draw(sheet)
            for j, (t, image) in enumerate(batch):
                x, y = j%3*w, j//3*(h+40)
                sheet.paste(image, (x, y+40))
                draw.text((x+6, y+4), f'{t:.2f}s', fill='white', font_size=26)
            sheet.save(folder / f'sheet-{n//6}.jpg', quality=91)
        if 'Audio:' in probe:
            audio = media(path, '-i', '-vn', '-t', '350', '-ac', '1', '-ar',
                          '16000', '-f', 's16le', '-', required=False)
            if not audio.returncode and audio.stdout:
                with wave.open(str(folder / 'speech.wav'), 'wb') as wav:
                    wav.setparams((1, 2, 16000, 0, 'NONE', 'not compressed'))
                    wav.writeframes(audio.stdout)


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('source')
    parser.add_argument('folder', type=Path)
    parser.add_argument('--offline', action='store_true')
    args = parser.parse_args()
    prepare(args.source, args.folder, args.offline)
