# Language Lab (preview)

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

## Honest limits

- tinyasr judges which words you said, not fine accent detail. If a word is mispronounced
  enough to be heard as another word, it is marked; small accent differences are not.
- Hy-MT2 is a strong offline translator, not a human subtitler. Idioms are handled with scene
  context, but expect an occasional literal line.
- On CPU, translation of one line takes seconds. On a Vulkan GPU it is much faster.
- Vosk still handles voice commands in this preview; tinyasr is used only for shadowing
  scores. Replacing Vosk for commands needs a separate accuracy and false-trigger test.
- The expected subtitle line is not fed to tinyasr as recognition context. That keeps the
  score honest, although rare names may be heard less accurately.
- Recording is capped at 60 seconds.

## Privacy

Models run on your PC. Your voice is held in memory for scoring and is not saved or uploaded.
Downloads happen once, from the official Hugging Face and GitHub release addresses pinned in
`src/Lumina/LanguageLab/LanguageLabAssets.cs`, and every file is SHA-256 verified before use.
