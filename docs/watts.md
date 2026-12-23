# Watts

Watts is the one assistant: one button, one voice, one settings page. Jarvis (voice and dashboard) and Ultron (the engine with the tools) are what he is made of. Saved settings, chat ids and code keep those names, and both still work as names to call him by. Someone who only talked to Ultron before keeps talking, to Watts.

## On screen

`WattsCompanion` is a window with nothing in it but the character. Windows blends it by pixel: what is behind shows around his outline, and clicks on the clear parts go to the program below. He is not in the taskbar or Alt+Tab and never takes the focus.

- Watts button: shows a star on standby, sound bars while he listens and dots while he thinks or works (`watts-idle.png`, `watts-listening.png`, `watts-thinking.png`, picked by `Watts.Orb`). The dots also show while he is muted. Click: brings him up. It does not open the microphone. Shift+click opens the dashboard.
- Click: talk. Click while he speaks: stop him.
- Double-click: dashboard.
- Drag: move. He sticks to screen edges. Each monitor remembers its place.
- Mouse wheel: size, 96 to 480 high, 180 to start with.
- Right-click: talk, stop, microphone, dashboard, compact orb, keep on screen, always on top, speech bubbles, reset size and place, bare "Watts", voice pack, open chat, settings, hide.
- Drop files on him: they are attached to the message box. Nothing is opened, run or sent.

Called up with the button, he stays until hidden. Woken by voice, he leaves when the turn is over. "Keep on screen" keeps him always, also after a restart. He goes away while a game, full screen app or presentation is up, and comes back after it. Hidden, he runs no animation timer.

The animations are in `Jarvis/Watts/clips.js`, read by the window (`WattsClips`, `WattsFilm`) and by the dashboard page (`player.js`). With "Animation effects" off in Windows he holds one picture per state.

## Dashboard

`JarvisPanel` shows `Jarvis/hud.html` (WebView2): readings, weather, markets, news, globe, command ring. It opens full screen; F11 or Esc makes it a small panel. The browser only runs while it is open. He steps aside meanwhile, so there is one Watts, one voice and one microphone.

## If his pictures are missing

He shows as a still face and says that installing again brings them back. The reason is in `errors.log`. There is no other look to fall back to.

The single-file packer takes a PNG over about 730 KB for a program file and hides it inside the exe. So every loose file in `AgentDeck.csproj` has `ExcludeFromSingleFile="true"`. The publish fails if one is missing, and `scripts/Test-Assets.ps1` compares the files with the source and has the built program draw every frame (`AgentDeck.exe --watts-check <report>`). `install.ps1` runs it before touching the installed copy and again on the installed files.

## Waking

"Hey Watts", "OK Watts", "Jarvis", "Hey Jarvis" and "Ultron". Bare "Watts" is off by default.

Windows' recognizer cannot tell "Watts" from "what's". A request that Whisper then reads as "hey, what's ..." is dropped. With bare "Watts" on, speech starting with "what's" is dropped too, after he has briefly appeared.

## Voice

The voice is picked in Settings, Watts. If it cannot speak, the backup voice and engine on the same page are used.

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
