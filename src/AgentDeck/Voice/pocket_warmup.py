"""Download Pocket's public weights once, at install, so the running server works offline.

Loads the model with the same public-weights config pocket_server.py builds, which fetches the public
weights into the Hugging Face cache. The server then reads that cache with HF_HUB_OFFLINE=1.
Run with the voice runtime's Python from the Voice folder:  python pocket_warmup.py
"""
import os
import sys
from pathlib import Path

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from pocket_server import build_public_config  # noqa: E402

from pocket_tts import TTSModel  # noqa: E402

config = build_public_config(Path("."), Path("."))  # no bundled weights here: resolves the public path
TTSModel.load_model(config=str(config))
print("Pocket weights ready.")
