# Torrent Streaming & Download Integration — Proposed Architecture

> Status: Architecture design only (no source changes, no dependencies installed, `libmpv` preserved).  
> Companion document: [torrent-integration-research.md](torrent-integration-research.md).  
> Target codebase: `lumina/` (`NovaMedia` v2.0.9, commit `ca067db`).

---

## 1. Architectural Overview

To keep `libmpv`, `ExternalPlayer`, and the WPF UI completely decoupled from BitTorrent networking, torrent handling runs in a **standalone localhost sidecar daemon** (`nova-torrent.exe`, pure Rust, MIT/Apache-2.0, zero C++/Boost/OpenSSL). Following the follow-up feasibility audit, **`librqbit 9.x` alone is not sufficient** for deadline-driven, cancel-on-seek streaming, so the revised architecture uses a **hybrid pure-Rust design**:
- **`torrentplayer-swarm` (streaming-first engine)** for active playback, deadline scheduling, short adaptive queues (`500 ms` / `150 ms`), cancel-on-seek, and NTFS-safe append-only piece cache (`pieces.dat` + `pieces.idx`).
- **`librqbit 9.x` (`rust-tls`)** for magnet metadata resolution and persistent full-file downloads in their original folder/file layout.

Lumina communicates with the sidecar strictly over a loopback HTTP/1.1 API (`127.0.0.1:<ephemeral-port>`).

```mermaid
flowchart LR
    subgraph Lumina["Lumina / Nova Media (.NET 10 WPF)"]
        UI["UI (Streams, Downloads, File Picker)"]
        Svc["TorrentService (HttpClient + Process host)"]
        DB["SQLite lumina.db (new torrent_* tables)"]
        MPV["Mpv.cs / libmpv-2.dll (unchanged)"]
        EXT["ExternalPlayer.cs (unchanged)"]
    end

    subgraph Sidecar["nova-torrent.exe (Hybrid Rust sidecar, MIT/Apache-2.0)"]
        API["Loopback HTTP API (axum / hyper)"]
        Stream["Range Streamer (RFC 9110 200/206/416)"]
        Swarm["torrentplayer-swarm (deadline + cancel-on-seek)"]
        Rqbit["librqbit 9.x (magnet metadata + full downloads)"]
        Store["Path Sanitizer + Cache / Download Manager"]
    end

    UI --> Svc
    Svc <--> DB
    Svc -- "REST JSON + Bearer token" --> API
    API --> Swarm
    API --> Rqbit
    API --> Store
    Swarm --> Stream
    Rqbit -. "metadata & full-file storage" .-> Swarm
    MPV -- "GET http://127.0.0.1:PORT/stream/... (Range)" --> Stream
    EXT -- "GET http://127.0.0.1:PORT/stream/... (Range)" --> Stream
```

### Core Capabilities Covered
- **Online torrent streaming** via `libmpv` (and `ExternalPlayer`) without waiting for full download.
- **Full torrent downloads** preserving the original folder/file layout on disk.
- **Simultaneous download and playback** of the same torrent/file (single piece store, dual intent: persistent download + streaming priority).
- **Seeking before download completion** via HTTP Range cancellation + immediate piece-deadline reprioritization.
- **Multi-file selection** (inspect metadata → pick specific episode/track/subtitle files).
- **Persistent download management** (pause, resume, cancel, remove with/without files, optional seeding cap, restart persistence).
- **Cache management** (separate ephemeral stream cache cap vs. permanent downloads directory).

---

## 2. Sidecar Components (`nova-torrent.exe`)

| Component | Responsibility | Key Design Choices |
|---|---|---|
| **Control API (`api`)** | Add/list/inspect/control torrents, query status/files/pieces, manage settings & cache. | Loopback-only `127.0.0.1`, JSON over HTTP/1.1, constant-time 256-bit `SessionToken` auth, exact `Host` header check (blocks DNS rebinding). |
| **Range Streamer (`stream`)** | Serve selected torrent files to `libmpv` / external players. | Strict RFC 9110 `GET`/`HEAD` (`200`, `206`, `416`), `Accept-Ranges: bytes`, `Content-Type`, connection limits, stall timeout (`30s`). |
| **Piece Prioritizer & Swarm (`torrentplayer-swarm`)** | Ensure fast startup and responsive seeking without starving background fills. | Deadline-ordered `Interest` windows, short adaptive queues (`500 ms` active / `150 ms` idle), immediate cancel-on-seek (`> 5 s`), critical buffer (`2 MiB` / `1.5 s`), tail prefetch (`2 MiB`), snubbed-peer duplicate urgent requests, smart ban. |
| **Torrent Metadata & Download Engine (`librqbit 9.x`)** | Magnet metadata resolution, DHT/trackers, persistent resume data, and direct-to-disk original file layout for full downloads. | `librqbit 9.x` with `rust-tls`; idle-stops session when unused if only streaming from `.torrent`; configurable rate limits and seeding policy. |
| **Storage & Safety (`storage`)** | Dual-layout storage (append-only `pieces.dat` + `pieces.idx` for streams to avoid NTFS sparse zero-fill stalls; original folder tree for downloads), cache eviction, path validation. | Reject traversal (`..`), forbidden chars, trailing dot/space, and Windows reserved device names (`CON`, `PRN`, `AUX`, `NUL`, `COM1–9`, `LPT1–9`). Enforce free-space guard before starting/resuming. |

### Playback & Seeking Sequence

```mermaid
sequenceDiagram
    participant U as User / UI
    participant L as Lumina (TorrentService)
    participant S as nova-torrent.exe
    participant M as libmpv

    U->>L: Open magnet / .torrent
    L->>S: POST /v1/torrents (magnet or base64 .torrent)
    S-->>L: 201 { id, state: "metadata" }
    L->>S: GET /v1/torrents/{id} (poll / SSE until ready)
    S-->>L: { files: [...], ready: true }
    U->>L: Select file index 2 (Stream)
    L->>S: POST /v1/torrents/{id}/files/2/stream
    S-->>L: { url: "http://127.0.0.1:PORT/v1/stream/{id}/2?t=TOKEN" }
    L->>M: _mpv.Load(url, start)
    M->>S: GET Range: bytes=0- (and tail probe)
    S-->>M: 206 Partial Content (head/tail prioritized)
    M->>S: Seek → GET Range: bytes=524288000-
    S->>S: Cancel old playhead window, reprioritize new offset
    S-->>M: 206 Partial Content
```

---

## 3. Unified Local HTTP API Design

All control endpoints require header `Authorization: Bearer <session-token>` and exact `Host: 127.0.0.1:<port>`. Stream URLs carry `?t=<session-token>` so `libmpv` and external players can fetch them without custom headers (token is rotated on every app launch).

### Control Endpoints

| Method | Path | Purpose |
|---|---|---|
| `GET` | `/v1/health` | Liveness check, engine version, active counts, free disk space. |
| `POST` | `/v1/torrents` | Add magnet URI or `.torrent` payload; params: `mode` (`stream` \| `download`), `save_dir`, `selected_files?`, `paused?`. |
| `GET` | `/v1/torrents` | List all torrents with state, progress, down/up rates, peers, ETA, mode, size. |
| `GET` | `/v1/torrents/{id}` | Detailed info: files list (index, path, size, progress, priority), trackers, error if any. |
| `PATCH` | `/v1/torrents/{id}/files` | Update selected file indices / priorities (multi-file selection). |
| `POST` | `/v1/torrents/{id}/pause` | Pause torrent network activity while preserving state on disk. |
| `POST` | `/v1/torrents/{id}/resume` | Resume torrent. |
| `DELETE` | `/v1/torrents/{id}?delete_files=false` | Remove torrent; optionally delete downloaded/cached files. |
| `POST` | `/v1/torrents/{id}/files/{index}/stream` | Ensure file is active for streaming, prioritize head/tail, return authenticated loopback stream URL. |
| `GET` | `/v1/events` | Optional SSE stream of throttled progress/state updates (fallback: `1s` polling of `GET /v1/torrents`). |
| `GET` / `PATCH` | `/v1/settings` | Rate limits, max connections, DHT on/off, default download dir, stream cache cap, seeding policy. **Must apply dynamically without dropping unrelated active torrents.** |
| `POST` | `/v1/cache/clear` | Evict inactive `stream`-mode torrents without touching `download`-mode items. |
| `POST` | `/v1/shutdown` | Flush resume state, close sockets cleanly, exit `0`. |

### Stream Endpoint

| Method | Path | Behavior |
|---|---|---|
| `GET` / `HEAD` | `/v1/stream/{id}/{index}?t=<token>` | RFC 9110 Range support: `200 OK` (no `Range`), `206 Partial Content` (valid range), `416 Range Not Satisfiable` (`Content-Range: bytes */{len}`). Honors client disconnect immediately to release piece priority. |

---

## 4. Storage & Cache Policy

Two strictly separated modes avoid losing wanted downloads or silently filling the disk:

1. **Stream Cache (`mode = "stream"`):**
   - Stored under `AppPaths` cache root (e.g., `%LOCALAPPDATA%\Lumina\torrent-cache`, or `data\torrent-cache` in portable mode).
   - Default cap configurable in Settings (e.g., `10 GiB`).
   - **LRU eviction** on startup and after playback ends for inactive torrents.
   - User can promote a streamed torrent to a permanent download without re-downloading existing pieces.
2. **Full Downloads (`mode = "download"`):**
   - Stored in the user-configured Downloads folder (original torrent folder/file structure).
   - Never auto-evicted by the cache manager.
   - Persistent resume metadata saved alongside sidecar state under `%APPDATA%\Lumina\torrent-state`.
   - Minimum free-space guard checked before adding/resuming (matching `Recorder.cs` 500 MiB safety pattern, scaled to torrent size).

---

## 5. Sidecar Lifecycle & Windows Reliability

- **Startup:** Lazy-start on first torrent action (or at startup if persistent downloads are queued). Bind port `0` on `127.0.0.1` so OS assigns a free port; sidecar writes `{"port":N,"pid":M}` to `stdout`.
- **Auth:** Lumina generates a 32-byte CSPRNG token and passes it to the sidecar via environment variable (not command-line args, to keep it out of process listings).
- **Orphan Prevention:** Attach the sidecar to a **Win32 Job Object** with `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE` **and** monitor `stdin` EOF inside Rust so the daemon always exits if Lumina crashes or closes unexpectedly.
- **Graceful Shutdown:** On app exit (not tray-hide), send `POST /v1/shutdown`, wait up to `3s` for resume-data flush, then let the Job Object terminate if hung.
- **Crash Recovery:** If the sidecar exits unexpectedly while open, Lumina restarts it with exponential backoff (capped) and reloads persisted torrents from state.
- **Tray Behavior:** When `OnWindowClosing` hides Lumina to tray, active `download`-mode torrents continue running; `stream`-mode active readers stop with playback.

---

## 6. Lumina Integration Points (Minimal Footprint)

| Existing Area | Planned Integration (Future Phase) |
|---|---|
| `Player/Mpv.cs` & `mpv.conf` | **No changes required.** `libmpv` already loads `http://127.0.0.1:...` with `demuxer-max-bytes=256MiB`. |
| `MainWindow.xaml.cs` | Pass loopback stream URL into existing `Play(url, item, keepQueue, with)`. Add magnet/`.torrent` drag-drop and file-association/open handling. |
| `ExternalPlayer.cs` | Works unchanged with the authenticated loopback stream URL (no custom headers needed). |
| `Library/Db.cs` (schema v14 → v15) | **Do not overload `media.path`** (`UNIQUE NOT NULL` local path). Add dedicated `torrents` and `torrent_files` tables to track info-hash, mode, state, save path, progress, and link to optional `media_id` once downloaded. |
| `Settings/Catalog.cs` & `AppSettings.cs` | Add a `Downloads / Torrents` settings category: download folder, stream cache limit, speed limits, DHT toggle, seeding policy, concurrent download limit. |
| `Network/` | Reuse existing `network.proxy` setting where applicable; create a dedicated `TorrentService` with a single `HttpClient` configured for loopback only (bypassing system proxy). |
| `AppPaths.cs` | Add helpers for `TorrentCacheDir`, `TorrentStateDir`, and default `TorrentDownloadsDir` (portable-mode aware). |

---

## 7. Dependencies, Licensing & Windows Packaging

### Dependencies
- **Sidecar (`nova-torrent.exe`):** Rust (stable, edition 2024), `librqbit 9.x` (`rust-tls`), `axum`/`hyper 1.x`, `tokio`, `serde`, `tower`. **Zero C++ / Boost / OpenSSL / vcpkg dependencies.**
- **Lumina (.NET 10):** No new heavy NuGet packages required (`System.Net.Http.Json` and `System.Text.Json` are built in).

### Licensing Analysis
- Lumina is **GPL-3.0-or-later** (`LICENSE`).
- `nova-torrent.exe` and its Rust crate tree (`librqbit`, `tokio`, `hyper`, `axum`, `serde`) are permissive (**MIT / Apache-2.0**), which are **fully compatible with GPL-3.0-or-later** as either a standalone process or combined release.
- No UnRAR (`stream-server`) or missing-license (`lt2http`) risks.
- **Required housekeeping:** Update `THIRD-PARTY-NOTICES.md` (currently stale — still references Garet font and omits `WebView2`, `NAudio`, `Vosk`) to document all bundled components and the new sidecar.

### Windows Packaging & Deployment
- Compile sidecar for `x86_64-pc-windows-msvc` with baseline x64 CPU target (**no `/arch:AVX2`**, avoiding the `stream-server` `0xC000001D` crash on older CPUs).
- Ship `nova-torrent.exe` alongside `NovaMedia.exe` in `scripts/package.ps1` and `installer/Lumina.iss` (per-user install, `PrivilegesRequired=lowest`, `MinVersion=10.0.17763`).
- Expected size overhead: modest (~10–20 MB compressed/static Rust binary vs. 62.6 MB for `TorrServer` or 132 MB for `dxbi-stremio`).

---

## 8. Implementation Roadmap (Small Phases)

1. **Phase 0 — Isolated PoC & Benchmark (Prerequisite: install `rustup` MSVC toolchain outside repo):** Build separate prototypes comparing `librqbit 9.1.0` standalone vs. `torrentplayer-swarm` (+ `librqbit` magnet resolver) on legally distributable torrents and a local seeder (startup, 50%/90%/25% seek latency, 4K bitrate, NTFS sparse behavior, RAM/CPU). Only fall back to `libtorrent 2.x` if both fail `< 1.5 s` seek targets.
2. **Phase 1 — Sidecar Core & Streaming API:** Loopback server, auth token, `Host` check, path sanitizer, `POST /v1/torrents`, RFC 9110 Range streamer, Win32 Job Object + stdin EOF shutdown.
3. **Phase 2 — Lumina Playback Integration:** `TorrentService`, lazy startup, magnet/`.torrent` open → file picker → `Play(streamUrl)` through `libmpv` and `ExternalPlayer`.
4. **Phase 3 — Persistent Download Manager:** `mode=download` vs `stream`, pause/resume/remove, original disk layout, SQLite v15 tables, Downloads UI view with progress/speed/ETA.
5. **Phase 4 — Settings, Cache & Polish:** `Downloads / Torrents` settings page, LRU stream cache eviction, speed/seeding limits, promote-stream-to-download, tray behavior, `THIRD-PARTY-NOTICES.md` update, Inno Setup packaging.

---

## 9. Risks & Unresolved Questions

| Risk / Question | Mitigation / Next Step |
|---|---|
| **`librqbit 9.x` lacks seek-cancel & deadlines** | Confirmed in source (`streaming.rs:247`, `live/mod.rs:1092`). Addressed by using `torrentplayer-swarm` for streaming playback; validate hybrid handoff in Phase 0. |
| **Duplicate storage when promoting stream → download** | `torrentplayer-swarm` uses append-only `pieces.dat` while full downloads use original folder layout; decide whether to assemble/export verified pieces directly to target files (zero re-download) without leaving duplicate data. |
| **`torrentplayer-net` extraction** | Trim or replace WireGuard-specific coupling inside `torrentplayer-swarm` when adapting for Lumina. |
| **No Rust toolchain on current dev host** | Install `rustup` (MSVC x64 target) before Phase 0 PoC can be compiled and benchmarked. |
| **Container metadata edge cases** (MKV Cues / MP4 `moov` at end of file) | Always prioritize head (`2 MiB`) + tail (`4 MiB`) immediately on stream start; verify seek behavior with `libmpv`. |
| **Windows Defender / SmartScreen false positives** on a new unsigned `.exe` | Monitor during testing; document exclusion or consider code signing in releases. |
| **ISP / proxy / VPN behavior** | Clarify whether BitTorrent traffic should ignore `network.proxy` or expose an explicit SOCKS5 proxy setting for torrents. |
| **Seeding default policy** | Decide UX default (e.g., stop seeding after download completes unless user enables seeding or sets a ratio cap). |
| **Subtitle auto-loading for torrents** | `libmpv` `sub-auto=fuzzy` only scans local dirs; decide whether to expose matching `.srt`/`.ass` files from the torrent via sidecar URLs (`sub-add`). |
