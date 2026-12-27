# Torrent Streaming & Download Integration — Research

> Status: Research only (no source changes, no dependencies installed, `libmpv` preserved).  
> Target codebase: `lumina/` (`NovaMedia` v2.0.9, commit `ca067db`).  
> Scope: Source-verified evaluation of Lumina and 6 reference projects. A separate `docs/torrent-integration-architecture.md` can be written on approval.

---

## 1. Existing Lumina (Nova Media) Architecture

| Area | Verified Finding | Source |
|---|---|---|
| **Runtime & Deps** | `net10.0-windows`, WPF `WinExe`, `x64`, `AssemblyName=NovaMedia`. NuGet: `Microsoft.Data.Sqlite 10.*`, `Microsoft.Web.WebView2 1.0.4402.50`, `NAudio 2.2.1`, `Vosk 0.3.38`, `WPF-UI 4.2.0`. Bundled: `libmpv-2.dll`, `mpv.conf`, `input.conf`, `scripts/lumina-osc.lua`, `voice-model/`, Inter fonts (SIL OFL 1.1). | `src/Lumina/Lumina.csproj:1-50` |
| **Licensing** | **GPL-3.0-or-later** (`LICENSE`). Bundled `libmpv-2.dll` is GPL. Note: `THIRD-PARTY-NOTICES.md` is stale (still mentions Garet font; omits `WebView2`, `NAudio`, `Vosk`). | `LICENSE`, `THIRD-PARTY-NOTICES.md` |
| **Playback (`libmpv`)** | Thin P/Invoke wrapper (10 C imports, 4 event IDs on dedicated pump thread). `mpv.conf` uses `vo=gpu-next`, `gpu-api=d3d11`, `hwdec=d3d11va,d3d11va-copy`, `demuxer-lavf-probesize=50000000`, `demuxer-lavf-analyzeduration=10`, `demuxer-max-bytes=256MiB`, `demuxer-max-back-bytes=64MiB`, `cache=yes`, `osc=no`, `keep-open=yes`. | `src/Lumina/Player/Mpv.cs:6-217`, `MpvHost.cs:8-66`, `mpv.conf:1-65` |
| **Media Sources** | `Play(path, item, keepQueue, with)` passes `loadUrl ?? path` to `_mpv.Load`. `StreamSchemes = { "http", "https", "rtsp", "rtmp", "udp", "ftp", "file" }`. External players (VLC/MPC/PotPlayer/mpv/mpv.net) via `ExternalPlayer.cs`. | `MainWindow.xaml.cs:4009-4123,5204`, `ExternalPlayer.cs:18-268` |
| **Downloads & Cache** | **No general media download manager.** Only task-specific code: subtitle bulk/API downloaders (`BulkSubtitles.cs`, `OpenSubtitles.cs`, `Subsource.cs`), app updater (`Updates/UpdateCheck.cs`: `.part` + incremental SHA-256 + `IProgress<double>`), mpv stream recorder (`Player/Recorder.cs`, 500 MiB guard), thumbnail LRU cache (300 MiB), TMDB art cache (600 MiB). | `src/Lumina/Updates/`, `Subtitles/`, `Player/`, `Metadata/` |
| **Networking** | `CredentialStore.cs` (Win32 Credential Manager) and `StreamProbe.cs` (`GET Range: bytes=0-0`, 8s timeout, honors `network.proxy` and `network.verifyTls`). No shared `HttpClient` factory; no persistent local HTTP server (only ephemeral `TcpListener` port pick for VLC and `NamedPipeServerStream` for single-instance IPC). | `src/Lumina/Network/` |
| **Process / UI / DB** | Single-instance mutex + named pipe (`SingleInstance.cs:15-98`); tray-on-close (`OnWindowClosing`); `SleepTimer`, `PowerAction`, `StartWithWindows`. Data-driven settings (`Settings/Catalog.cs` — 15 categories, flat `config.json`). SQLite `lumina.db` (schema **v14**, `media.path` is `UNIQUE NOT NULL` for local paths). Paths under `%APPDATA%\Lumina` & `%LOCALAPPDATA%\Lumina` (or `data\` portable). | `SingleInstance.cs`, `Settings/`, `Library/Db.cs`, `AppPaths.cs` |
| **Packaging** | Self-contained `dotnet publish -c Release -r win-x64 --self-contained true` + Inno Setup 6 per-user installer (`PrivilegesRequired=lowest`, `lzma2/max`, `MinVersion=10.0.17763`). | `installer/Lumina.iss`, `scripts/package.ps1`, `.github/workflows/release.yml` |

**Key takeaway:** Lumina already accepts `http://127.0.0.1:<port>/...` directly in `libmpv` with a large demuxer buffer (`256 MiB`). Adding a local HTTP Range sidecar keeps `libmpv`, `ExternalPlayer`, and the WPF UI cleanly decoupled from BitTorrent internals.

---

## 2. Reference Projects Analysis

### 2.1 `notdxbi/dxbi-stremio` (local copy: `dxbi-stremio-main`)
- **Meta:** 291 stars · JS/TS/Kotlin · **GPL-3.0-or-later** (`dx.bi` trademark note) · `v2.38.11` (2026-12-07) · `dxbi-Setup-x64.exe` **132.34 MB**.
- **Desktop (`app/`):** **No embedded torrent engine.** `app/src/utils/StreamingServer.ts` downloads/forks Stremio's closed-source `server.js` (`v4.20.17`, `app/src/constants/index.ts:146`) and downloads `ffmpeg`/`ffprobe` if missing. `Downloads.ts:397-422,525-564` delegates downloads to `server.js` HTTP and runs a loopback token-protected Range server for offline playback. `MpvShell.ts` spawns external `mpv`.
- **Android TV (`tv/`):** Only native engine — `TorrentEngine.kt:1-402` uses `libtorrent4j` (`SEQUENTIAL_DOWNLOAD`, `setPieceDeadline`, head/tail pieces, 6 UDP trackers, 60s metadata timeout) + `NanoHTTPD` loopback Range server (`206`/`416`).
- **iOS (`ios/`):** HTTP/debrid only; no torrent engine.
- **Verdict:** Not reusable as a desktop torrent backend (relies on closed-source Stremio `server.js`).

### 2.2 `stremio-native/stream-server`
- **Meta:** 74 stars · Rust (2024) · **MIT** repo license · `v0.1.8` (2026-06-28, pushed 2026-10-22) · Windows `.exe` **30.54 MB** / `.msi` **14 MB**.
- **Engine:** README says `librqbit` is default, **but `enginefs/Cargo.toml:38` and `server/Cargo.toml:106` set `default = ["libtorrent"]`** (`libtorrent 2.1.1` via `vcpkg.json:14-15` + `cxx` bridge). Optional `librqbit 8.1.1` backend has stubbed `get_torrent`/`remove_torrent`/`list_torrents` (`enginefs/src/backend/librqbit.rs`).
- **Streaming & Range:** `enginefs/src/backend/priorities.rs:88-96` keeps streaming file baseline priority `1` (avoids libtorrent `is_finished` throttle), uses forward window + deadline stepping + tail metadata window (`10 MiB` or last `5%`). Axum serves `206 Partial Content`, `Accept-Ranges`, `Content-Range` (`server/src/routes/stream.rs:448-473,858-974`).
- **Verified Blockers:**
  - **GPL-3.0 incompatible UnRAR:** `server/Cargo.toml` pulls `bindings/async-rar`, which vendors UnRAR (`bindings/async-rar/vendor/unrar/license.txt:11-16`, anti-reverse-engineering/compression restriction). (`enginefs` itself does not depend on `async-rar`.)
  - **Prebuilt Windows binary CPU crash:** `triplets/x64-windows-v3-static-md-release.cmake:7-8` builds with **`/arch:AVX2`**, crashing (`0xC000001D`) on pre-AVX2 x64 CPUs.
  - **Incomplete downloader API:** `server/src/routes/downloader.rs:1-66` returns **`501 Not Implemented`** for `/add`, `/pause`, `/resume`, `/remove`.
  - Heavy build stack: Rust + C++17 + vcpkg + libtorrent 2.1.1 + Boost.Asio + OpenSSL.

### 2.3 `ElementumOrg/lt2http`
- **Meta:** 9 stars · C++17 · **NO `LICENSE` file** (major redistribution blocker) · pushed 2026-12-04 · `lt2http.exe` **20.78 MB** / `lt2http.dll` **20.82 MB** (from `lt2http-binaries`).
- **Engine:** `libtorrent v1.2.20`, **Boost `1.86.0`** (stuck pre-1.87), **`OpenSSL 1.1.1w` (EOL Sept 2023)**, `oatpp 1.3.1` + Swagger, `cpp-httplib`, `json_struct`. Cross-compiled via Docker MinGW.
- **Streaming & API:** Full `GET`/`HEAD` HTTP `206`/`416`, `Accept-Ranges: bytes`, `Connection: close` (`src/web/stream.h:1-127`, `src/bittorrent/reader.cpp:1-157`). Supports disk storage and fixed-capacity ring `memory_storage.cpp`. Complete REST API: `/service/add/{uri,file}`, `/torrents/{hash}/{pause,resume,remove,info,status,files,trackers,pieces,meta_info}`, `/torrents/{hash}/files/{index}/{download,stop,buffer,set_priority,stream/{name}}`, `/settings/{get,set,state}`, `/shutdown`.
- **Verified Blockers:** Missing license, EOL OpenSSL 1.1.1w, legacy libtorrent 1.2 + Boost 1.86. DLL export `startWithLogAndArgs` is single-instance, non-unloadable, and uses narrow ANSI paths (needs 8.3 short paths on Windows for non-ASCII paths).

### 2.4 `YouROK/TorrServer`
- **Meta:** 3,348 stars · Go `1.25.7` · **GPL-3.0** · very active (`MatriX.153`, 2026-12-25) · static `CGO_ENABLED=0` `TorrServer-windows-amd64.exe` **62.65 MB** (`-gst`: **96.3 MB**).
- **Engine:** `anacrolix/torrent v1.59.1` replaced by fork `github.com/tsynik/torrent v1.2.35`, `bbolt v1.5.0`, `gin v1.12.0` (`server/go.mod`).
- **Streaming & Cache:** `http.ServeContent` over `1 MiB` buffered `torrstor.Reader` (`206`/`416`/`HEAD`). `ResponsiveMode` defaults to `true` (can serve unverified chunks). Fixed `16 MiB` readahead, default `64 MiB` cache (`UseDisk=false` RAM default). Disk mode stores raw numbered piece files (`<path>/<hash>/<pieceId>`), **not** original folder/file layout.
- **Verified Limitations & Bugs:**
  - Stream-cache engine, **not** a full downloader/seeder: torrents auto-close after `TorrentDisconnectTimeout` (default `30s`) with zero readers; `Seed=true` only when `UploadRateLimit > 0`.
  - **No Pause/Resume API** (only `drop` / `rem` / `wipe`).
  - `server/cmd/preconfig_win.go` has **no Windows signal handling** (and line 61 clears `SetThreadExecutionState` immediately).
  - `server/web/api/shutdown.go:31` calls `time.Sleep(1000)` (**1 µs** instead of `time.Second`).
  - `POST /settings` drops and reconnects all active torrents (`apihelper.go:276-331`).

### 2.5 `torrentplayer/torrentplayer`
- **Meta:** 1,088 stars · Rust (2024, strict lints: `unsafe_code`/`unwrap_used`/`panic` denied) · **MIT OR Apache-2.0** · `v0.3.3` (2026-10-29) · Tauri Windows installer **9.25 MB**.
- **Engine:** Dual backend — custom streaming-first `torrentplayer-swarm` (deadline scheduling, `500 ms` active / `150 ms` relaxed queues, cancel on seek, duplicate urgent blocks on snubbed peers, smart ban; `crates/torrentplayer-swarm/src/sched.rs:1-140`) + **`librqbit 9.0.1`** (`rust-tls`, **zero C++ / Boost / OpenSSL**) for magnet metadata and fallback.
- **Prioritization:** Critical playhead phase until `2 MiB` buffered, container head (`2 MiB`) + tail (`4 MiB`), adaptive read-ahead (`30s`, `8 MiB–1 GiB`), next-item prefetch (`60s` lead) (`crates/torrentplayer-prioritize/src/plan.rs:1-180`).
- **HTTP Range Server:** Loopback `127.0.0.1` `hyper 1.7` HTTP/1.1, strict RFC 9110 Range (`200`/`206`/`416`), constant-time 256-bit `SessionToken`, exact `Host` header check (blocks DNS rebinding), connection limits (`16` auth / `8` unauth, `30s` stall timeout).
- **Windows Safety:** `crates/torrentplayer-torrent/src/paths.rs:1-120` blocks traversal, forbidden chars, trailing dot/space, and Windows reserved device names (`CON`, `PRN`, `AUX`, `NUL`, `COM1–9`, `LPT1–9`, superscript variants).
- **Caveat:** `crates/torrentplayer-player/src/lib.rs:1-15` (`libmpv` crate) is a **stub** (currently uses WebView2 HTML5 video). Packaged as a Tauri desktop app, not a standalone sidecar daemon/API.

### 2.6 `webtorrent/webtorrent`
- **Meta:** 31,506 stars · JS (ESM, `node >= 22`) · **MIT** · `v3.0.21` (2026-07-27).
- **Engine:** Pure JS BitTorrent + WebRTC (`@thaunknown/simple-peer`) + optional native `utp-native`. Chunk stores: `FSChunkStore` / `MemoryChunkStore` / `CacheChunkStore` (`storeCacheSlots = 20`).
- **HTTP Range Server (`lib/server.js:1-180`):** Node `http` + `range-parser`. **Verified bug (`lib/server.js:147`):** sets `res.statusCode = 200` instead of `res.status = 200` on a plain object, and returns `200` instead of `416` on unsatisfiable ranges.
- **Verdict:** Poor fit for .NET 10 WPF (requires bundling Node >=22 runtime, heavy RAM/CPU, `utp-native` native build friction on Windows, no persistent download manager daemon).

---

## 3. Comparative Evaluation Matrix

| Criterion | dxbi-stremio (Desktop) | stream-server | lt2http | TorrServer | torrentplayer (arch) | webtorrent |
|---|---|---|---|---|---|---|
| **Engine** | Closed-source Stremio `server.js` | `libtorrent 2.1.1` (default) / `librqbit 8.1` | `libtorrent 1.2.20` | `tsynik/torrent` (Go) | `torrentplayer-swarm` + `librqbit 9.0.1` | Pure JS + WebRTC |
| **License (vs Lumina GPL-3.0)** | GPL-3.0 (but closed-source core) | **Blocker:** UnRAR in `server` | **Blocker:** No `LICENSE` | GPL-3.0 (OK) | **MIT / Apache-2.0 (OK)** | MIT (OK) |
| **Windows Size / Packaging** | 132 MB installer | 30.5 MB exe (AVX2 crash risk) | 20.8 MB exe/dll (EOL OpenSSL) | 62.6 MB static exe | ~9 MB Tauri app (pure Rust) | Node ≥22 runtime |
| **HTTP Range / Seeking** | Via `server.js` | Good (`206`, head/tail priorities) | Good (`206`/`416`, 300ms poll) | Good (`206`/`416`, 16 MiB RA) | Best (RFC 9110, adaptive RA, token/Host check) | Buggy (`416`→`200`) |
| **Full Download & Pause/Resume** | Via `server.js` | `501` stubs | Full API | **No** (auto-closes, no pause, raw pieces) | Design supports it (daemon needed) | No persistent queue |
| **Build / Maintenance** | Active, Electron-only | Heavy (C++/vcpkg/Boost) | Active, stuck on old deps | Very active, single Go binary | Active, pure Rust, strict lints | Active, JS ecosystem |
| **Lumina Fit** | Poor | Medium (after stripping UnRAR + AVX2) | Poor | Medium (stream-only sidecar) | **Best blueprint** | Poor |

---

## 4. Follow-Up Feasibility Investigation (Source-Verified)

> Target versions inspected: `librqbit 9.1.0` (`ikatson/rqbit`), `torrentplayer-swarm` (`torrentplayer v0.3.3`), `libtorrent 2.1.1` (via `stremio-native/stream-server`).  
> Live PoC note: **`rustc` and `cargo` are not installed on this machine** (only `git 2.56.1`), so no live binary benchmark or 4K MKV runtime measurement was executed in this environment. No dependencies were installed into the main project or system.

### 4.1 `librqbit 9.1.0` Low-Level Streaming & Scheduling Audit

| Capability | Supported? | Exact API / Source Location | Notes |
|---|---|---|---|
| **Per-file download priorities (numeric weights)** | **No** (binary only) | `api_torrent_action_update_only_files` (`api.rs:337`), `update_only_files(&HashSet<usize>)` (`session.rs:1637`, `piece_tracker.rs:293`) | Binary selected/unselected only. `file_priorities` is a fixed `Vec<usize>` (`0..len`) in `piece_tracker.rs:372`, not a public weighted priority API. |
| **Per-piece priorities (public API)** | **No** | `file_info.rs:15-26` (internal `iter_piece_priorities`), `piece_tracker.rs:133-155` | Internal order is strictly `[first, last, middle sequentially]`. No public API to assign priority to arbitrary pieces. |
| **Piece deadline scheduling** | **No** | Not present in `api.rs`, `piece_tracker.rs`, or `streaming.rs` | No equivalent to libtorrent's `set_piece_deadline`. |
| **Immediate reprioritization after seeking** | **Partial / Weak** | `FileStream::start_seek` (`torrent_state/streaming.rs:247-269`) | Updates `StreamState.position` and changes future `iter_next_pieces` (`32 MiB` hardcoded lookahead `PER_STREAM_BUF_DEFAULT`), but **does not preempt or cancel already in-flight pieces**. |
| **Cancellation of obsolete piece requests** | **No (on seek)** | `cancel_inflight_requests_for_piece` (`live/peer/mod.rs:338`), called only from `on_steal` (`live/peers/mod.rs:162-178`) | Cancels are only triggered when stealing from a peer 10×/3× slower (`piece_tracker.rs:124-160`). Also, **incoming `Message::Cancel` is ignored** (`live/mod.rs:1092`). |
| **Concurrent streaming & full-file downloading** | **Yes** | `is_finished_and_no_active_streams` (`live/mod.rs:843`), `ManagedTorrent::stream` (`streaming.rs:337`) | Active streams keep peers connected even when selected files are empty or finishing. |
| **Access to partially downloaded (unverified) piece ranges** | **No** | `FileStream::poll_read` (`streaming.rs:192-203`) | Returns `Poll::Pending` until the **entire piece** passes SHA-1 verification (`ct.get_have_pieces()`). |
| **Efficient random-access reads** | **Yes** | `FileStream` (`AsyncRead + AsyncSeek`), `files.pread_exact` (`streaming.rs:220`) | Reads verified byte ranges directly from storage via `block_in_place`. |
| **Persistent resume data** | **Yes** | `session_persistence/json.rs` (and optional `postgres.rs`), `flush_have_pieces` (`piece_tracker.rs:312`) | Persists torrent state and bitfield across restarts. |
| **Multi-file torrent handling** | **Yes** | `FileInfo` (`file_info.rs:6-12`), `api_stream(idx, file_id)` (`api.rs:514`) | Full per-file selection and streaming by `file_id`. |

**Conclusion on `librqbit 9.1.0`:** It is a clean, reliable **download and sequential-stream library**, but it is **NOT** a deadline-driven, cancel-on-seek streaming scheduler. On healthy high-speed swarms it works adequately; on slow/high-latency swarms or rapid arbitrary seeks inside large 4K MKVs, stale in-flight pieces (from its 32 MiB lookahead) can stall seeks because `start_seek` never cancels obsolete requests.

### 4.2 `torrentplayer-swarm` Technical Feasibility

Inspected at `torrentplayer/crates/torrentplayer-swarm/` (version `0.3.3`, **MIT OR Apache-2.0**, `#![forbid(unsafe_code)]`, Rust edition 2024, MSRV `1.90`):

- **Zero UI / Tauri coupling:** Dependencies (`torrentplayer-swarm/Cargo.toml:12-28`) are pure networking/utility crates (`tokio`, `reqwest`, `serde`, `sha1`, `librqbit-core`, `librqbit-dht`, `librqbit-tracker-comms`, `torrentplayer-net`). No Tauri, WebView2, or GTK dependency.
- **Streaming-first scheduler (`sched.rs:1-220`):**
  - **Deadline urgency:** Readers and playhead register `Interest` windows; missing pieces are requested strictly by deadline urgency.
  - **Short adaptive queues:** `queue_time = 500 ms` active / `relaxed_queue_time = 150 ms` idle (`initial_queue = 32`, `min = 4`, `max = 128` blocks), preventing urgent blocks from waiting behind seconds of queued data.
  - **Cancel on seek:** Obsolete requests due beyond `cancel_beyond = 5 s` are cancelled immediately when the playhead jumps.
  - **Duplicate urgent blocks (smart endgame):** Duplicates blocks due within `endgame_horizon = 1 s` when held by a snubbed peer (`snub_after = 1 s`, `duplicate_only_snubbed = true` to avoid wasting bandwidth on peers like `librqbit` that ignore `Cancel`).
  - **Critical startup phase:** Exclusively requests `critical_bytes = 2 MiB` / `critical_secs = 1.5 s` ahead of reader before resuming background fill.
  - **Container head/tail prefetch:** `tail_bytes = 2 MiB` (after exiting critical phase) and adaptive `read_ahead = 30 s` (`max_window = 512 MiB`).
  - **Smart ban:** Per-block SHA-1 digests on hash failure so only offending peers are banned.
- **Important caveats for extraction into Lumina:**
  1. **No built-in magnet metadata resolver:** `torrentplayer-swarm` requires a `Metainfo` struct; TorrentPlayer explicitly uses `librqbit` (`backend.rs:7-9`, `docs/performance.md:170`) to resolve magnet metadata and hand it off.
  2. **Append-only piece store (`store.rs:1-100`):** Stores verified pieces in `pieces.dat` + `pieces.idx` (deliberately avoiding NTFS zero-fill — ~0.9 s on a 6 GB sparse offset on SSD). It does **not** directly write the original multi-file folder layout; full-file downloads require either an export/copy step or a second storage backend.
  3. **Dependency coupling:** Uses `torrentplayer-net` (can be replaced/trimmed if Lumina does not need TorrentPlayer's in-process WireGuard tunnel) and pins `librqbit-core`/`dht`/`tracker-comms` `9.0.1`.

### 4.3 Streaming Engine Comparison (`librqbit 9.1` vs `libtorrent 2.x` vs `torrentplayer-swarm`)

| Criterion | `librqbit 9.1.0` | `libtorrent 2.x` | `torrentplayer-swarm` |
|---|---|---|---|
| **Deadline scheduling** | No | Yes (`set_piece_deadline`) | Yes (urgency-based `Interest`) |
| **Cancel on seek** | No (only on slow-peer steal) | Yes (native) | Yes (immediate beyond `5 s`) |
| **Adaptive short peer queues** | No | Partial (tunable pipeline) | Yes (`500 ms` / `150 ms`) |
| **Duplicate urgent blocks** | No | Endgame mode only | Yes (snubbed-peer targeted) |
| **Per-piece priority API** | No | Yes (`piece_priority`) | Yes (via scheduler) |
| **Magnet metadata** | Yes (built-in) | Yes (built-in) | No (needs `librqbit` or custom BEP 9) |
| **Original disk file layout** | Yes (direct) | Yes (direct) | No (append-only `pieces.dat`) |
| **NTFS sparse seek stall** | Possible on large gaps | Configurable (`sparse`/`allocate`) | Avoided by append-only store |
| **Windows build complexity** | Low (pure Rust, `rust-tls`) | High (C++17, vcpkg, Boost, OpenSSL) | Low (pure Rust, no C++) |
| **License** | Apache-2.0 | BSD-3-Clause | MIT OR Apache-2.0 |

### 4.4 Isolated Proof of Concept Status

- **Status:** **Not executed** in this environment because `rustc` and `cargo` are not installed on this Windows host.
- **What to run once Rust (`rustup`, MSVC target) is installed in an isolated folder outside `lumina/`:**
  1. Reuse legally distributable test torrents (e.g., Sintel / Big Buck Bunny `.torrent` & magnet) plus a local deterministic seeder (as used in `torrentplayer/docs/performance.md`: `256 MiB` @ `1 MiB/s`, `2 GiB`/`8 GiB` @ `6 MiB/s` 4K rate, `40 ms` vs `150 ms` RTT).
  2. Measure startup time, seek-to-50%/90%/25% latency, stall count/duration, pause/resume, concurrent stream+download, and RAM/CPU on Windows NTFS for:
     - `librqbit 9.1.0` standalone (`FileStream` + HTTP Range).
     - `torrentplayer-swarm` (with `librqbit` magnet resolver + HTTP Range).
     - Optionally `libtorrent 2.1.1` only if both pure-Rust options miss the `< 1.5 s` seek target on constrained/high-latency links.

---

## 5. Revised Recommendation Summary

1. **Is `librqbit 9.x` sufficient as the only torrent engine?**  
   **No** — not for guaranteed low-latency seeking across constrained/high-latency swarms or large 4K MKVs, because it lacks piece deadlines, per-piece priority APIs, and seek-triggered `Cancel`. It *is* sufficient for full downloads, persistence, and magnet metadata resolution.
2. **Is custom piece scheduling required?**  
   **Yes**, if pure-Rust reliability and fast seeking are goals (unless `libtorrent 2.x` is adopted instead).
3. **Is `torrentplayer-swarm` a better technical foundation?**  
   **Yes, for streaming.** It is pure Rust, MIT/Apache-2.0, `#![forbid(unsafe_code)]`, UI-independent, and specifically engineered around deadline scheduling, short adaptive queues, cancel-on-seek, and NTFS-safe append-only piece storage. It should be paired with `librqbit` (for magnet metadata and/or direct-to-disk full downloads).
4. **Is `libtorrent 2.x` worth its additional Windows build complexity?**  
   **Only as a fallback** if the Phase 0 Windows PoC shows the pure-Rust hybrid (`torrentplayer-swarm` + `librqbit`) cannot meet streaming/seek targets or real-world peer throughput. It adds heavy C++17/vcpkg/Boost/OpenSSL build & packaging maintenance (and requires avoiding `/arch:AVX2` and `async-rar`/UnRAR).
5. **Best balanced approach (Reliability / Performance / Licensing / Maintenance):**  
   **Hybrid pure-Rust sidecar (`nova-torrent.exe`, MIT/Apache-2.0):** use **`torrentplayer-swarm`** as the streaming-first engine (fast startup, cancel-on-seek, NTFS-safe `pieces.dat` cache) and **`librqbit 9.x`** for magnet metadata resolution and persistent full-file downloads (original folder/file layout). Validate this exact split with the Phase 0 PoC after installing `rustup` before starting production integration.

---

## 6. Final Architectural Decision: Existing Engine vs. Custom `NovaTorrent` vs. Hybrid

> Independent, critical review preserving all verified findings above. No Lumina source files modified; no toolchain or dependencies installed.

### 6.1 Critical Proof: What `librqbit` + `torrentplayer-swarm` Actually Share (and Do NOT Share)

Verified directly in `torrentplayer/crates/torrentplayer-torrent/src/backend.rs:66,750,952,1609-1637` and `torrentplayer-swarm/src/torrent.rs:330-875`:

| Resource | Shared Between `librqbit` & `torrentplayer-swarm`? | Source Evidence |
|---|---|---|
| **Metadata (`.torrent` bytes)** | **Yes (one-way handoff)** | `self.torrent_bytes(source, peers)` fetches raw bytes via `librqbit` metadata-only mode → `Metainfo::from_bytes(&bytes)` (`backend.rs:1609-1611`). |
| **Discovered Peer Addresses** | **Yes (one-way `Vec<SocketAddr>` list)** | `seen_peers` passed to `swarm.add(meta, seen_peers)` (`backend.rs:750,952,1637`). |
| **Live Peer TCP Connections** | **No** | Two completely independent engines/sockets; `librqbit` idle-stops after `RQBIT_IDLE_STOP = 60s` (`backend.rs:66`). |
| **Downloaded Pieces / Bitfield** | **No** | Separate trackers and `have_pieces` states; promoting a torrent between the two engines would re-download or require a custom import/export pass. |
| **Disk Storage Layout** | **No** | `librqbit` writes final folder/file layout directly; `torrentplayer-swarm` writes append-only `pieces.dat` + `pieces.idx` (`store.rs:1-100`). |

**Critical correction to earlier phrasing:** Running `librqbit` for full downloads *and* `torrentplayer-swarm` for streaming of the **same** torrent would **duplicate storage, peer connections, and bandwidth** unless a custom piece export/bridge is written. In reality, `torrentplayer-swarm` **already implements** `select_file`, `deselect_file`, `select_range`, `set_paused`, `is_paused`, `set_download_limit`, `set_upload_enabled`, `have_pieces`, `stats`, and `stop` (`torrent.rs:592-875`). Therefore, the cleanest real-world role for `librqbit` is **metadata-only magnet resolution** (just like `torrentplayer` does) — while **one** engine (`torrentplayer-swarm`) owns the actual swarm, pieces, pause/resume, and storage (with a one-time export step from `pieces.dat` to original file paths when a full download completes, *or* a second direct-file storage backend later).

### 6.2 Building `NovaTorrent` From Scratch — What to Build vs. Reuse

| Subsystem | Build From Scratch? | Complexity / Risk | Recommendation |
|---|---|---|---|
| **Magnet URI & BEP 9 Metadata** | **No** | Medium–High (edge cases, peers, extensions) | Reuse `librqbit` metadata-only (or `librqbit-core` + `librqbit-dht`). |
| **Peer Discovery (Tracker HTTP/UDP, DHT, PEX)** | **No** | High (NAT, IPv6, BEP 5/11/15, DoS safety) | Reuse `librqbit-dht`, `librqbit-tracker-comms`, or `torrentplayer-swarm`. |
| **BitTorrent Wire Protocol (BEP 3/10/19)** | **No** | Very High (untrusted binary input, fuzzing, choking) | Reuse `torrentplayer-swarm` (audited `#![forbid(unsafe_code)]`) or `libtorrent`. |
| **Piece Selection / Deadline Scheduler / Cancel-on-Seek** | **Adapt / Reuse** | High to get right (snubbing, queue sizing, races) | Reuse/adapt `torrentplayer-swarm`'s `sched.rs` (do not reinvent). |
| **SHA-1 Hash Verification & Smart Ban** | **No** | Medium (security-critical) | Reuse existing engine logic (`on_verified` smart ban). |
| **Storage, Cache & Export to Original Layout** | **Light Custom Layer** | Low–Medium | Reuse append-only `pieces.dat` for NTFS safety; build NovaMedia's cache eviction + completed-file export/link policy. |
| **Resume & Download Queue Management** | **Yes (in Lumina / Sidecar)** | Low–Medium | Own in NovaMedia (`torrents` / `torrent_files` SQLite v15 + sidecar control API). |
| **HTTP Range Streaming Server (`200`/`206`/`416`)** | **Yes (thin, hardened)** | Low | Own thin loopback server with session token, `Host` check, and `libmpv` compatibility. |
| **Multi-file Selection & UX** | **Yes (in Lumina)** | Low | Own completely in WPF UI + unified API. |

**Security & Maintenance Verdict:** Writing a brand-new BitTorrent engine from scratch in NovaMedia is **not justified**. Untrusted peer wire parsing, DHT amplification/security, tracker edge cases, choking/optimistic unchoke, smart ban, and compatibility with thousands of client implementations require years of battle-testing.

### 6.3 Evidence-Based Architecture Comparison

> Ratings are **1 (poor) to 5 (strong)** based strictly on verified source code and packaging evidence. **Runtime benchmarks (startup, 4K MKV seek latency, RAM/CPU) are NOT measured on this host** because `rustc`/`cargo` are not installed; items affected are marked `*` (provisional).

| Criterion | A. Ready Engine (`librqbit 9.1` alone) | B. `libtorrent 2.x` (e.g. stripped `stream-server`) | C. Hybrid Sidecar (`torrentplayer-swarm` + `librqbit` metadata) | From-Scratch `NovaTorrent` |
|---|---|---|---|---|
| 1. Startup speed `*` | 3 (no critical 2 MiB phase) | 5 (mature pipeline, deadlines) | 5 (2 MiB critical phase + tail prefetch) | 1 (unproven) |
| 2. Seek speed & accuracy `*` | 2 (`start_seek` doesn't cancel in-flight) | 5 (`set_piece_deadline` + native cancel) | 5 (deadline + cancel `>5s` + short queues) | 1 (unproven) |
| 3. 4K large-file stability `*` | 3 (verified reads; NTFS sparse risk) | 4 (mature; sparse config needed) | 4 (append-only `pieces.dat` avoids NTFS stall) | 1 (unproven) |
| 4. Concurrent stream + download | 4 (`is_finished_and_no_active_streams`) | 5 (native) | 4 (single swarm; export step for final layout) | 1 (unproven) |
| 5. RAM & CPU footprint `*` | 4 (pure Rust, small) | 3 (heavier C++/Boost footprint) | 4 (pure Rust, `#![forbid(unsafe_code)]`, bounded `max_in_progress_bytes`) | 2 (unknown) |
| 6. Bandwidth efficiency | 3 (32 MiB lookahead, no cancel-on-seek) | 5 (mature choking/endgame) | 4 (snubbed-peer-only duplication) | 1 (unproven) |
| 7. Cache & disk management | 4 (direct files, JSON resume) | 4 (direct files) | 3 (append-only cache needs export/cleanup) | 2 (to build) |
| 8. Weak-network resilience `*` | 2 (no deadline/snubbed retry) | 5 (decades of tuning) | 4 (thin-swarm retry, PEX, BEP 19 web seeds) | 1 (unproven) |
| 9. Windows 10/11 compatibility | 5 (pure Rust, no C++/AVX2) | 2 (vcpkg/Boost/OpenSSL; prebuilt uses `/arch:AVX2`) | 5 (pure Rust, avoids NTFS zero-fill) | 3 (untested) |
| 10. Long-term maintainability | 4 (active repo, simple API) | 2 (C++17/vcpkg/Boost build burden) | 4 (modular MIT/Apache-2.0 crates; low FFI risk) | 1 (huge ongoing cost) |
| 11. License (vs. Lumina GPL-3.0) | 5 (Apache-2.0) | 4 (BSD-3-Clause; **must drop UnRAR**) | 5 (MIT OR Apache-2.0) | 5 (own code) |
| 12. .NET + `libmpv` integration | 5 (loopback HTTP Range) | 4 (loopback HTTP Range, heavier binary) | 5 (loopback HTTP Range, small single `.exe`) | 4 (same API boundary) |

*Note: `dxbi-stremio` (closed-source `server.js`), `lt2http` (no `LICENSE`, EOL OpenSSL 1.1.1w), and `TorrServer` (no pause/resume, raw piece storage, 62.6 MB binary) are ruled out as primary NovaMedia foundations.*

### 6.4 Three Viable Architectures (Summary)

- **Architecture A — Ready Engine (`librqbit 9.1` sidecar, minimal changes):**  
  `Lumina (.NET/WPF) ──HTTP──► librqbit API + FileStream Range ──► libmpv`.  
  *Pros:* Fastest to ship, direct disk layout, simple persistence. *Cons:* Weak seek latency on slow/high-latency swarms (no cancel-on-seek, no deadlines).
- **Architecture B — `NovaTorrent` with Base Libraries (`libtorrent 2.x` sidecar):**  
  `Lumina (.NET/WPF) ──HTTP──► thin C++/Rust wrapper over libtorrent 2.1 ──► libmpv`.  
  *Pros:* Most battle-tested BitTorrent engine; native deadlines, cancel, and direct file layout. *Cons:* Heavy Windows build chain (C++17, vcpkg, Boost, OpenSSL); must strip UnRAR and avoid `/arch:AVX2`.
- **Architecture C — Hybrid Pure-Rust Sidecar (`torrentplayer-swarm` + `librqbit` metadata-only + NovaMedia HTTP/Control Layer) [Recommended]:**  
  `Lumina (.NET/WPF) ──REST/Token──► nova-torrent.exe (axum/hyper Range + torrentplayer-swarm + librqbit metadata-only) ──► libmpv`.  
  *Pros:* Best balance of streaming UX (deadlines, cancel-on-seek, NTFS-safe `pieces.dat`), pure-Rust Windows packaging, permissive licensing, and full NovaMedia control over UI/queue/cache/API. *Cons:* Needs a one-time export step (or second storage backend) to materialize completed downloads in original folder layout, plus Phase 0 verification once `rustup` is available.

### 6.5 Direct Answers to the 8 Decision Questions

1. **Is building a full torrent engine from scratch worth it?** **No.** Reuse protocol, DHT, tracker, wire parsing, and scheduling code.
2. **Is `librqbit` alone sufficient?** **No** for reliable, fast-seek streaming on weak/high-latency networks (no deadlines, no seek-triggered `Cancel`). It *is* sufficient for downloads and metadata.
3. **Does `torrentplayer-swarm` offer a real streaming advantage?** **Yes** — proven in code (`sched.rs`): deadline urgency, `500 ms`/`150 ms` adaptive queues, immediate cancel-on-seek, snubbed-peer duplication, critical startup buffer, and NTFS-safe append-only storage.
4. **Is combining `librqbit` and `torrentplayer-swarm` technically feasible?** **Yes, strictly as metadata-only handoff** (exact pattern in `torrentplayer/backend.rs:1609-1637`: `.torrent` bytes + `Vec<SocketAddr>`). They do **not** share live peer connections, pieces, or storage.
5. **Is `libtorrent 2.x` a better fit?** **Only if pure-Rust streaming fails real-world benchmarks** or you explicitly accept the C++/vcpkg/Boost/OpenSSL Windows build/maintenance cost.
6. **What should NovaMedia build itself?** The WPF UI, SQLite `torrents`/`torrent_files` queue/state, cache eviction & completed-file export policy, hardened loopback HTTP Range/Control API, Win32 Job Object lifecycle, and `libmpv` integration.
7. **What should NovaMedia NOT reimplement from scratch?** BitTorrent wire protocol, BEP 9 metadata fetching, DHT/tracker/PEX discovery, SHA-1/smart-ban verification, and low-level request scheduling.
8. **Which architecture is the best long-term decision?** **Architecture C** (hybrid pure-Rust sidecar: `torrentplayer-swarm` + `librqbit` metadata-only, with NovaMedia's own thin API/cache/UI layer). **Uncertainty disclosure:** Final go/no-go between **C** and **B (`libtorrent 2.x`)** remains pending a live Windows Phase 0 benchmark (requires installing `rustup` outside the main repo).


