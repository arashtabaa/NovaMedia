# Settings reference

Open **Settings** from the menu button at the right end of the top bar. The search box at the top finds any setting by name. Every change applies immediately, and settings are stored in `config.json` (see [data locations](troubleshooting.md#where-lumina-keeps-its-data)).

## App

**General**: theme (dark, light, or match Windows); accent colour (nine named swatches; the Lumina logo keeps its amber); the welcome tour; confirm before removing things; keep Lumina in the tray when the window closes; start with Windows; taskbar progress and jump list; **Open with** registration and default-player choice; open videos in the running Lumina; scan folders on start.

**Interface**: frosted glass (a blurred translucent top bar and status strip; switch it off if graphics performance matters; it is automatically off while a video plays); library sort, view and poster size; remember window size and position; keep the window on top; show the file name in the title bar; hide the player controls after a delay; **seek-bar preview**; **controller style** (Modern, VLC, Classic, Floating) and which buttons the controller shows.

**Privacy**: parental PIN and folder locks; remember where you stopped and clear history; whether to fetch artwork from TMDB and whether to send what you watch to Trakt.

**Controls**: skip amount; what a click, a double-click and the wheel do on the video; rebind every keyboard shortcut (with conflict detection) or edit the key list as text.

## Media

**Playback**: profiles (Movies, Anime, Night, and your own; export and import as JSON); continue where you left off; play videos with Lumina or another player (VLC, MPC-HC, MPC-BE, PotPlayer, mpv, mpv.net, or any program with its own command line); start paused; default speed; queue repeat and shuffle; what the sleep timer does; what happens after an episode ends; seek precision; preferred audio language.

**Video**: start in fullscreen; keep the screen awake; picture adjustments; deinterlacing; aspect ratio; HDR tone mapping; **picture scaling** (Fast, the default, or High quality); smooth motion.

**Audio**: maximum and startup volume; a 10-band equaliser with presets; compressor, spatial sound and stereo width; loudness levelling, night mode and replay gain; speaker setup; output device; **high-resolution audio (bit-perfect)** through WASAPI exclusive; pass surround sound to a receiver.

**Subtitles**: show by default; preferred languages; load files next to the video; text encoding; and Appearance: a font picker over every font installed on the PC (each row set in its own font with a Persian and English sample, search, a filter for fonts that can set Persian by themselves, a live preview, a custom name for unlisted fonts, and **Add font file** to copy a .ttf, .otf or .ttc into Nova Media's own fonts folder so it works without being installed in Windows; added fonts have their own section and can be removed there, falling back to the default font if the one in use is removed), size, bold, text colour, outline, shadow, a background box with opacity and colour, and position. Every Appearance change reaches a running player immediately. Font and background apply to plain subtitles such as SRT; styled ASS subtitles keep their own look.

**Library**: show movies, show TV shows, the metadata language (the language of TMDB titles, summaries, genres, episode names and posters), manage folders, restore hidden titles, scan now.

## System

**Network**: saved logins for network shares (kept in Windows Credential Manager, not in the config file); where recordings go; buffer size; HTTP proxy; verify secure connections.

**Performance**: hardware decoding (zero-copy Direct3D 11 with fallback, copy, or off); decoding threads; **keep the picture in step with** the sound (default, light on graphics) or the screen; what to do when the system cannot keep up; video renderer (gpu-next or gpu).

**Snapshots**: where snapshots are saved (empty means Pictures\Nova Media); format with the size and quality trade-off explained (PNG lossless and largest, JPEG small and opens everywhere, WebP smaller than JPEG or lossless); JPEG/WebP quality slider (90+ near indistinguishable, around 80 balanced, below 70 artifacts; PNG quality never changes); WebP lossless; PNG compression (size against capture speed, never quality); naming style with examples, scene-time format (date plus 1h24m10s by default; also 01-24-10 so names sort in scene order, 1h24m10s, 01.24.10, total minutes, date plus time, or no time); organize into a folder per title by default (or per title and season, or one flat folder), with the gallery reading every subfolder and a custom name template with {title} {year} {season} {episode} {time} {date} {dialogue} tokens. Snapshots appear in the Snapshots section, where each one can take you back to its scene.

**Accounts**: your TMDB, OpenSubtitles and OMDb keys, and Trakt client id (and an optional secret).

**Advanced**: update checks and the update address; About, **Report a problem** (opens a new GitHub issue with your versions filled in and copies the end of the log, file paths removed, for you to paste) and log files; **Use my own mpv.conf** (off by default; reads `%APPDATA%\mpv\mpv.conf` after Lumina's settings, skipping lines that would break the window or controller and any `[profile]` sections, with skipped lines noted in the log); extra mpv options, one `key=value` per line, applied last.

## Profiles

A profile is a named bundle of settings (for example *Night*: quieter, more compression). Applying one can be undone, and it restores the exact previous values.

## Editing the file directly

`config.json` is plain JSON with string values; unknown keys are kept, and keys are only ever added in new versions, so a config from an older release still loads. API keys are the only secrets in it.
