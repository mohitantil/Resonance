# Feature Design: One-Way Android → Windows Notification Mirroring

> **Branch:** `notifications` (reconciled after 5-persona Goldfish review)  
> **Baseline Rollback Anchor:** `pre-notifications-baseline` tag / `main` branch (`bfd4328`)  
> **Scope:** Strictly one-way, read-only notification mirroring from Android to Windows with zero external NuGet packages and zero notification persistence across app restarts.

---

## 1. Overview & Goals

DeviceSync currently synchronizes clipboard text and files bidirectionally over encrypted local WebSockets between paired devices. This feature adds **one-way notification mirroring (Android → Windows)** modeled on Windows Phone Link's read-only alert flow: when Android receives a message, email, or call notification while running in the foreground or background, Windows displays an active native bottom-right push popup banner and retains an ephemeral copyable entry in an in-app notification drawer until the Windows app closes.

### Goals
- **G1 — Seamless Read-Only Mirroring:** Deliver live Android notifications to connected Windows peers automatically over existing LAN or hotspot connections, even when both apps sit in the background.
- **G2 — Native Windows Banner Without New NuGet Dependencies:** Render active bottom-right push popups using built-in Windows Runtime (WinRT) Desktop Toasts tied to an Application User Model ID (`AUMID`, a Windows desktop identifier needed for unpackaged WinRT toasts) registered via an in-process Start Menu shortcut, with an automatic Windows Presentation Foundation (`WPF`) borderless bottom-right `ToastBannerWindow` fallback if WinRT is unindexed, blocked, or fails.
- **G3 — Zero Post-Exit Trace & Ephemeral Copyable Drawer:** Keep Windows notification entries strictly in memory (volatile RAM, never written to SQLite), displayable via a `🔔` header button opening a slide-over drawer with one-click copy-to-clipboard. On app exit (`MainWindow` close via `×`), wipe all RAM entries, clear the OS Action Center notification history for DeviceSync's AUMID, close any visible WPF fallback banners, and delete temporary extracted app icons.
- **G4 — Smart Filtering & User App Control:** Default to Messaging, Email, and Call notifications (including incoming calls that carry Android's ongoing-event flag), suppress chatty summary/progress alerts and self-notifications (except an explicit Settings test alert), coalesce burst edits, and let the user toggle per-app mirroring in Android Settings.
- **G5 — Strict Role Isolation & Cryptographic Peer Identity Pinning:** Only Android extracts/sends notifications; only authenticated Windows peers display them. Upgrade pairing security so devices pin persistent cryptographic identity keys and show verifiable fingerprints before trusting peers.
- **G6 — Atomic Rollback Safety:** Isolate all work on branch `notifications` off git tag `pre-notifications-baseline` (`bfd4328`). Code rollback is a single git reset/checkout on both devices.

### Non-Goals
- Interactive replies, Remote Input text boxes, mark-as-read buttons, notification action buttons, or Windows-to-Android dismissal sync (strictly read-only).
- Phone-call audio routing, dialer controls, SMS inbox sync, or inline full-size MMS photo rendering.
- Adding third-party Windows toast packages (`Microsoft.Toolkit.Uwp.Notifications`, `WindowsAppSDK`), running Windows PowerShell COM scripts blocked by Windows Defender Application Control (`WDAC`, corporate script-enforcement policy), or requesting restricted `QUERY_ALL_PACKAGES` permission on Android.
- Persisting notification text, titles, or notification history logs across restarts on Android or Windows.

---

## 2. User Experience & Critical User Journeys (CUJs)

### CUJ 1 — One-Time Setup, Restricted Settings & Device Fingerprint Verification
1. **Android Setup:** User opens Android Settings (`⚙`). Under **Notification Mirroring**, the screen shows permission status (`Disabled` / `Paused` / `Active`), this device's 12-character identity fingerprint (`XXXX-XXXX-XXXX`), a `Enable Mirroring` switch, a `Mirror all apps` switch, a `Mirrored Apps` picker button, and a `Send Test Notification` button.
   - Tapping `Allow Notification Access` opens `ACTION_NOTIFICATION_LISTENER_SETTINGS`.
   - On Android 13+, sideloaded APKs show *"Restricted setting"* grayed out until unlocked. A helper button **App Info (Unlock Restricted Settings)** opens the app's system details page directly (reminding the user to visit Notification Access first so the 3-dot *"Allow restricted settings"* menu appears).
   - Once granted, returning to the app immediately refreshes the badge to `Active` on lifecycle resume.
2. **Pairing & Key Verification:** On first connection with a new peer (inbound OR outbound), **both** Android and Windows display the incoming/remote peer's name, platform, and **12-character SHA-256 identity key fingerprint (`XXXX-XXXX-XXXX`)** alongside local Settings also displaying the device's own fingerprint so the user can visually confirm both match before tapping **Approve**.

### CUJ 2 — Live Background Push Banner & Copyable Windows Drawer
1. User is browsing on Windows (`WindowsAgent` running normally or minimized to taskbar).
2. Someone sends a WhatsApp message to the connected Android phone (screen unlocked or locked).
3. Android extracts `"Sender"` / `"Message body"` + sender app icon (sent once per app per WebSocket session), waits 300ms for rapid edit bursts, and sends an encrypted `"notification"` packet to Windows.
4. Windows displays a bottom-right Windows push alert (native WinRT toast if Start Menu shortcut is ready and notifications are allowed; otherwise the non-focus-stealing bottom-right `ToastBannerWindow`).
5. Simultaneously, Windows inserts the alert at the top of its RAM-only `Notifications` list and lights a subtle dot badge on the `🔔` button next to `⚙`. Opening `🔔` lets the user copy any alert's text cleanly without bouncing a duplicate clipboard packet back to the phone.

### CUJ 3 — Phone Dismissal vs. Drawer Retention & Clean Close
1. User reads or swipes away a notification on the phone while Windows stays connected.
2. Android removes any pending transmit debounce for that notification key, clears its content deduplication record so future messages on the same key aren't muted, and sends `"notification_dismissed"`.
3. Windows removes the active banner from Windows Action Center (`ToastNotificationManager.History.Remove`) and closes any open `ToastBannerWindow` matching that key, while **retaining** the alert inside the in-app `🔔` RAM drawer until the Windows app is closed.
4. Clicking `×` closes `MainWindow`, immediately shutting down the application (`ShutdownMode="OnMainWindowClose"`), clearing Action Center toasts, closing any active fallback banners, wiping RAM notification lists, and removing temporary disk icon cache files.

### CUJ 4 — App Filtering, Lock-Screen & Android 15+ OTP Behavior
- When the phone is locked, `DeviceSyncNotificationListener` continues reading posted alerts so banners still mirror like Phone Link, while strictly honoring `Notification.VISIBILITY_SECRET` by skipping secret alerts.
- On Android 15+, OS Sensitive Content Protection redacts One-Time Password (OTP) SMS notifications into system placeholder text (such as `"Sensitive notification content hidden"`). Rather than crashing or leaking hidden fields, DeviceSync detects known Android redaction markers and normalizes the mirrored body to `"Protected notification — view on phone"`.
- Tapping `Send Test Alert` in Android Settings fires an actual Android status-bar notification tagged with an internal `devicesync_test` extra so it runs cleanly through the real listener → extractor → encrypted WebSocket → Windows renderer pipeline.

---

## 3. System Architecture & Key Decisions

```mermaid
flowchart LR
    subgraph Android["Android (Sender-Only)"]
        NLS["DeviceSyncNotificationListener<br/>(Extract + 300ms Debounce + Dedup)"]
        EXT["NotificationExtractor<br/>(Pure Kotlin Filters & Parsing)"]
        SVC["SyncForegroundService<br/>(Server + Keepalive + Shared Trust)"]
        PCM["PeerClientManager<br/>(Client + Shared Trust)"]
        NLS --> EXT --> SVC
        SVC <--> PCM
    end

    subgraph Wire["AES-256-GCM WebSocket (Port 7777, Topology-Symmetric)"]
        PKT["notification (key, pkg, appName, title, text, iconBase64?, ts)<br/>notification_dismissed (key)"]
    end

    subgraph Windows["Windows (Receiver-Only)"]
        PS["PeerServer (Inbound)"]
        CE["ClipboardSyncEngine (Outbound)"]
        NE["NotificationEngine<br/>(RAM List, Local SHA-256 Tags, Toast Router)"]
        COM["ShellIntegration<br/>(In-Process COM Start Menu .lnk + AppUserModelID)"]
        FB["ToastBannerWindow<br/>(RAM-Only Non-Activating WPF Fallback)"]
        UI["MainWindow<br/>(🔔 Drawer + ⚙ Settings + Approval Overlay)"]
        PS --> NE
        CE --> NE
        NE --> COM
        NE --> FB
        NE --> UI
    end

    SVC -->|"platform == windows"| Wire
    PCM -->|"platform == windows"| Wire
    Wire --> PS
    Wire --> CE
```

### §1 Topology Symmetry & Thread Safety
- **Both Connection Directions Supported:** Whether Android dialed Windows (`PeerClientManager`) or Windows dialed Android (`PeerServer` ← / `ClipboardSyncEngine` →), Android routes notifications to every authenticated session whose verified peer platform equals `"windows"`, and never relays alerts to other Android devices (`Android ↔ Android`).
- **Per-Session WebSocket Write Serialization & Icon Tracking:** On Android Server (`ClientSession`), **every** `session.send(...)` call (clipboard, transfers, pong, notifications) locks `ClientSession.sendMutex`; `PeerClientManager` already locks writes via `SimpleWebSocketClient.sendMutex`. Each `ClientSession` and `PeerClientManager` connection keeps its own bounded `sentIconPackages` LRU set (max 50 package names, cleared on disconnect/re-key) so sibling or reconnected Windows sessions never miss an app icon.
- **No Head-of-Line Stalls & FGS Timeout Handling:** Android broadcast loops skip non-Windows/unapproved peers immediately and keep server-side WebSocket pings/watchdog active. `SyncForegroundService` overrides Android 15's `onTimeout()` on `dataSync` foreground services to tear down cleanly instead of crashing after 6 cumulative background hours, and `DeviceSyncNotificationListener.onListenerConnected()` safely starts/rebinds `SyncForegroundService` if mirroring is enabled.

### §2 Cryptographic Identity Pinning & Handshake Security (ECDSA P-256 + Signed Transcript)
Each installation creates one persistent **NIST P-256 (`secp256r1`)** ECDSA signing keypair in addition to its per-session ECDHE P-256 keypair:
- **Android Storage:** `StoragePreferences` stores Base64 SPKI public bytes + PKCS#8 private bytes inside `MODE_PRIVATE` `SharedPreferences` under synchronized initialization (`getOrCreateIdentityKeyPair()`), testable cleanly in JVM unit tests without `AndroidKeyStore` hardware dependencies.
- **Windows Storage:** `StorageSettings` stores the keypair under `%LOCALAPPDATA%\DeviceSync\identity.dat` encrypted for the current Windows user with native Win32 DPAPI (`CryptProtectData` / `CryptUnprotectData` P/Invoke to `crypt32.dll`, zero NuGet dependencies, isolated path override supported for tests), protecting private keys from portable `bin\Debug` folder wipes or read-only installs.
- **Cross-Platform Signature Wire Encoding:** Standard **RFC 3279 ASN.1 DER** (`SHA256withECDSA` in Android JCA; `DSASignatureFormat.Rfc3279DerSequence` in .NET `ECDsa`). Keys are exchanged as Base64 **X.509 SPKI DER** bytes and strictly validated as P-256 EC keys on import.
- **Fingerprint Formula:** First **12 uppercase hexadecimal characters** (grouped as `XXXX-XXXX-XXXX`) of `SHA-256(raw SPKI DER bytes)`. Both platforms hash raw decoded SPKI bytes (not Base64 characters) and render the identical 12-char code.
- **Signed Transcript:** Every `key_exchange` packet carries `{ type, pubKey, identityPubKey, keySig, deviceId, deviceName, platform }` (plus `"sessionToken"` and `"networkMode"` on server responses). Both sides sign UTF-8 bytes of:
  - Initiator / Client: `"devicesync-kx:v1:<deviceId>:<platform>:<identityPubKey>:<ephPubKey>"`
  - Responder / Server: `"devicesync-kx:v1:<deviceId>:<platform>:<identityPubKey>:<ephPubKey>:<networkMode>"`
- **Verification & Pre-Auth Order (Fail Closed):**
  1. Missing/empty/invalid `identityPubKey` or invalid `keySig` fails closed immediately (`1008 PolicyViolation` close). Older baseline builds lacking `keySig` are rejected rather than silently accepted.
  2. **Pre-Auth Split-Brain Fix:** Cryptographic verification of `keySig` and pinned `trusted_devices.identityKey` check MUST execute **before** disconnecting an existing outbound connection for split-brain tie-breaking, blocking unauthenticated LAN disconnect DoS.
  3. **DB Lookup & Platform Integrity:** Query `trusted_devices` by `deviceId`:
     - Pinned non-empty `identityKey` != incoming `identityPubKey` → fail closed (`WasRejectedByPeer = true`, `1008`).
     - Pinned non-`"unknown"` `platform` != incoming verified `platform` → fail closed (prevents spoofing `"android"`/`"windows"` roles).
     - No row OR legacy pre-upgrade row (`identityKey == ""`) → prompt the user asynchronously (never stalling the WebSocket `Receive` loop) displaying peer name, platform, and `XXXX-XXXX-XXXX` fingerprint. On approval, pin `deviceId, deviceName, platform, identityKey, approvedAt`. On decline/timeout, set `WasRejectedByPeer = true` / rejection cooldown so 6s/8s keepalive loops do not prompt-bomb the user.
  4. **File Encryption Enforcement:** Over Wi-Fi LAN (`!isHotspotMode`), HTTP file upload/download rejects unencrypted `X-Encryption-Mode: NONE` even if headers are tampered.

### §3 Minimal Wire Contracts & Privacy Sanitization
Keeping Windows display/cache hashes (`safeTag`, `safePkgTag`) local to Windows eliminates wire bloat and path-traversal risk:
- **`notification`** (Android → Windows, encrypted payload):
  - Required fields: `"type": "notification"`, `"key"` (`sbn.key` status-bar identifier), `"packageName"`, `"appName"`, `"title"`, `"text"`, `"timestamp"` (`sbn.postTime` epoch ms).
  - Optional field: `"iconBase64"` (included only the first time `packageName` sends in the active session; omitted once cached on that session; max 48×48 PNG ≤ 32 KB).
- **`notification_dismissed`** (Android → Windows, encrypted payload):
  - Fields: `"type": "notification_dismissed"`, `"key"`.
- **Android Inbound Rule:** If an authenticated Windows peer ever sends `"notification"` or `"notification_dismissed"`, Android safely logs and ignores the frame without breaking clipboard sync.
- **Windows Input & Frame Guards:** WebSocket text frames are capped (1 MB limit) before buffering. Windows locally computes `safeTag = First32HexChars(SHA256(key))` (well within WinRT's 64-char `Tag` limit) and `safePkgTag = First16HexChars(SHA256(packageName))` — no wire string can escape `%LOCALAPPDATA%\DeviceSync\icon_cache\`. All title/app/body strings are stripped of illegal XML 1.0 control characters (`U+0000`–`U+001F` except tab/newline) and unpaired UTF-16 surrogates prior to XML assembly.

### §4 Android Filtering Precedence & Extraction Pipeline
1. **Ordered Filtering Rules** (evaluated top-to-bottom in `NotificationExtractor`):
   1. Mirroring globally disabled (`!mirroringEnabled`) → **DROP**
   2. `packageName` in `blockedPackages` → **DROP**
   3. `FLAG_GROUP_SUMMARY` or `FLAG_LOCAL_ONLY` or `visibility == VISIBILITY_SECRET` → **DROP**
   4. `packageName == "com.example.devicesync"` and NOT marked `devicesync_test = true` → **DROP**
   5. `FLAG_ONGOING_EVENT` and NOT an incoming/active call (`CATEGORY_CALL`, `CATEGORY_MISSED_CALL`, or `CallStyle`) → **DROP**
   6. `mirrorAllApps == true` OR `packageName` in `allowedPackages` OR matches Default Eligibility → **ALLOW**
   7. Otherwise → **DROP**
   - *Default Eligibility:* Category in `{ CATEGORY_MESSAGE, CATEGORY_EMAIL, CATEGORY_CALL, CATEGORY_MISSED_CALL }`, template equals `MessagingStyle` or `CallStyle`, OR `packageName` in default chat/mail/dialer set (`com.whatsapp`, `com.whatsapp.w4b`, `org.telegram.messenger`, `org.thoughtcrime.securesms`, `com.Slack`, `com.microsoft.teams`, `com.discord`, `com.google.android.gm`, `com.google.android.apps.messaging`, `com.samsung.android.messaging`, `com.android.mms`, `com.android.dialer`, `com.google.android.dialer`, `com.samsung.android.dialer`).
2. **Text Extraction Cascade:**
   - First check `Notification.MessagingStyle` (`EXTRA_MESSAGES` / `EXTRA_CONVERSATION_TITLE`) → format newest sender/conversation cleanly into `title` (`"Group · Sender"` or `"Sender"`) and `text`.
   - Else fall back through `EXTRA_BIG_TEXT` → `EXTRA_TEXT` → `EXTRA_TEXT_LINES` → `tickerText`.
   - Normalize Android 15 OTP placeholder text (`"Sensitive notification content hidden"` / OS-redacted body) to `"Protected notification — view on phone"`.
3. **Burst Coalescing, Stale Suppression & Removal Race Safety:**
   - Track `listenerBoundAtMs` and ignore pre-existing shade items whose `postTime` precedes bind time (preventing reconnect alert floods).
   - Coalesce rapid updates per `sbn.key` with a **300ms** coroutine debounce; skip duplicate sends when `SHA256(title + "\u0000" + text)` matches the last transmitted hash for `sbn.key`.
   - When `onNotificationRemoved(sbn)` fires: cancel any pending `<300ms` debounce job first (suppressing `"notification_dismissed"` if that key never finished transmitting), delete the dedup entry for `sbn.key`, and transmit `"notification_dismissed"`.

### §5 Windows Desktop Toast Delivery, COM `.lnk`, & RAM-Only `🔔` Drawer
- **AUMID Registration (Zero-PowerShell WDAC-Safe COM):** At `App.OnStartup` (after single-instance mutex acquisition), `ShellIntegration` calls Win32 `SetCurrentProcessExplicitAppUserModelID("DeviceSync.WindowsAgent")` and invokes pure in-process C# COM (`IShellLinkW` + `IPropertyStore` setting `PKEY_AppUserModel_ID = "DeviceSync.WindowsAgent"` + `IPersistFile`) to create/update `%APPDATA%\Microsoft\Windows\Start Menu\Programs\DeviceSync.lnk` pointing to `ShellIntegration.ResolveLaunchSpec()`, extracting `app.ico` to `%LOCALAPPDATA%\DeviceSync\app.ico` so Windows displays DeviceSync's real icon cleanly.
- **Dual-Path Popup Router:**
  - If `NotificationsEnabled` is off in Windows Settings (`StorageSettings`), skip popup pop-ups while still updating/respecting silent state cleanly (or skip display completely as configured).
  - Verify `aumidReady`, `notifier.Setting == NotificationSetting.Enabled`, and that the `.lnk` wasn't freshly created within the last 3 seconds (Shell Explorer indexing lag window). If all pass, construct `ToastGeneric` XML (app icon file URI from `%LOCALAPPDATA%\DeviceSync\icon_cache\<safePkgTag>.png` capped at 50 cached files, app attribution, title, body, silent/standard audio) and call `ToastNotifier.Show(toast)` with `Tag = safeTag` and `Group = "devicesync"`; attach `toast.Failed` to trigger WPF fallback if OS dispatch rejects asynchronously.
  - Otherwise show a compact dark Catppuccin Mocha WPF `ToastBannerWindow` (`ShowActivated="False"`, `WS_EX_NOACTIVATE`, `Topmost="True"`, bottom-right work area stacking) rendering the PNG icon straight from memory (`BitmapImage` on `byte[]`) with zero disk I/O and auto-closing after 5 seconds.
- **Unpackaged Dismissal & Clean Exit Wipe:**
  - On `"notification_dismissed"`: call the **3-argument** unpackaged overload `ToastNotificationManager.History.Remove(safeTag, "devicesync", "DeviceSync.WindowsAgent")` (the 2-arg overload throws `COMException` on unpackaged apps) and close any active `ToastBannerWindow` holding that `key`; retain the item in the in-app `🔔` RAM drawer.
  - On `MainWindow.Closed` and `App.OnExit` (enforced via `ShutdownMode="OnMainWindowClose"` in `App.xaml`): close all open `ToastBannerWindow` instances, clear RAM notification items, call `ToastNotificationManager.History.Clear("DeviceSync.WindowsAgent")`, and delete `%LOCALAPPDATA%\DeviceSync\icon_cache\` (catching `IOException` quietly).
- **Drawer & Echo-Safe Copy:** In `MainWindow.xaml`, place `🔔` (with unread dot indicator) alongside `⚙` in a right-aligned header `StackPanel`. Clicking `🔔` opens `NotificationsOverlay` (Clear All / Close + per-card **Copy** button). Copying calls `ClipboardSyncEngine.CopyToClipboardSafely(text)` which wraps `SetClipboardWithRetry(text)` and updates `_lastClipboardContent` only after a successful write so Windows never echoes a copied notification back to Android.

### §6 Rollout, Schema Migrations & Verification Strategy
- **Database Forward Upgrades (Non-Destructive):**
  - Android Room `v3 → v4` (`MIGRATION_3_4`): two separate `ALTER TABLE` statements adding `platform TEXT NOT NULL DEFAULT 'unknown'` and `identityKey TEXT NOT NULL DEFAULT ''`, switching `SyncDatabase` builder to `.addMigrations(MIGRATION_3_4)` + `.fallbackToDestructiveMigrationOnDowngrade(true)`. Keep `TrustedDeviceDao.countById` and add `getById(deviceId)`.
  - Windows SQLite (`ClipboardDatabase.cs`): include `identityKey TEXT NOT NULL DEFAULT ''` in `CREATE TABLE IF NOT EXISTS trusted_devices`, inspect `PRAGMA table_info(trusted_devices)` before running idempotent `ALTER TABLE`, and replace `INSERT OR REPLACE` inside `AddTrustedDevice` with `ON CONFLICT(deviceId) DO UPDATE` so existing non-empty `identityKey` / `platform` values are never clobbered.
- **Honest Baseline Rollback (`notifications` → `pre-notifications-baseline`):**
  - Revert **both** Android and Windows together (`git checkout pre-notifications-baseline` or `git reset --hard pre-notifications-baseline`).
  - Forward upgrade (`v3 → v4`) preserves all paired devices and history. Downgrading Windows back to `bfd4328` preserves Windows `sync_database.db` cleanly; downgrading the Android APK back to Room `v3` (`bfd4328`) triggers Room's fallback-to-destructive wipe (recreating Android's local Room cache cleanly without crashing).

---

## Detailed Plan

### Scope & Concrete Deliverables
All 14 items below stay confined to notification mirroring, identity pinning, and their corresponding test harnesses on branch `notifications`.

| # | Target File(s) | Exact Responsibility & Contracts |
|---|---|---|
| 1 | `android/.../data/TrustedDevice.kt` **(Modify)** | Add `@ColumnInfo(defaultValue = "unknown") val platform: String = "unknown"` and `@ColumnInfo(defaultValue = "") val identityKey: String = ""`. |
| 2 | `android/.../data/TrustedDeviceDao.kt`, `SyncDatabase.kt` **(Modify)** | Keep `countById(deviceId)`; add `suspend fun getById(deviceId: String): TrustedDevice?`. Bump Room `version = 4`, export `MIGRATION_3_4` (`ALTER TABLE trusted_devices ADD COLUMN platform TEXT NOT NULL DEFAULT 'unknown';` and `ALTER TABLE trusted_devices ADD COLUMN identityKey TEXT NOT NULL DEFAULT '';`), add `.addMigrations(MIGRATION_3_4)` and `.fallbackToDestructiveMigrationOnDowngrade(true)`. |
| 3 | `android/.../data/StoragePreferences.kt` **(Modify)** | Thread-safe `getOrCreateIdentityKeyPair(): Pair<String, String>` (Base64 SPKI + PKCS#8 in `SharedPreferences`), `getOwnIdentityFingerprint()`, `mirroringEnabled` (default `true`), `mirrorAllApps` (default `false`), `allowedMirrorPackages`, `blockedMirrorPackages`, `recentlySeenMirrorPackages`. |
| 4 | `android/.../crypto/SessionCrypto.kt` **(Modify)** | Static/companion P-256 ECDSA helpers (`generateIdentityKeyPair()`, `signTranscript(privateKeyB64, transcript)`, `verifyTranscript(spkiB64, transcript, sigB64)` using RFC 3279 `"SHA256withECDSA"` with fail-closed curve/SPKI validation, `computeIdentityFingerprint(spkiB64)` returning 12-hex `XXXX-XXXX-XXXX` of raw SHA-256(SPKI bytes), `buildKeyExchangeTranscript(...)`, `sha256Hex(...)`). |
| 5 | `android/.../crypto/PeerTrustEvaluator.kt` **(Create)**, `SyncForegroundService.kt`, `PeerClientManager.kt` **(Modify)** | Shared `PeerTrustEvaluator` handling `keySig` verification, platform consistency, and legacy `v3` / unpinned approval decision cleanly across both Server & Client. Fix pre-auth split-brain order; add `ClientSession.sendMutex` across all `session.send` sites + `sentIconPackages` LRU per session & per `PeerClientManager`; handle `Service.onTimeout()` cleanly; ignore inbound notification frames; add `sendNotificationToWindowsPeers(payloadProvider)` & `sendNotificationDismissedToWindowsPeers(key)` + HTTP `!isHotspotMode` encryption guard + keepalive rejection cooldown + async approval timeout separation; `ConnectionRequest` updated with `platform` & `fingerprint`. |
| 6 | `android/.../notifications/NotificationExtractor.kt` **(Create)** | Pure-Kotlin `NotificationInput` + `MirroredNotificationPayload` models; 7-step precedence filter (`CATEGORY_CALL` / `CallStyle` exempted from `FLAG_ONGOING_EVENT`, `devicesync_test` exempted from self-package block); API-guarded parsing helper; MessagingStyle/Email/OTP text normalization; SHA-256 content hash; static/unit-testable package default set & extraction helpers. |
| 7 | `android/.../notifications/DeviceSyncNotificationListener.kt` **(Create)** | `NotificationListenerService` subclass: `onListenerConnected()` resets stale-bind timestamp & safely starts `SyncForegroundService`; `onListenerDisconnected()` triggers gated `requestRebind()` when enabled; `onNotificationPosted()` debounces 300ms per `sbn.key`, renders 48×48 PNG `iconBase64` with `NameNotFoundException` fallback, deduplicates by SHA-256 hash; `onNotificationRemoved()` cancels pending debounce, deletes dedup entry, sends `"notification_dismissed"`; includes `sendTestNotification(context)`. |
| 8 | `android/app/src/main/AndroidManifest.xml` **(Modify)** | Register `DeviceSyncNotificationListener` `<service>` (`android:exported="true"`, `BIND_NOTIFICATION_LISTENER_SERVICE` permission, `NotificationListenerService` intent-filter, label) and top-level `<queries><intent>ACTION_MAIN + CATEGORY_LAUNCHER</intent></queries>`. |
| 9 | `android/.../ui/viewmodel/SyncViewModel.kt`, `ui/screen/SyncScreen.kt`, `ui/components/SyncComponents.kt` **(Modify)** | Expose `isNotificationAccessGranted`, `ownIdentityFingerprint`, `mirroringEnabled`, `mirrorAllApps`, `mirrorableApps` (loaded on `Dispatchers.IO`), `refreshNotificationStatus()`, `openNotificationAccessSettings()`, `openAppInfoRestrictedSettings()`, `toggleAppMirroring()`, `sendTestMirrorNotification()`. Add `ON_RESUME` listener refresh, fingerprint in pairing dialog + Settings card, `"Mirrored Apps"` bottom sheet, and `"Send Test Alert"` action inside scrollable Settings dialog. |
| 10 | `windows/WindowsAgent/StorageSettings.cs`, `ClipboardDatabase.cs` **(Modify)** | Add `AppDataDirectory` path support (overrideable in tests), DPAPI-protected `%LOCALAPPDATA%\DeviceSync\identity.dat` (`CryptProtectData`/`CryptUnprotectData`), `GetOrCreateIdentityKeyPair()`, `GetOwnIdentityFingerprint()`, `NotificationsEnabled` preference in `notifications_enabled.txt`. Update `ClipboardDatabase.cs` DDL, `PRAGMA table_info` additive migration, `TrustedDeviceEntry.IdentityKey`, `GetTrustedDevice(string)`, and non-clobbering `ON CONFLICT(deviceId) DO UPDATE` in `AddTrustedDevice(..., identityKey = "")`. |
| 11 | `windows/WindowsAgent/SessionCrypto.cs`, `PeerTrustEvaluator.cs` **(Create)**, `PeerServer.cs`, `ClipboardSyncEngine.cs`, `FileDownloader.cs`, `NetworkMonitor.cs`, `TransferQueue.cs` **(Modify)** | `SessionCrypto.cs`: ASN.1 DER (`Rfc3279DerSequence`) ECDSA helpers matching Android + 12-hex `XXXX-XXXX-XXXX` fingerprint + transcript builder + `Sha256Hex`. Shared `PeerTrustEvaluator` for `PeerServer` & `ClipboardSyncEngine` verifying `keySig` **before** split-brain tie-breaking, adding `ApprovalRequested`/`ApprovalCancelled` events + `IsAuthenticated` on `ClipboardSyncEngine`, async non-blocking approval dispatch, `WasRejectedByPeer` cooldown on decline/mismatch, `CopyToClipboardSafely(string)` reusing `SetClipboardWithRetry`, 1 MB WebSocket frame cap, inbound `"notification"` / `"notification_dismissed"` event routing (gated on `peerPlatform == "android"` & authenticated), and `!IsHotspotMode` HTTP download encryption guard in `FileDownloader.cs`. |
| 12 | `windows/WindowsAgent/ShellIntegration.cs`, `NotificationEngine.cs` **(Create)**, `ToastBannerWindow.xaml(.cs)` **(Create)**, `MainWindow.xaml(.cs)`, `App.xaml(.cs)` **(Modify)** | Expose `internal static ResolveLaunchSpec(string? currentExeOverride, string? entryDllOverride)`, implement in-process COM `.lnk` creation + `SetCurrentProcessExplicitAppUserModelID("DeviceSync.WindowsAgent")` + `app.ico` extraction. Implement `NotificationEngine` (thread-safe RAM list capped at 50, XML 1.0 sanitization + size-checked `icon_cache\` LRU max 50, local SHA-256 `safeTag`/`safePkgTag`, dual WinRT + Explorer warmup / `toast.Failed` `ToastBannerWindow` router, 3-arg `History.Remove`, `ClearOnExit()`, headless `INotificationPresenter` test seam). Add `ShutdownMode="OnMainWindowClose"` (`App.xaml`), startup AUMID check & exit cleanup (`App.xaml.cs`), `🔔` header `StackPanel`, `NotificationsOverlay` card list with echo-safe Copy button, Settings notification toggle + own fingerprint, and queued non-overwriting `_pendingApproval` handler (`MainWindow.xaml(.cs)`). |
| 13 | `windows/WindowsAgent.Verify/Program.cs` **(Modify)** | Migrate existing Tests #2–#9 to P-256 ECDSA signed `key_exchange`, distinct peer device IDs for Android vs Windows, and approval handlers; add comprehensive verification tests covering ECDSA DER roundtrip/mismatch/fingerprint equivalence, `PRAGMA` migration & non-clobber `ON CONFLICT`, pre-auth split-brain rejection, outbound approval pinning/cooldown, XML 1.0 sanitization, `safeTag`/`safePkgTag` bounds, 50-item cap, `ClearOnExit()` RAM+cache wipe, and `ResolveLaunchSpec` test seam. |
| 14 | `android/app/src/test/java/com/example/devicesync/...` **(Create)** | JVM `testDebugUnitTest` unit suites covering `SessionCrypto` DER signing/verify/cross-platform vector/tamper detection/fingerprint, `NotificationExtractor` 7-step precedence (`CATEGORY_CALL` ongoing exemption, `VISIBILITY_SECRET`, `GROUP_SUMMARY`, `devicesync_test` tag, blocked > mirrorAll precedence), MessagingStyle/Email/OTP redaction normalization, debounce/removal race suppression, and `MIGRATION_3_4` schema SQL invariants. |
