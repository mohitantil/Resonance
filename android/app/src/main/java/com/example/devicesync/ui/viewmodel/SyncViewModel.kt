package com.example.devicesync.ui.viewmodel

import android.app.Application
import android.content.ClipboardManager
import android.content.Intent
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Build
import android.provider.Settings
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.lifecycle.AndroidViewModel
import androidx.lifecycle.viewModelScope
import com.example.devicesync.ClipboardPayload
import com.example.devicesync.DiscoveredDevice
import com.example.devicesync.FileTransferManager
import com.example.devicesync.FormatUtils
import com.example.devicesync.SyncForegroundService
import com.example.devicesync.data.*
import com.example.devicesync.notifications.DeviceSyncNotificationListener
import com.example.devicesync.notifications.NotificationExtractor
import com.google.gson.Gson
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.SharingStarted
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.stateIn
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import java.util.UUID

data class MirrorableAppInfo(
    val packageName: String,
    val appName: String,
    val isDefaultEligible: Boolean,
    val isMirrored: Boolean
)

/**
 * ViewModel for the main sync screen.
 * Owns all clipboard sync and file transfer state/logic.
 */
class SyncViewModel(application: Application) : AndroidViewModel(application) {

    // ── Dependencies ────────────────────────────────────────────────────
    private val clipboardRepo: ClipboardRepository
    private val transferRepo: TransferRepository
    private val trustedDeviceDao: TrustedDeviceDao
    private val gson = Gson()

    init {
        val db = SyncDatabase.getInstance(application)
        clipboardRepo = ClipboardRepository(db.clipboardDao())
        transferRepo = TransferRepository(db.transferDao())
        trustedDeviceDao = db.trustedDeviceDao()
    }

    // ── Exposed state ───────────────────────────────────────────────────

    /** Live clipboard history from Room (newest first) */
    val clipboardItems: StateFlow<List<ClipboardItem>> = clipboardRepo.getAllItems()
        .stateIn(viewModelScope, SharingStarted.WhileSubscribed(5_000), emptyList())

    /** Live file transfer history from Room (newest first) */
    val transferItems: StateFlow<List<TransferItem>> = transferRepo.getAllTransfers()
        .stateIn(viewModelScope, SharingStarted.WhileSubscribed(5_000), emptyList())

    /** Live list of trusted Windows devices — shown in the Trusted Devices popup */
    val trustedDevices: StateFlow<List<TrustedDevice>> = trustedDeviceDao.getAllDevices()
        .stateIn(viewModelScope, SharingStarted.WhileSubscribed(5_000), emptyList())

    /** Text currently in the paste text field */
    var pasteText by mutableStateOf("")
        private set

    /** Transient status message shown after send/paste actions */
    var sendStatus by mutableStateOf("")
        private set

    /** Number of connected Windows clients — polled from the service companion */
    var connectedClientsCount by mutableIntStateOf(0)
        private set

    /** User-friendly storage location description */
    var storagePathDescription by mutableStateOf(StoragePreferences.getStoragePathDescription(application))
        private set

    /** Device display name shown to Windows (persisted) */
    var deviceName by mutableStateOf(StoragePreferences.getDeviceName(application))
        private set

    /** Discovered LAN/hotspot peers */
    var discoveredDevices by mutableStateOf<List<DiscoveredDevice>>(emptyList())
        private set

    val connectedPeerLabel: StateFlow<String?> = SyncForegroundService.connectedPeerLabel

    var isScanning by mutableStateOf(false)
        private set

    var connectingPeerIp by mutableStateOf<String?>(null)
        private set

    var connectError by mutableStateOf<String?>(null)
        private set

    /** Active tab index: 0 = Clipboard, 1 = File Transfers */
    var selectedTabIndex by mutableIntStateOf(0)
        private set

    /** Pairing request from a new Windows client */
    val pendingConnectionRequest: StateFlow<SyncForegroundService.ConnectionRequest?> = SyncForegroundService.pendingConnectionRequest

    /** Pending pre-flight warning when sending >500 MB over Shared Wi-Fi (Mode B) */
    var pendingWifiLargeWarning by mutableStateOf<FileTransferManager.PreFlightResult.WarnSwitchToHotspot?>(null)
        private set

    init {
        // Poll connected clients count every second
        viewModelScope.launch {
            while (true) {
                connectedClientsCount = SyncForegroundService.connectedClientsCount
                delay(1_000)
            }
        }
    }

    // ── Navigation actions ──────────────────────────────────────────────

    var ownIdentityFingerprint by mutableStateOf("Loading...")
        private set

    init {
        viewModelScope.launch(Dispatchers.Default) {
            val fp = StoragePreferences.getOwnIdentityFingerprint(application)
            withContext(Dispatchers.Main) {
                ownIdentityFingerprint = fp
            }
        }
    }
    var isNotificationAccessGranted by mutableStateOf(DeviceSyncNotificationListener.isPermissionGranted(application))
        private set
    var isNotificationListenerBound by mutableStateOf(DeviceSyncNotificationListener.isListenerBound)
        private set
    var mirroringEnabled by mutableStateOf(StoragePreferences.isNotificationMirroringEnabled(application))
        private set
    var mirrorAllApps by mutableStateOf(StoragePreferences.isMirrorAllApps(application))
        private set
    var mirrorableApps by mutableStateOf<List<MirrorableAppInfo>>(emptyList())
        private set
    var isLoadingMirrorApps by mutableStateOf(false)
        private set

    fun setTabIndex(index: Int) {
        selectedTabIndex = index
    }

    // ── Clipboard actions ───────────────────────────────────────────────

    fun onPasteTextChanged(text: String) {
        pasteText = text
    }

    fun readAndSendClipboard(clipboardManager: ClipboardManager) {
        val clip = clipboardManager.primaryClip
        val text = clip?.getItemAt(0)?.text?.toString()

        if (text.isNullOrBlank()) {
            showStatus("Clipboard is empty")
            return
        }

        viewModelScope.launch {
            sendToWindows(text)
            showStatus(
                if (SyncForegroundService.connectedClientsCount > 0) "Sent: ${text.take(30)}..."
                else "Saved locally (no peer connected)"
            )
        }
    }

    fun pasteFromClipboard(clipboardManager: ClipboardManager) {
        val clip = clipboardManager.primaryClip
        val text = clip?.getItemAt(0)?.text?.toString() ?: ""
        pasteText = text
    }

    fun copyToClipboard(clipboardManager: ClipboardManager, text: String) {
        if (text.isEmpty()) return
        SyncForegroundService.markLocalClipboardWrite(text)
        val clip = android.content.ClipData.newPlainText("DeviceSync", text)
        clipboardManager.setPrimaryClip(clip)
        pasteText = text
        showStatus("Copied to clipboard ✓")
    }

    fun sendPasteText() {
        if (pasteText.isBlank()) return

        val text = pasteText
        viewModelScope.launch {
            sendToWindows(text)
            showStatus(
                if (SyncForegroundService.connectedClientsCount > 0) "Sent ✓"
                else "Saved locally (no peer connected)"
            )
            pasteText = ""
        }
    }

    // ── File Transfer actions ───────────────────────────────────────────

    fun dismissWifiLargeWarning() {
        pendingWifiLargeWarning = null
    }

    fun confirmSendOverWifiAnyway() {
        val warning = pendingWifiLargeWarning ?: return
        pendingWifiLargeWarning = null
        viewModelScope.launch {
            executeRegistration(warning.uris, isHotspotMode = false)
        }
    }

    /**
     * Pre-flight and stage selected files (photos, videos, docs) to Windows PC.
     */
    fun sendFiles(uris: List<Uri>) {
        if (uris.isEmpty()) return

        viewModelScope.launch {
            showStatus("Checking ${uris.size} file(s)...")
            when (val preFlight = FileTransferManager.evaluatePreFlight(getApplication(), uris)) {
                is FileTransferManager.PreFlightResult.RejectedExceedsMax -> {
                    val formatted = FormatUtils.formatBytes(preFlight.sizeBytes)
                    val message = if (preFlight.isHotspotMode) {
                        "Rejected: ${preFlight.fileName} ($formatted) exceeds 15 GB Direct Hotspot limit"
                    } else {
                        "Rejected: ${preFlight.fileName} ($formatted) exceeds 5 GB Wi-Fi limit (use Direct Hotspot for up to 15 GB)"
                    }
                    showStatus(message)
                }
                is FileTransferManager.PreFlightResult.WarnSwitchToHotspot -> {
                    pendingWifiLargeWarning = preFlight
                }
                is FileTransferManager.PreFlightResult.Ready -> {
                    executeRegistration(preFlight.uris, preFlight.isHotspotMode)
                }
            }
        }
    }

    private suspend fun executeRegistration(uris: List<Uri>, isHotspotMode: Boolean) {
        val transfers = FileTransferManager.registerTransfers(getApplication(), uris, isHotspotMode)
        if (transfers.isNotEmpty()) {
            val sizeTotal = transfers.sumOf { it.size }
            val formatted = FormatUtils.formatBytes(sizeTotal)
            showStatus("Queued ${transfers.size} file(s) ($formatted) ⚡")
            selectedTabIndex = 1 // Switch to transfers tab to view progress
        } else {
            showStatus("Failed to prepare files")
        }
    }

    // ── Trusted Devices ──────────────────────────────────────────

    /** Remove a trusted device — next connection from that PC will re-prompt approval. */
    fun revokeTrustedDevice(deviceId: String) {
        viewModelScope.launch {
            trustedDeviceDao.deleteById(deviceId)
            SyncForegroundService.revokeAndDisconnectDevice(deviceId)
            showStatus("Revoked device access ✓")
        }
    }

    // ── Device Name ─────────────────────────────────────────────────────

    fun updateDeviceName(name: String) {
        if (name.isBlank()) return
        StoragePreferences.setDeviceName(getApplication(), name)
        deviceName = name.trim()
    }

    // ── LAN / Hotspot Peer Discovery & Manual Connection ────────────────

    fun scanForDevices() {
        if (isScanning) return
        isScanning = true
        connectError = null
        discoveredDevices = emptyList()
        viewModelScope.launch {
            val found = SyncForegroundService.discoverPeers()
            discoveredDevices = found
            isScanning = false
        }
    }

    fun clearConnectError() {
        connectError = null
    }

    fun connectToDiscoveredDevice(device: DiscoveredDevice, onResult: (Boolean) -> Unit = {}) {
        if (connectingPeerIp != null) return
        connectingPeerIp = device.ip
        connectError = null
        viewModelScope.launch {
            showStatus("Connecting to ${device.name}...")
            val ok = SyncForegroundService.connectToPeer(device.ip)
            connectingPeerIp = null
            if (ok) {
                showStatus("Connected to ${device.name} ✓")
            } else {
                val reason = SyncForegroundService.lastPeerConnectError ?: "Could not connect to ${device.name}"
                connectError = reason
                showStatus(reason)
            }
            onResult(ok)
        }
    }

    fun disconnectPeer() {
        viewModelScope.launch {
            SyncForegroundService.manualDisconnect()
            showStatus("Disconnected")
        }
    }

    // ── Storage Preferences ─────────────────────────────────────────────

    fun updateCustomStorageUri(treeUri: Uri?) {
        StoragePreferences.setCustomStorageUri(getApplication(), treeUri)
        refreshStorageDescription()
    }

    fun resetStorageToDefault() {
        StoragePreferences.setCustomStorageUri(getApplication(), null)
        refreshStorageDescription()
    }

    private fun refreshStorageDescription() {
        storagePathDescription = StoragePreferences.getStoragePathDescription(getApplication())
    }

    // ── Notification Mirroring Controls & App Picker ─────────────────────

    fun refreshNotificationStatus() {
        val ctx = getApplication<Application>()
        isNotificationAccessGranted = DeviceSyncNotificationListener.isPermissionGranted(ctx)
        isNotificationListenerBound = DeviceSyncNotificationListener.isListenerBound
        mirroringEnabled = StoragePreferences.isNotificationMirroringEnabled(ctx)
        mirrorAllApps = StoragePreferences.isMirrorAllApps(ctx)
        ownIdentityFingerprint = StoragePreferences.getOwnIdentityFingerprint(ctx)
    }

    fun setNotificationMirroringEnabled(enabled: Boolean) {
        StoragePreferences.setNotificationMirroringEnabled(getApplication(), enabled)
        mirroringEnabled = enabled
    }

    fun setMirrorAllAppsEnabled(mirrorAll: Boolean) {
        StoragePreferences.setMirrorAllApps(getApplication(), mirrorAll)
        mirrorAllApps = mirrorAll
        loadMirrorableApps()
    }

    fun loadMirrorableApps() {
        if (isLoadingMirrorApps) return
        isLoadingMirrorApps = true
        viewModelScope.launch {
            val ctx = getApplication<Application>()
            val list = withContext(Dispatchers.IO) {
                val pm = ctx.packageManager
                val appsByPkg = LinkedHashMap<String, String>()

                val mainIntent = Intent(Intent.ACTION_MAIN).addCategory(Intent.CATEGORY_LAUNCHER)
                val resolved = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                    pm.queryIntentActivities(mainIntent, PackageManager.ResolveInfoFlags.of(0L))
                } else {
                    @Suppress("DEPRECATION")
                    pm.queryIntentActivities(mainIntent, 0)
                }
                for (ri in resolved) {
                    val pkg = ri.activityInfo?.packageName ?: continue
                    if (pkg == ctx.packageName) continue
                    val label = ri.loadLabel(pm)?.toString()?.takeIf { it.isNotBlank() } ?: pkg
                    appsByPkg.putIfAbsent(pkg, label)
                }

                for ((pkg, label) in StoragePreferences.getRecentlySeenMirrorPackages(ctx)) {
                    if (pkg != ctx.packageName && pkg.isNotBlank()) {
                        appsByPkg.putIfAbsent(pkg, label)
                    }
                }

                val allowed = StoragePreferences.getAllowedMirrorPackages(ctx)
                val blocked = StoragePreferences.getBlockedMirrorPackages(ctx)
                val mirrorAll = StoragePreferences.isMirrorAllApps(ctx)

                appsByPkg.entries.map { (pkg, label) ->
                    val isDef = pkg in NotificationExtractor.DEFAULT_ELIGIBLE_PACKAGES
                    val isEnabled = pkg !in blocked && (mirrorAll || pkg in allowed || isDef)
                    MirrorableAppInfo(
                        packageName = pkg,
                        appName = label,
                        isDefaultEligible = isDef,
                        isMirrored = isEnabled
                    )
                }.sortedWith(
                    compareByDescending<MirrorableAppInfo> { it.isMirrored }
                        .thenByDescending { it.isDefaultEligible }
                        .thenBy { it.appName.lowercase() }
                )
            }
            mirrorableApps = list
            isLoadingMirrorApps = false
        }
    }

    fun toggleAppMirroring(packageName: String, enabled: Boolean) {
        val ctx = getApplication<Application>()
        val allowed = StoragePreferences.getAllowedMirrorPackages(ctx).toMutableSet()
        val blocked = StoragePreferences.getBlockedMirrorPackages(ctx).toMutableSet()
        val mirrorAll = StoragePreferences.isMirrorAllApps(ctx)
        val isDef = packageName in NotificationExtractor.DEFAULT_ELIGIBLE_PACKAGES

        if (enabled) {
            blocked.remove(packageName)
            if (!(mirrorAll || isDef)) {
                allowed.add(packageName)
            }
        } else {
            allowed.remove(packageName)
            // Always block when explicitly turned off so category-eligible (SMS/Mail/Call) apps are muted too
            blocked.add(packageName)
        }

        StoragePreferences.setAllowedMirrorPackages(ctx, allowed)
        StoragePreferences.setBlockedMirrorPackages(ctx, blocked)
        mirrorableApps = mirrorableApps.map {
            if (it.packageName == packageName) it.copy(isMirrored = enabled) else it
        }
    }

    fun openNotificationAccessSettings() {
        val ctx = getApplication<Application>()
        try {
            val intent = Intent(Settings.ACTION_NOTIFICATION_LISTENER_SETTINGS).apply {
                flags = Intent.FLAG_ACTIVITY_NEW_TASK
            }
            ctx.startActivity(intent)
        } catch (_: Exception) {
            showStatus("Open Android Settings -> Notification Access manually")
        }
    }

    fun openAppInfoRestrictedSettings() {
        val ctx = getApplication<Application>()
        try {
            val intent = Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS).apply {
                data = Uri.fromParts("package", ctx.packageName, null)
                flags = Intent.FLAG_ACTIVITY_NEW_TASK
            }
            ctx.startActivity(intent)
        } catch (_: Exception) {
            showStatus("Open App Info -> 3-dot menu -> Allow restricted settings")
        }
    }

    fun sendTestMirrorNotification() {
        val ctx = getApplication<Application>()
        DeviceSyncNotificationListener.sendTestNotification(ctx)
        refreshNotificationStatus()
        showStatus(
            when {
                !isNotificationAccessGranted -> "Enable Notification Access first so test alert mirrors to Windows"
                SyncForegroundService.hasConnectedWindowsPeer() -> "Sent test notification — check Windows banner ✓"
                else -> "Posted test alert locally (connect Windows peer to mirror)"
            }
        )
    }

    // ── Helpers ─────────────────────────────────────────────────────────

    private suspend fun sendToWindows(text: String) {
        val newId = UUID.randomUUID().toString()
        val inserted = clipboardRepo.addItem(
            content = text,
            source = "android",
            clipboardId = newId
        )

        if (inserted) {
            SyncForegroundService.markLocalClipboardWrite(text)
            val ctx = getApplication<Application>()
            val payload = ClipboardPayload(
                clipboardId = newId,
                source = "android",
                content = text,
                senderDeviceId = StoragePreferences.getOrCreateDeviceId(ctx),
                senderName = StoragePreferences.getDeviceName(ctx)
            )
            SyncForegroundService.sendEncryptedToAllClients(gson.toJson(payload))
        }
    }

    private fun showStatus(message: String) {
        sendStatus = message
        viewModelScope.launch {
            delay(3_000)
            if (sendStatus == message) sendStatus = ""
        }
    }
}
