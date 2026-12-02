# Post-Implementation Drift Report — Android → Windows Notification Mirroring

- **Design Document:** [`docs/designs/android-to-windows-notification-mirroring.md`](file:///d:/softwares/SyncDevice/docs/designs/android-to-windows-notification-mirroring.md)
- **Evaluated State:** `notifications` branch post-implementation + post-Goldfish review fixes (relative to baseline tag `pre-notifications-baseline` @ `bfd4328`)
- **Report Type:** Post-Implementation Final Verification (`/egm-drift-report`)

---

## Executive Summary

**Zero functional or security drift remains** between [`android-to-windows-notification-mirroring.md`](file:///d:/softwares/SyncDevice/docs/designs/android-to-windows-notification-mirroring.md) and the workspace implementation across all 14 deliverable groups.

All gaps surfaced during the post-implementation Goldfish audit (`f8f25422` Drift Verifier & `a63dcea5` Code Reviewer) were remediated and verified cleanly against compiled builds and automated tests:
1. Added `[PreserveSig]` (`int` HRESULT) across all `IPropertyStore` COM methods in [`ShellIntegration.cs`](file:///d:/softwares/SyncDevice/windows/WindowsAgent/ShellIntegration.cs) and refreshed `StartMenuShortcutCreatedUtc` on rewritten `.lnk` files.
2. Converted `MainWindow` `_pendingApproval` handling to a queued non-overwriting prompt pipeline with `ApprovalCancelled` cleanup on socket teardown/timeout, and paused background reconnect loops (`NetworkMonitor` / `SyncForegroundService`) while approvals are active.
3. Bound per-connection epoch / socket-instance guards across `PeerClientManager` and `ClipboardSyncEngine`, hardened `networkMode` parsing to fail closed (`HOTSPOT_DIRECT` required), and restricted ECDSA SPKI import to exact NIST P-256 curve OID (`1.2.840.10045.3.1.7` / prime `p`).
4. Synchronized `NotificationEngine` disk icon cache operations under `_lock` with `_exiting` guard, startup orphan sweep, malformed-timestamp clamping, and shutdown handler unsubscription prior to `ClearOnExit()`.
5. Fixed `DeviceSyncNotificationListener` thread-safe lazy icon generation, atomic `pendingJobs.remove(key, job)`, `BadParcelableException` `Bundle` guards, `NonCancellable` transmission tracking, `ClientSession` / `PeerClientManager` LRU parity, and `SyncViewModel` off-thread fingerprint load + reliable app blocking.
6. Added missing verification tests covering pre-auth active outbound split-brain protection, `FileDownloader` LAN `NONE` rejection, `CATEGORY_EMAIL`, `MIGRATION_3_4` SQL verification, malformed timestamps, and startup `icon_cache\` sweep.

---

## Verification Matrix (Aligned Across Design §1–§6)

| Design Area | Implementation Files | Status |
|---|---|---|
| **§1 Symmetric Topology & Thread Safety** | `SyncForegroundService.kt`, `PeerClientManager.kt`, `SimpleWebSocketClient.kt`, `PeerServer.cs`, `ClipboardSyncEngine.cs` | **Aligned** — Inbound & outbound Windows routes only; per-session `sendMutex` + LRU `sentIconPackages`; Android `onTimeout()` + FGS auto-rebind. |
| **§2 ECDSA Pinning & Transcript Security** | `SessionCrypto.kt/.cs`, `PeerTrustEvaluator.kt/.cs`, `StoragePreferences.kt`, `StorageSettings.cs` | **Aligned** — P-256 curve-verified SPKI/DER (`Rfc3279DerSequence`), DPAPI `identity.dat`, `XXXX-XXXX-XXXX` fingerprint on both UIs, `keySig` verified before split-brain & prompts, fail-closed `networkMode` + Wi-Fi HTTP guards. |
| **§3 Wire Contracts & Sanitization** | `NotificationExtractor.kt`, `NotificationEngine.cs` | **Aligned** — Clean `{ key, packageName, appName, title, text, iconBase64?, timestamp }`; local SHA-256 `safeTag`/`safePkgTag`; XML 1.0 + surrogate stripping; PNG magic & size caps. |
| **§4 Android Capture, Filter & UI** | `DeviceSyncNotificationListener.kt`, `NotificationExtractor.kt`, `AndroidManifest.xml`, `SyncViewModel.kt`, `SyncScreen.kt`, `SyncComponents.kt` | **Aligned** — 7-step precedence with `CATEGORY_CALL`/`CallStyle` exemption & `devicesync_test`; 300ms debounce + removal cancellation; `ON_RESUME` status refresh & searchable app picker. |
| **§5 Windows Desktop Toasts & Exit Wipe** | `ShellIntegration.cs`, `NotificationEngine.cs`, `ToastBannerWindow.xaml(.cs)`, `MainWindow.xaml(.cs)`, `App.xaml(.cs)` | **Aligned** — In-process COM `.lnk` + AUMID; WinRT Toast + WPF fallback banner; 3-arg `History.Remove`; RAM-only `🔔` drawer + echo-safe copy; `ShutdownMode="OnMainWindowClose"` + `ClearOnExit()`. |
| **§6 Schema Migrations & Test Harnesses** | `TrustedDevice.kt`, `TrustedDeviceDao.kt`, `SyncDatabase.kt`, `ClipboardDatabase.cs`, `WindowsAgent.Verify/Program.cs`, JVM unit tests | **Aligned** — Room `v4` (`MIGRATION_3_4`) + SQLite `PRAGMA` migration + `ON CONFLICT DO UPDATE`; Windows Verify Suite + Android JVM Unit Tests passing cleanly. |

*(Pre-existing baseline `ShellIntegration.RegisterSendToShortcut` remains legacy baseline code outside the new notification mirroring surface, while new `EnsureStartMenuAumidShortcut` uses WDAC-safe pure COM.)*
