import tempfile
import unittest
from pathlib import Path
import subprocess
import wave
from unittest.mock import patch
from PIL import Image
import watch


class TestWatch(unittest.TestCase):
    def test_link_scope(self):
        for url in ('https://vm.tiktok.com/x', 'https://www.instagram.com/reel/a/', 'https://youtu.be/x'):
            self.assertTrue(watch.allowed(url))
        for url in ('https://instagram.com.example.org', 'http://tiktok.com', 'https://x.com@localhost'):
            self.assertFalse(watch.allowed(url))

    def test_offline(self):
        with patch('watch.fetch') as fetch, self.assertRaises(ValueError):
            watch.prepare('https://vm.tiktok.com/x', Path('unused'), True)
        fetch.assert_not_called()

    def test_media(self):
        for sound in (False, True):
            with tempfile.TemporaryDirectory() as root:
                video = Path(root) / 'two shots.mp4'
                target = Path(root) / 'out'
                subprocess.run([watch.imageio_ffmpeg.get_ffmpeg_exe(), '-loglevel', 'error',
                    '-f', 'lavfi', '-i', 'color=red:s=240x400:d=1',
                    '-f', 'lavfi', '-i', 'color=blue:s=240x400:d=4',
                    *(['-f', 'lavfi', '-i', 'sine=duration=5'] if sound else []),
                    '-filter_complex', '[0:v][1:v]concat=n=2:v=1:a=0[v]', '-map', '[v]',
                    *(['-map', '2:a'] if sound else []), str(video)], check=True)
                watch.prepare(str(video), target, True)
                with Image.open(target / 'sheet-0.jpg') as im:
                    self.assertGreater(im.getpixel((40, 90))[0], 220)
                    self.assertGreater(im.getpixel((40, im.height//2 + 90))[2], 220)
                self.assertEqual(len(list(target.glob('*.jpg'))), 4)
                audio = target / 'speech.wav'
                self.assertEqual(audio.exists(), sound)
                if sound:
                    with wave.open(str(audio)) as wav:
                        self.assertEqual(wav.getframerate(), 16000)
                        self.assertAlmostEqual(wav.getnframes()/16000, 5, delta=.1)


if __name__ == '__main__':
    unittest.main()
