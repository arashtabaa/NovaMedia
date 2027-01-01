# Language Lab (preview)

The portable preview imports itself: on first launch, if its own `data` folder has no
settings or database yet, it copies the installed app's `%APPDATA%\Lumina` and
`%LOCALAPPDATA%\Lumina` beside the exe, so settings, library and progress are already
there. The installed folders are only read, the database is copied with SQLite's backup
API so it is consistent even while the installed app is open, existing preview data is
never overwritten, and later launches import nothing. A toast and the log report the
result, including any file that could not be copied.

Press **Ctrl+L** while a film is playing, or choose **Language Lab** in the player's subtitle
menu. Playback pauses on the current subtitle line. The shortcut is visible and rebindable in
Settings, Controls.

## What it does

- **Translate to Persian**: the current line is translated completely offline by Hy-MT2-1.8B,
  with the surrounding lines as scene context so idioms are translated by meaning. The model
  (1.13 GB) and the llama.cpp Vulkan runtime (31 MB) download once on first use, are verified
  against a pinned SHA-256, and stay in the app cache. GPU offload is tried first; the CPU
  runtime is the fallback. Translations are cached, so the same line in the same scene is
  instant the second time.
- **Replay scene**: jumps back to the start of the line and plays it again.
- **Record my voice**: records your shadowing attempt with the microphone chosen in Settings,
  Voice. tinyasr (33 MB English pack plus a 2 MB voice detector, downloaded once and verified)
  transcribes it offline with word timestamps. You get a score out of 100, each word coloured
  correct, missed, or substituted, the words tinyasr actually heard, and your timing next to
  the actor's.
- **Previous / Next line** move through the subtitle without leaving the dialog.
- **Voice commands with tinyasr**: Settings, Voice now defaults to the tinyasr engine.
  English commands use the same 33 MB pack as shadowing, so nothing downloads twice.
  Switch **Command language** to Persian to use the Persian pack with built-in phrases such as
  توقف، پخش، ادامه بده، تمام صفحه، صدا زیاد and تنظیمات رو نشان بده; custom Persian phrases saved
  in the command lists work too. Push-to-talk and Always listening keep their existing modes,
  microphone choice, sensitivity, custom commands and aliases. Vosk stays selectable as the
  fallback engine for comparison.

## Honest limits

- tinyasr judges which words you said, not fine accent detail. If a word is mispronounced
  enough to be heard as another word, it is marked; small accent differences are not.
- Hy-MT2 is a strong offline translator, not a human subtitler. Idioms are handled with scene
  context, but expect an occasional literal line.
- On CPU, translation of one line takes seconds. On a Vulkan GPU it is much faster.
- tinyasr voice commands are context-biased toward the enabled command phrases. Push-to-talk
  may fire on an exact partial phrase for low latency; Always listening waits for a committed
  phrase or a confident end of turn and requires the whole utterance to be the command, so film
  dialogue containing a command word should not drive the player. Real-microphone accuracy and
  false-trigger behaviour still need testing on the target PC; Vosk remains the fallback.
- The expected subtitle line is not fed to tinyasr as recognition context. That keeps the
  score honest, although rare names may be heard less accurately.
- Recording is capped at 60 seconds.

## Privacy

Models run on your PC. Your voice is held in memory for scoring and is not saved or uploaded.
Downloads happen once, from the official Hugging Face and GitHub release addresses pinned in
`src/Lumina/LanguageLab/LanguageLabAssets.cs`, and every file is SHA-256 verified before use.
