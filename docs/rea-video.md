# Video production with REA Video

Attach a short local video to Victoria or a Video production agent and ask "Break down the pacing of this reference and plan an original Compr reel." Other sessions can explicitly ask for REA Video. Ask for a transcript too if dialogue matters. Plan mode skips analysis.

The app needs [REA Video](https://github.com/JuneYaooo/rea-video), ffmpeg and ffprobe on PATH. The portable skill alone does not install the executables. Tested with REA Video 0.1.0 from revision a124acd4a02b3a9b72b9e7dedca5d1bfcda2a7b8. No API key is needed for the local pass.

The first attached video is sampled at 24 fps for up to 90 seconds. REA estimates cuts and camera motion. Treat production methods as guesses. One analysis runs at a time with a five-minute timeout. The tool accepts no file paths, URLs or model-supplied switches. AgentDeck passes up to 20 compact rows and the report path to the selected chat model. Select Going Dark for local-only chat.

The preview, extracted frames and report remain in %LOCALAPPDATA%\AgentDeck\media\rea-video under a separate folder per analysis. Remove the corresponding folder when the report is no longer needed. Keep the original clip separately.

Run the smoke suite with --rea-video. Set AD_REA_FIXTURE to the absolute path of docs/cases/videos/dual_role.mp4 from upstream revision 951275620a906f2aa16bd071af1c50aecc89be0d to exercise the real local command. The optional AD_NEMOTRON_SMOKE=1 check requires idle Ollama with nemotron-3-nano:4b installed and enough VRAM for an 8K context.
