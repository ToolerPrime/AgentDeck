# Watts

Watts is what people see and hear Jarvis as. Saved settings, chat ids and code still say "Jarvis". Ultron keeps his own name, look and persona.

## On screen

The HUD (`Jarvis/hud.html`) plays the sprite in `Jarvis/Watts`. If the art cannot load, it shows the old WebGL core.

- Click: talk. Click while he speaks: stop him.
- Drag: move. He sticks to screen edges and each monitor remembers its place.
- Double-click: full screen.
- Right-click: Talk, Stop, microphone sleep, compact orb, keep on screen, bare "Watts", voice pack, open chat, settings, hide.
- Drop files on him: they are attached to the message box. Nothing is opened, run or sent.

He closes between turns, as before, unless "Keep on screen" is ticked. He hides while a game, full screen app or presentation is up.

## Waking

"Hey Watts", "OK Watts", "Jarvis" and "Hey Jarvis". Bare "Watts" is off by default.

Windows' recognizer cannot tell "Watts" from "what's". A request that Whisper then reads as "hey, what's ..." is dropped. With bare "Watts" on, speech starting with "what's" is dropped too, after the HUD has briefly appeared.

## Voice

Watts speaks with Ultron's voice and tone (Settings, Ultron). If that voice cannot speak, Jarvis's own voice and engine are used.

## Voice pack

Right-click Watts, "Voice pack folder". The folder holds `manifest.json` and your `.wav` files. Nothing is bundled.

```json
{
  "version": 1,
  "locale": "en-US",
  "cues": [
    { "id": "wake", "path": "wake.wav", "transcript": "Yeah, I'm here.",
      "variants": [ { "path": "wake2.wav", "transcript": "Go ahead." } ] }
  ]
}
```

Cue ids: `wake`, `resume`, `working`, `approval`, `clarify`, `done`, `blocked`, `sleep`. Paths are relative and stay inside the folder (no links out of it), `.wav` only, 5 MB at most. A bad line is spoken in the normal voice. The others still play.

## Events

`MainWindow.WattsEvent(kind, taskId, detail)` drives the animation from any thread. Kinds: `listening`, `thinking`, `working`, `speaking-start`, `speaking-stop`, `approval-open`, `approval-close`, `error`, `done-verified`, `done-unverified`, `idea`, `sleep`, `wake`, `cancel`, `ack`. For approvals, `detail` is the approval id. The rules are in `WattsState.cs`: approvals and errors stay until resolved, success needs a verified finish.

## Tests

```powershell
dotnet run --project tests/AgentDeck.Smoke -- --watts
node tests/watts/hud_test.cjs
```
