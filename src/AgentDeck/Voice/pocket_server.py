"""Kyutai Pocket TTS behind the same small API AgentDeck uses for Fish Speech and Higgs.

GET  /v1/health      -> {"status": "ok"}
POST /v1/tts  (JSON) -> audio/wav (24 kHz 16-bit mono). {"text": "...", "voice": "jarvis"}

The voice is a saved Pocket clone, <voice>_voice.safetensors in the --voices folder (jarvis is the
default and the fallback). `references` in the request are ignored: Pocket speaks its saved voice, it
does not clone from a reference clip the way Fish/Higgs do. Loads the model once at start. Run with the
voice runtime's Python:

    python pocket_server.py --checkpoints <dir> --voices <dir> --listen 127.0.0.1:7861

--checkpoints may hold bundled public Pocket weights (model.safetensors + tokenizer.json); when present
they are used, otherwise Pocket loads the public weights it names itself (install downloads them once).
"""
import argparse
import io
import json
import re
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

import numpy as np
import soundfile as sf


def build_public_config(checkpoints: Path, work: Path) -> Path:
    """Pocket's english.yaml names the gated voice-cloning weights first. Rewrite it to the public
    weights only: the copies bundled in --checkpoints when present, otherwise the public path it
    already names. Shared with pocket_warmup.py so install and runtime resolve weights identically."""
    from pocket_tts.models import tts_model as pocket_module

    source = (Path(pocket_module.CONFIGS_DIR) / "english.yaml").read_text(encoding="utf-8")
    public = re.search(r"^weights_path_without_voice_cloning:\s*(\S+)\s*$", source, re.M)
    if not public:
        raise RuntimeError("This Pocket TTS version does not name separate public weights.")
    weights = public.group(1)
    bundled_model = checkpoints / "model.safetensors"
    bundled_tok = checkpoints / "tokenizer.json"
    if bundled_model.is_file() and bundled_tok.is_file():
        def local(path: Path) -> str:
            return "'" + path.resolve().as_posix().replace("'", "''") + "'"
        weights = local(bundled_model)
        source = re.sub(r"^(\s*tokenizer_path:\s*).*$", lambda m: m.group(1) + local(bundled_tok),
                        source, count=1, flags=re.M)
    config = re.sub(r"^weights_path_without_voice_cloning:.*\n", "", source, flags=re.M)
    config = re.sub(r"^weights_path:.*$", lambda _m: f"weights_path: {weights}", config, count=1, flags=re.M)
    out = work / "pocket_public_weights.yaml"
    out.write_text(config, encoding="utf-8")
    return out


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--checkpoints", required=True)
    parser.add_argument("--voices", required=True)
    parser.add_argument("--listen", default="127.0.0.1:7861")
    args = parser.parse_args()
    checkpoints = Path(args.checkpoints)
    voices = Path(args.voices)
    checkpoints.mkdir(parents=True, exist_ok=True)

    from pocket_tts import TTSModel

    model = TTSModel.load_model(config=str(build_public_config(checkpoints, checkpoints)))
    sample_rate = int(model.sample_rate)
    lock = threading.Lock()  # one model, one sentence at a time
    states: dict[str, object] = {}

    def state_for(voice: str | None):
        name = re.sub(r"[^a-z0-9_-]", "", str(voice or "jarvis").lower())[:32] or "jarvis"
        path = voices / f"{name}_voice.safetensors"
        if name != "jarvis" and not path.is_file():
            name, path = "jarvis", voices / "jarvis_voice.safetensors"  # a missing persona speaks as Jarvis
        if name not in states:
            if not path.is_file():
                raise RuntimeError(f"Voice file missing: {path}")
            states[name] = model.get_state_for_audio_prompt(str(path))
        return states[name]

    def speak(text: str, voice: str | None) -> bytes:
        state = state_for(voice)
        done = threading.Event()  # never set here; the stream runs to completion
        with lock:
            pieces = [chunk.detach().cpu().numpy().astype(np.float32).reshape(-1)
                      for chunk in model.generate_audio_stream(state, text, stop=done)]
        audio = np.concatenate(pieces) if pieces else np.zeros(1, dtype=np.float32)
        buffer = io.BytesIO()
        sf.write(buffer, audio, sample_rate, format="WAV", subtype="PCM_16")
        return buffer.getvalue()

    state_for("jarvis")  # warm up so the first request is fast; a missing file fails fast here

    class Handler(BaseHTTPRequestHandler):
        def _send(self, code, body, kind):
            self.send_response(code)
            self.send_header("Content-Type", kind)
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)

        def do_GET(self):
            if self.path == "/v1/health":
                self._send(200, b'{"status":"ok"}', "application/json")
            else:
                self._send(404, b"{}", "application/json")

        def do_POST(self):
            if self.path != "/v1/tts":
                return self._send(404, b"{}", "application/json")
            try:
                request = json.loads(self.rfile.read(int(self.headers.get("Content-Length", "0"))) or b"{}")
                text = str(request.get("text", "")).strip()
                if not text or len(text) > 4000:
                    return self._send(400, b'{"error":"text must be 1 to 4000 characters"}', "application/json")
                self._send(200, speak(text, request.get("voice")), "audio/wav")
            except Exception as ex:  # report, keep serving
                self._send(500, json.dumps({"error": str(ex)}).encode(), "application/json")

        def log_message(self, *_):
            pass

    host, _, port = args.listen.rpartition(":")
    ThreadingHTTPServer((host or "127.0.0.1", int(port)), Handler).serve_forever()


if __name__ == "__main__":
    main()
