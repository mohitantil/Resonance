# Multi-Device Expansion Plan (Android ↔ Android & Windows ↔ Windows)

## 1. Goals & Invariants
- **Strict Backward Compatibility:** Zero regressions to the existing **Android ↔ Windows** connection network, trusted-device pairing, ECDH + AES-256-GCM Wi-Fi E2EE, fast unencrypted Hotspot transfers (up to 5 GB chunked streaming), clipboard history sync, Android Share Sheet, or Windows right-click Send-To integration.
- **Scope:** Clipboard sync + bidirectional file sharing (including large files up to 5 GB) only, using the existing Resonance wire protocol (`v2.0` + additive peer metadata).
- **Symmetric Capabilities:** Every Android APK and every Windows Agent binary contains **both** the Server role and Client role, because any device pair can enter as Host or Peer depending on user behavior and network topology (hotspot host vs Wi-Fi client).
- **Fault Tolerance & Background Persistence:** Connections, UDP discovery/pinging, and WebSocket heartbeats remain active in the background (`SyncForegroundService` with `START_STICKY` on Android; background monitor + tray/window loop on Windows) until the app is explicitly shut down or the user manually disconnects/revokes access.

---

## 2. Protocol & Wire Compatibility

All peers continue to use TCP port `7777` (signaling HTTP + WebSocket `/sync`, `/transfer/{token}`, `/upload`, `/transfers`, `/hello`, `/transfer/failed`) and UDP port `7777` (`devicesync_ping` / `devicesync_pong`).

### Additive Discovery & Handshake Fields
To support dynamic peer-to-peer role selection without breaking legacy Windows ↔ Android clients:
1. **`GET /hello` and `devicesync_pong` JSON** add optional fields:
   - `"platform"`: `"android"` | `"windows"`
   - `"deviceId"`: persistent per-install UUID
   - `"roleHint"`: `"hotspot_host"` | `"wifi_peer"`
   Legacy Android ↔ Windows builds ignore unknown JSON keys cleanly.
2. **`key_exchange` WebSocket frame** adds optional `"platform"` and `"initiatorRole"` fields.

---

## 3. Runtime Role Determination (Dynamic & Fault-Tolerant)

Every device runs:
- **Always-on Server listener** on TCP `7777` + UDP `7777` (on Android: Ktor/Netty in `SyncForegroundService`; on Windows: user-mode `TcpListener` on `0.0.0.0:7777` using HTTP/1.1 router + `WebSocket.CreateFromStream(..., isServer: true)` so **no administrator privileges or `netsh urlacl`** are required).
- **Background Client monitor** capable of discovering peers and opening outbound WebSocket + HTTP transfers.

### Role Resolution Rules
1. **Hotspot Topology (Android ↔ Android or Android ↔ Windows):**
   - Hotspot creator always acts as **Server** (owns the DHCP gateway IP `192.168.43.1` / `192.168.137.1` / subnet `.1`); joined peer acts as **Client** and connects to the gateway.
2. **Same Wi-Fi LAN — Manual Selection (Picker UI):**
   - User taps a peer in **"Discover Available Devices"** -> initiating device assumes **Client**, selected peer assumes **Server**.
3. **Same Wi-Fi LAN — Automatic / Reconnect (Trusted Peers):**
   - Before dialing a peer `P` automatically, compare deterministic tie-breaker `(localDeviceId < peerDeviceId)`:
     - Smaller `deviceId` acts as **Client** (initiates outbound WS to peer's `:7777`);
     - Larger `deviceId` waits passively as **Server** (falls back to active Client dial after a backoff grace window if the peer wasn't reachable, preventing deadlock if one side restarted).
4. **Dual-Connection / Split-Brain Race Guard:**
   - If Peer A and Peer B connect to each other simultaneously (both Client and Server sessions active for the same `peerDeviceId`), the tie-breaker deterministically keeps the session initiated by `min(deviceIdA, deviceIdB)` and gracefully closes the redundant socket (`1000 NormalClosure`, without marking `WasRejectedByPeer`).

---

## 4. Platform Architecture

### 4.1 Android ↔ Android (`android/`)
- **Server side (Existing + Generalized):**
  - `SyncForegroundService` continues hosting Ktor/Netty on `:7777`, handling `/hello`, `/sync`, `/transfers`, `/transfer/{token}`, `/upload`, `/transfer/failed`, `TrustedDeviceDao`, and `FileTransferManager`.
  - Allow inbound peers with `"platform": "android"` seamlessly alongside `"windows"` (UI & notifications display the peer's custom device name instead of hardcoding `"Windows"`).
- **Client side (New `PeerClientManager.kt` inside `SyncForegroundService`):**
  - Uses lightweight outbound HTTP/WebSocket client (OkHttp / Ktor Client CIO or pure JDK `HttpURLConnection` + minimal RFC 6455 WebSocket client / Ktor `ktor-client-cio` matching `ktor 3.1.3`) running inside `SyncForegroundService`'s `serviceScope` (`Dispatchers.IO`).
  - **Discovery & Pinging Loop:** Background coroutine scans gateway + UDP broadcast (`devicesync_ping`) when idle/disconnected, respects `manuallyDisconnectedPeers` and `rejectedPeers`, auto-reconnects to trusted peers unless explicitly paused/revoked, and runs 30s WebSocket heartbeat + 75s stale-socket cleanup.
  - **Bidirectional Clipboard & File Transfer:**
    - When acting as **Server**, uses existing `sendEncryptedToAllClients` / `FileTransferManager` + `/transfer/{token}` + `/upload`.
    - When acting as **Client**, sends encrypted clipboard/file metadata over the outbound WebSocket, downloads offered files from `http://<serverIp>:7777/transfer/{token}` (with retry + `.part` atomic commit + AES-GCM decryption if `!isHotspot`), and streams shared local files to `POST http://<serverIp>:7777/upload` in 64 KB chunks with progress throttling & foreground notification updates.

### 4.2 Windows ↔ Windows (`windows/WindowsAgent/`)
- **Client side (Existing `NetworkMonitor` + `ClipboardSyncEngine` + `FileUploader` + `FileDownloader` + `TransferQueue`):**
  - Generalized so it recognizes peers of either `"android"` or `"windows"` platform from `/hello` and UDP `devicesync_pong`.
  - Keeps existing 6s background probe loop, Direct IP connect, Available Devices picker, 30s heartbeat, 75s half-open socket watchdog, `.part` Defender-retry atomic move, and 5 GB streaming.
- **Server side (New `PeerServer.cs` in `WindowsAgent`):**
  - Runs on background `Task` using `TcpListener(IPAddress.Any, 7777)` (no admin rights needed):
    - `GET /hello`: returns JSON status, `DisplayName`, `deviceId`, `platform: "windows"`, `networkMode`.
    - `GET /sync` (HTTP 101 Upgrade via `WebSocket.CreateFromStream`): performs `key_exchange` using `SessionCrypto`, checks local trusted-device store (SQLite `trusted_devices` table in `ClipboardDatabase`) or prompts user via WPF approval overlay, emits/receives encrypted clipboard and `files_available` frames, updates `_lastReceiveTick`, handles heartbeats, and closes cleanly on revocation.
    - `GET /transfer/{token}`: streams queued outbound files in 64 KB chunks (plaintext on hotspot/direct trusted when negotiated, AES-256-GCM chunked on Wi-Fi E2EE) with progress reporting into `TransferQueue`.
    - `POST /upload`: streams inbound files into `DownloadFolder\<name>.part` with Defender-safe retry move, size bounds check (5 GB), and inserts into `ClipboardDatabase` transfers table.

---

## 5. Fault Tolerance, Persistence & Revocation Semantics
- **Background Lifetime:**
  - Android: `SyncForegroundService` (`START_STICKY`) owns both Server & Client loops, surviving UI backgrounding/closure until explicit "Stop Service" or OS force-stop.
  - Windows: Background monitor + `PeerServer` stay active across minimize/close-to-tray (or until app exit), continuing UDP responder and heartbeat/reconnect loops.
- **Consistent Connection State:**
  - **30s Heartbeat + 75s Receive Watchdog:** Detects silent Wi-Fi/hotspot drops on both Server and Client sides and immediately cleans up dead sockets so auto-reconnect recovers automatically.
  - **Manual Disconnect / Revoke Guard:**
    - Tapping **Disconnect** sets an in-memory `manuallyDisconnected` state per peer until user taps Connect again or network changes.
    - Tapping **Revoke** deletes from trusted DB, immediately closes active WebSocket/HTTP sessions for that `deviceId`, and requires fresh user approval on future connections.
- **Duplicate Prevention:**
  - Role tie-breaker + `SessionToken` uniqueness + `lastProgrammaticClip` / `_lastClipboardContent` guards prevent infinite clipboard echo loops across any Android-Android, Windows-Windows, or Android-Windows pair.

---

## 6. Phased Implementation Plan (`Expansion-to-multi-devices`)
1. **Phase 1 — Shared Discovery, Identity & Role Negotiation:**
   - Ensure persistent `deviceId` on Android (`StoragePreferences`), expose `"platform"` and `"deviceId"` in `/hello`, `devicesync_pong`, and `key_exchange` on both platforms, and add deterministic tie-breaker + manual peer picker connection support.
2. **Phase 2 — Windows Server Role (`PeerServer.cs` + Trusted Devices SQLite):**
   - Add non-admin `TcpListener` HTTP/WebSocket server on Windows `:7777` + `TrustedDevice` table in `ClipboardDatabase.cs` + approval prompt & Available Devices picker in `MainWindow`.
3. **Phase 3 — Android Client Role (`PeerClientManager.kt`):**
   - Add outbound WebSocket + streaming HTTP upload/download client inside `SyncForegroundService` + tap-to-connect in Android's Available Devices dialog + manual disconnect/reconnect controls.
4. **Phase 4 — Fault Tolerance & Mixed-Fleet Verification:**
   - Test Android ↔ Windows (legacy untouched), Android ↔ Android (hotspot & Wi-Fi), Windows ↔ Windows (Wi-Fi), background persistence, simultaneous dial tie-breaker, revocation, and 5 GB large-file streaming paths.
