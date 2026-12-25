# Watch a short video

From a clean Windows checkout with Python 3.12 (py launcher) and the .NET 8 SDK, close AgentDeck and run `.\scripts\install.ps1 -WithWatch -SkipEngines`. For an existing build with Watch, run the included Watch/install.ps1 once. This installs yt-dlp, Pillow and imageio-ffmpeg into a per-user virtual environment. No API key required.

In an empty composer, type `/watch` and a public HTTPS TikTok, Instagram, YouTube, X, Facebook or Vimeo video link or an absolute local file path. Press Enter. Check the timestamped sheets and edit the proposed question before sending to a vision model. A cloud model may receive the images and transcript. If voice typing has already downloaded the English Whisper model, AgentDeck transcribes attached audio on send. Going Dark disables link retrieval.

- Limit each clip to 200 MB and ten minutes. Audio covers the first 350 seconds. Silent or video-only formats have no speech attachment.
- The images show up to 19 approximate seek positions, read across each row. A brief cut may fall between samples. The model sees stills and gets no continuous motion or audio cues.
- Public links depend on site availability, supported formats and yt-dlp. The helper reads no browser cookies. Use an authorized local copy if a link fails.
- The helper removes its temporary media after import. Imported attachments follow normal AgentDeck storage. Do not send sensitive content to an unapproved provider.

Run the fixture tests with the Watch environment's python.exe and src/AgentDeck/Watch/test_watch.py from the repository root.
