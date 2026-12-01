# Drift Report — Android → Windows Notification Mirroring

- **Design Document:** [`docs/designs/android-to-windows-notification-mirroring.md`](file:///d:/softwares/SyncDevice/docs/designs/android-to-windows-notification-mirroring.md)
- **Evaluated Commit / Branch:** `notifications` at baseline `bfd4328` (tag `pre-notifications-baseline`)
- **Report Type:** Baseline Pre-Implementation Drift Check (`/egm-drift-report`)

---

## Executive Summary

At commit `bfd4328`, the repository reflects the clean pre-notifications symmetric clipboard/file-sync baseline (`pre-notifications-baseline`). As expected prior to implementation, **none of the notification mirroring components or ECDSA identity-pinning enhancements are present yet** in application code. Existing symmetric peer transport and pairing UI provide the structural hooks referenced by the design doc, with specific security, schema, and lifecycle gaps documented below so implementation closes every item cleanly.

---

## Aligned Baseline Foundations (Verified Present at `bfd4328`)

1. **Symmetric Peer Topology:** Both Android (`SyncForegroundService` server + `PeerClientManager` client) and Windows (`PeerServer` + `ClipboardSyncEngine`) implement port-`7777` AES-256-GCM WebSockets with platform metadata exchange.
2. **WDAC-Aware Launch Resolver:** [`ShellIntegration.ResolveLaunchSpec()`](file:///d:/softwares/SyncDevice/windows/WindowsAgent/ShellIntegration.cs#L27-L49) already detects portable `dotnet.exe` + `WindowsAgent.dll` vs apphost `.exe` execution (currently `private static`).
3. **Clipboard Echo Guard Base:** `ClipboardSyncEngine` maintains `_lastClipboardContent` and `SetClipboardWithRetry()`, providing the primitive needed for notification drawer copy without echo.
4. **Target Framework Ready for WinRT:** `WindowsAgent.csproj` targets `net9.0-windows10.0.19041.0` with zero external toast dependencies.

---

## Detailed Drift Findings (Baseline vs. Design)

### 1. Missing Features (Not Yet Implemented)
- **Android Notification Capture & Filtering:** `NotificationExtractor.kt` and `DeviceSyncNotificationListener.kt` do not exist. [`AndroidManifest.xml`](file:///d:/softwares/SyncDevice/android/app/src/main/AndroidManifest.xml) has no `BIND_NOTIFICATION_LISTENER_SERVICE` `<service>` declaration and no `<queries>` element for `MAIN`/`LAUNCHER` app discovery.
- **Android Settings & App Picker UI:** `SyncViewModel.kt`, `ui/screen/SyncScreen.kt`, and `ui/components/SyncComponents.kt` lack notification access status tracking, `ON_RESUME` listener checks, `"Mirrored Apps"` picker UI, `"Send Test Notification"`, and device identity fingerprint rendering.
- **Windows Notification Engine & Fallbacks:** `NotificationEngine.cs` and `ToastBannerWindow.xaml(.cs)` do not exist. [`ShellIntegration.cs`](file:///d:/softwares/SyncDevice/windows/WindowsAgent/ShellIntegration.cs#L55-L102) has no Start Menu AUMID shortcut registration and still uses PowerShell COM for `SendTo` shortcuts.
- **Windows Drawer UI (`🔔`) & Settings Controls:** [`MainWindow.xaml`](file:///d:/softwares/SyncDevice/windows/WindowsAgent/MainWindow.xaml) has only the `⚙` Settings button in its header, no `🔔` button, no `NotificationsOverlay`, no Windows `NotificationsEnabled` toggle in [`StorageSettings.cs`](file:///d:/softwares/SyncDevice/windows/WindowsAgent/StorageSettings.cs), and no identity fingerprint display.
- **Symmetric Wire Delivery (`notification` / `notification_dismissed`):** Neither Android (`SyncForegroundService.kt`, `PeerClientManager.kt`) nor Windows (`PeerServer.cs`, `ClipboardSyncEngine.cs`) emits or handles notification packet types or per-session `sentIconPackages` caches.

### 2. Incomplete Models & Database Schema Divergence
- **Android Room Schema (`v3` vs `v4`):** [`TrustedDevice.kt`](file:///d:/softwares/SyncDevice/android/app/src/main/java/com/example/devicesync/data/TrustedDevice.kt) only defines 3 columns (`deviceId`, `deviceName`, `approvedAt`), omitting `platform` and `identityKey`. [`SyncDatabase.kt`](file:///d:/softwares/SyncDevice/android/app/src/main/java/com/example/devicesync/data/SyncDatabase.kt#L8-L27) is at `version = 3`, lacks `MIGRATION_3_4`, and uses blanket `.fallbackToDestructiveMigration(true)` instead of `.fallbackToDestructiveMigrationOnDowngrade(true)`. [`TrustedDeviceDao.kt`](file:///d:/softwares/SyncDevice/android/app/src/main/java/com/example/devicesync/data/TrustedDeviceDao.kt) lacks `getById(deviceId)`.
- **Windows SQLite `trusted_devices` (`identityKey` Missing):** [`ClipboardDatabase.cs`](file:///d:/softwares/SyncDevice/windows/WindowsAgent/ClipboardDatabase.cs) already has 4 columns (`deviceId`, `deviceName`, `platform`, `approvedAt`), missing `identityKey`, `PRAGMA table_info` migration check, `GetTrustedDevice(string)`, and non-clobbering `ON CONFLICT DO UPDATE` (currently uses `INSERT OR REPLACE`).

### 3. Security, Concurrency & Lifecycle Gaps
- **Missing Persistent ECDSA Identity Keys & Signed `key_exchange`:** Neither `SessionCrypto.kt`/`StoragePreferences.kt` nor `SessionCrypto.cs`/`StorageSettings.cs` persists an ECDSA P-256 identity keypair or signs/verifies RFC 3279 DER `keySig` transcripts (`devicesync-kx:v1:...`).
- **Blind Outbound Auto-Trust & Pre-Auth Split-Brain:** Outbound clients (`PeerClientManager.kt`, `ClipboardSyncEngine.cs`) blindly insert connected peers into `trusted_devices` without verifying identity keys or raising user approval prompts (`ClipboardSyncEngine` lacks an `ApprovalRequested` event). Both server handlers (`SyncForegroundService.kt`, `PeerServer.cs`) execute split-brain disconnection *before* trust/signature checks.
- **Window & Process Lifecycle Drift:** [`App.xaml`](file:///d:/softwares/SyncDevice/windows/WindowsAgent/App.xaml#L1-L9) uses default `ShutdownMode` (`OnLastWindowClose`) rather than `ShutdownMode="OnMainWindowClose"`, and [`App.xaml.cs`](file:///d:/softwares/SyncDevice/windows/WindowsAgent/App.xaml.cs#L30-L87) has no startup AUMID initialization and no exit Action Center / `icon_cache\` cleanup. [`SyncForegroundService.kt`](file:///d:/softwares/SyncDevice/android/app/src/main/java/com/example/devicesync/SyncForegroundService.kt) lacks `Service.onTimeout()` handling for Android 15 `dataSync` caps and lacks shared locking across all `ClientSession` `send(...)` calls (`pong` currently unlocked).
- **Single-Slot Windows Approval Race & Stale Keepalive Retries:** `MainWindow._pendingApproval` lacks superseding cleanup on overlapping prompts, and local decline/key-mismatch does not set `WasRejectedByPeer` cooldown to suppress 6s/8s keepalive reconnect loops.

### 4. Verification & Test Suite Gaps
- **`WindowsAgent.Verify` Baseline Fixtures:** Existing `WindowsAgent.Verify/Program.cs` tests (#2–#9) construct unsigned `key_exchange` packets and seed `trusted_devices` without `identityKey`; they must be migrated alongside adding unit tests for ECDSA DER, fingerprint equivalence, `NotificationEngine`, `ShellIntegration.ResolveLaunchSpec`, and exit cleanup.
- **Android Unit Tests:** No notification extractor or ECDSA verification JVM unit tests exist yet in `android/app/src/test/java/com/example/devicesync/`.
