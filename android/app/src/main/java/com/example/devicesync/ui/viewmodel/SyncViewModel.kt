package com.example.devicesync.ui.viewmodel

import android.app.Application
import android.content.ClipboardManager
import android.net.Uri
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.lifecycle.AndroidViewModel
import androidx.lifecycle.viewModelScope
import com.example.devicesync.ClipboardPayload
import com.example.devicesync.FileTransferManager
import com.example.devicesync.FormatUtils
import com.example.devicesync.SyncForegroundService
import com.example.devicesync.data.*
import com.google.gson.Gson
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.SharingStarted
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.stateIn
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import kotlinx.coroutines.Dispatchers
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.util.UUID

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

    /** Discovered LAN devices: list of (ip, deviceName) pairs */
    var discoveredDevices by mutableStateOf<List<Pair<String, String>>>(emptyList())
        private set

    var isScanning by mutableStateOf(false)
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
            showStatus("Sent: ${text.take(30)}...")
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
            showStatus("Sent ✓")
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
                    showStatus("Rejected: ${preFlight.fileName} ($formatted) exceeds 5 GB max limit")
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

    // ── LAN Device Discovery ─────────────────────────────────────────────

    /** UDP broadcast on port 7777, collect devicesync_pong replies for 1.5 s */
    fun scanForDevices() {
        if (isScanning) return
        isScanning = true
        discoveredDevices = emptyList()
        viewModelScope.launch {
            val found = mutableListOf<Pair<String, String>>()
            withContext(Dispatchers.IO) {
                try {
                    val socket = DatagramSocket().apply { broadcast = true; soTimeout = 1500 }
                    val ping = "{\"type\":\"devicesync_ping\"}".toByteArray(Charsets.UTF_8)
                    // broadcast to 255.255.255.255
                    socket.send(DatagramPacket(ping, ping.size, InetAddress.getByName("255.255.255.255"), 7777))
                    val buf = ByteArray(1024)
                    val deadline = System.currentTimeMillis() + 1500L
                    while (System.currentTimeMillis() < deadline) {
                        try {
                            val pkt = DatagramPacket(buf, buf.size)
                            socket.receive(pkt)
                            val msg = String(pkt.data, 0, pkt.length, Charsets.UTF_8)
                            if (msg.contains("devicesync_pong")) {
                                val ip = pkt.address.hostAddress ?: continue
                                // parse device name from JSON
                                val name = Regex("\"device\"\\s*:\\s*\"([^\"]+)\"").find(msg)?.groupValues?.getOrNull(1) ?: ip
                                if (found.none { it.first == ip }) found.add(Pair(ip, name))
                            }
                        } catch (_: Exception) { break }
                    }
                    socket.close()
                } catch (_: Exception) {}
            }
            discoveredDevices = found
            isScanning = false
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

    // ── Helpers ─────────────────────────────────────────────────────────

    private suspend fun sendToWindows(text: String) {
        val newId = UUID.randomUUID().toString()
        val inserted = clipboardRepo.addItem(
            content = text,
            source = "android",
            clipboardId = newId
        )

        if (inserted) {
            val payload = ClipboardPayload(
                clipboardId = newId,
                source = "android",
                content = text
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
