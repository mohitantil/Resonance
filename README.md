# Resonance

**Your Android phone and Windows PC, in sync—without a cloud account.**

Resonance keeps clipboard text and files moving between your Android phone and Windows computer over your local network. Pair your devices, approve the connection, then copy, share, drag, or drop.

[Download for Android](https://github.com/mohitantil/Resonance/releases/latest/download/SyncDevice-Android-debug.apk) · [Download for Windows](https://github.com/mohitantil/Resonance/releases/latest/download/SyncDevice-WindowsAgent.exe) · [All releases](https://github.com/mohitantil/Resonance/releases)

## What you can do

- **Sync clipboard text** in either direction, with duplicate-loop prevention and clipboard history.
- **Send files and media** between Android and Windows using Android’s Share menu, Windows drag-and-drop, or File Explorer’s **Send to** menu.
- **Pair devices locally** over Wi-Fi or a phone hotspot; no cloud account or relay server is required.
- **Protect paired sessions** with an approval step and encrypted connections.

## Get started

1. Download and install the Android APK and Windows app from the links above.
2. Connect both devices to the same Wi-Fi network, or connect the PC to your phone’s hotspot.
3. Open Resonance on both devices and approve the pairing request on Android.
4. Copy text to sync it, share a file from Android, or drag a file onto the Windows app.

If automatic discovery doesn’t work on a campus or restricted network, try the Windows app’s direct-IP connection option. Your network firewall or client-isolation settings may block device-to-device connections.

## Requirements

- Windows 10 or 11
- Android 8.0 (API 26) or later
- Both devices on a network that permits local device-to-device traffic

## Build from source

- **Android:** Open `android/` in Android Studio, or run `./gradlew assembleDebug` from that directory.
- **Windows:** Install the .NET 9 SDK, then run `dotnet run --project windows/WindowsAgent/WindowsAgent.csproj` from the repository root.

## Privacy and security

Clipboard and file synchronization is designed to work directly between paired devices on your local network; Resonance does not require a cloud account. Review the code and your network environment before relying on it for sensitive data.

## License

MIT — see [LICENSE](LICENSE).
