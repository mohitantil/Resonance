package com.example.devicesync.ui.viewmodel

import android.app.Application
import android.content.Intent
import android.net.Uri
import android.os.Build
import android.util.Log
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.lifecycle.AndroidViewModel
import androidx.lifecycle.viewModelScope
import com.example.devicesync.ClipboardPayload
import com.example.devicesync.FileTransferManager
import com.example.devicesync.FormatUtils
import com.example.devicesync.SyncForegroundService
import com.example.devicesync.data.ClipboardRepository
import com.example.devicesync.data.SyncDatabase
import com.google.gson.Gson
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import java.util.UUID

data class ShareResult(
    val isSuccess: Boolean,
    val title: String,
    val detail: String,
    val count: Int = 0
) {
    val shouldAutoDismiss: Boolean get() = isSuccess
}

sealed class ShareUiState<out T> {
    data object Loading : ShareUiState<Nothing>()
    data class AwaitingHotspotConfirmation<T>(
        val payload: T,
        val totalBytes: Long
    ) : ShareUiState<T>()
    data class Completed(val result: ShareResult) : ShareUiState<Nothing>()
    data object Cancelled : ShareUiState<Nothing>()
}

internal data class RegisteredTransferSummary(
    val fileName: String,
    val sizeBytes: Long
)

internal object ShareFlowLogic {

    fun buildRejectedExceedsMaxResult(
        fileName: String,
        sizeBytes: Long,
        maxAllowedBytes: Long = FileTransferManager.MAX_WIFI_TRANSFER_BYTES,
        isHotspotMode: Boolean = false
    ): ShareResult {
        val formatted = FormatUtils.formatBytes(sizeBytes)
        val limitGb = maxAllowedBytes / (1024L * 1024L * 1024L)
        val limitLabel = "${limitGb} GB"
        val hint = if (!isHotspotMode && sizeBytes <= FileTransferManager.MAX_HOTSPOT_TRANSFER_BYTES) {
            " Connect via Direct Hotspot to send up to 15 GB."
        } else {
            ""
        }
        return ShareResult(
            isSuccess = false,
            title = "File Exceeds $limitLabel Limit",
            detail = "$fileName ($formatted) is larger than the $limitLabel max.$hint",
            count = 0
        )
    }

    fun buildTransferShareResult(
        transfers: List<RegisteredTransferSummary>,
        isHotspot: Boolean
    ): ShareResult {
        if (transfers.isEmpty()) {
            return ShareResult(
                isSuccess = false,
                title = "Transfer Failed",
                detail = "Could not read shared file(s)",
                count = 0
            )
        }

        val count = transfers.size
        val sizeSum = transfers.sumOf { it.sizeBytes }
        val formattedSize = FormatUtils.formatBytes(sizeSum)
        val names = transfers.take(2).joinToString(", ") { it.fileName } +
            if (count > 2) " and ${count - 2} more" else ""
        val modeNote = if (!isHotspot) " • Encrypted Wi-Fi Mode" else ""

        return ShareResult(
            isSuccess = true,
            title = if (count == 1) "File Queued for PC ⚡" else "$count Files Queued for PC ⚡",
            detail = "$names ($formattedSize$modeNote)",
            count = count
        )
    }
}

internal class ShareReceiverCoordinator<T>(
    private val ensureServiceRunning: () -> Unit,
    private val evaluatePreFlight: suspend (T) -> FileTransferManager.PreFlightDecision,
    private val registerTransfers: suspend (T, Boolean) -> List<RegisteredTransferSummary>,
    private val onStateChanged: (ShareUiState<T>) -> Unit = {}
) {
    var state: ShareUiState<T> = ShareUiState.Loading
        private set

    private fun setState(newState: ShareUiState<T>) {
        state = newState
        onStateChanged(newState)
    }

    suspend fun handleFileShare(payload: T): ShareUiState<T> {
        setState(ShareUiState.Loading)
        val nextState = when (val decision = evaluatePreFlight(payload)) {
            is FileTransferManager.PreFlightDecision.RejectedExceedsMax -> {
                ShareUiState.Completed(
                    ShareFlowLogic.buildRejectedExceedsMaxResult(
                        fileName = decision.fileName,
                        sizeBytes = decision.sizeBytes,
                        maxAllowedBytes = decision.maxAllowedBytes,
                        isHotspotMode = decision.isHotspotMode
                    )
                )
            }
            is FileTransferManager.PreFlightDecision.WarnSwitchToHotspot -> {
                ShareUiState.AwaitingHotspotConfirmation(
                    payload = payload,
                    totalBytes = decision.totalBytes
                )
            }
            is FileTransferManager.PreFlightDecision.Ready -> {
                ensureServiceRunning()
                val transfers = registerTransfers(payload, decision.isHotspotMode)
                ShareUiState.Completed(
                    ShareFlowLogic.buildTransferShareResult(
                        transfers = transfers,
                        isHotspot = decision.isHotspotMode
                    )
                )
            }
        }
        setState(nextState)
        return nextState
    }

    suspend fun confirmHotspotWarning(): ShareUiState<T> {
        val pending = state as? ShareUiState.AwaitingHotspotConfirmation<T> ?: return state
        setState(ShareUiState.Loading)
        ensureServiceRunning()
        val transfers = registerTransfers(pending.payload, false)
        val completed = ShareUiState.Completed(
            ShareFlowLogic.buildTransferShareResult(
                transfers = transfers,
                isHotspot = false
            )
        )
        setState(completed)
        return completed
    }

    fun declineHotspotWarning(): ShareUiState<T> {
        if (state !is ShareUiState.AwaitingHotspotConfirmation<T>) return state
        setState(ShareUiState.Cancelled)
        return state
    }
}

class ShareReceiverViewModel(application: Application) : AndroidViewModel(application) {

    companion object {
        private const val TAG = "ShareReceiverVM"
    }

    var uiState by mutableStateOf<ShareUiState<List<Uri>>>(ShareUiState.Loading)
        private set

    private var intentProcessed = false

    private val coordinator = ShareReceiverCoordinator<List<Uri>>(
        ensureServiceRunning = ::ensureSyncServiceRunning,
        evaluatePreFlight = { uris ->
            when (val result = FileTransferManager.evaluatePreFlight(getApplication(), uris)) {
                is FileTransferManager.PreFlightResult.RejectedExceedsMax ->
                    FileTransferManager.PreFlightDecision.RejectedExceedsMax(
                        fileName = result.fileName,
                        sizeBytes = result.sizeBytes,
                        maxAllowedBytes = result.maxAllowedBytes,
                        isHotspotMode = result.isHotspotMode
                    )
                is FileTransferManager.PreFlightResult.WarnSwitchToHotspot ->
                    FileTransferManager.PreFlightDecision.WarnSwitchToHotspot(result.totalBytes)
                is FileTransferManager.PreFlightResult.Ready ->
                    FileTransferManager.PreFlightDecision.Ready(result.totalBytes, result.isHotspotMode)
            }
        },
        registerTransfers = { uris, isHotspotMode ->
            FileTransferManager.registerTransfers(getApplication(), uris, isHotspotMode)
                .map { RegisteredTransferSummary(it.fileName, it.size) }
        },
        onStateChanged = { uiState = it }
    )

    fun processIntentIfNeeded(intent: Intent?) {
        if (intentProcessed) return
        intentProcessed = true
        viewModelScope.launch {
            processIncomingIntent(intent)
        }
    }

    fun confirmSendOverWifiAnyway() {
        viewModelScope.launch {
            coordinator.confirmHotspotWarning()
        }
    }

    fun declineWifiLargeWarning() {
        coordinator.declineHotspotWarning()
    }

    private fun ensureSyncServiceRunning() {
        val app = getApplication<Application>()
        val serviceIntent = Intent(app, SyncForegroundService::class.java)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            app.startForegroundService(serviceIntent)
        } else {
            app.startService(serviceIntent)
        }
    }

    private suspend fun processIncomingIntent(intent: Intent?) {
        if (intent == null) {
            uiState = ShareUiState.Completed(
                ShareResult(false, "No data received", "Empty share request")
            )
            return
        }

        val action = intent.action
        val uris = mutableListOf<Uri>()

        when (action) {
            Intent.ACTION_SEND -> {
                if (intent.type == "text/plain" && !intent.hasExtra(Intent.EXTRA_STREAM)) {
                    val text = intent.getStringExtra(Intent.EXTRA_TEXT)
                    if (!text.isNullOrBlank()) {
                        ensureSyncServiceRunning()
                        val app = getApplication<Application>()
                        val newId = UUID.randomUUID().toString()
                        val payload = ClipboardPayload(
                            clipboardId = newId,
                            source = "android",
                            content = text,
                            senderDeviceId = com.example.devicesync.data.StoragePreferences.getOrCreateDeviceId(app),
                            senderName = com.example.devicesync.data.StoragePreferences.getDeviceName(app)
                        )
                        withContext(Dispatchers.IO) {
                            try {
                                val db = SyncDatabase.getInstance(getApplication())
                                ClipboardRepository(db.clipboardDao()).addItem(text, "android", newId)
                                SyncForegroundService.sendEncryptedToAllClients(Gson().toJson(payload))
                            } catch (e: Exception) {
                                Log.e(TAG, "Failed to sync shared text", e)
                            }
                        }
                        uiState = ShareUiState.Completed(
                            ShareResult(true, "Text Synced 📋", text.take(60), 1)
                        )
                        return
                    }
                }

                val uri = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                    intent.getParcelableExtra(Intent.EXTRA_STREAM, Uri::class.java)
                } else {
                    @Suppress("DEPRECATION")
                    intent.getParcelableExtra(Intent.EXTRA_STREAM)
                }
                if (uri != null) {
                    uris.add(uri)
                }
            }

            Intent.ACTION_SEND_MULTIPLE -> {
                val streamList = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                    intent.getParcelableArrayListExtra(Intent.EXTRA_STREAM, Uri::class.java)
                } else {
                    @Suppress("DEPRECATION")
                    intent.getParcelableArrayListExtra(Intent.EXTRA_STREAM)
                }
                if (streamList != null) {
                    uris.addAll(streamList)
                }
            }
        }

        if (uris.isEmpty() && intent.clipData != null) {
            val clip = intent.clipData
            for (i in 0 until (clip?.itemCount ?: 0)) {
                val itemUri = clip?.getItemAt(i)?.uri
                if (itemUri != null && !uris.contains(itemUri)) {
                    uris.add(itemUri)
                }
            }
        }

        if (uris.isNotEmpty()) {
            coordinator.handleFileShare(uris)
            return
        }

        uiState = ShareUiState.Completed(
            ShareResult(false, "Unsupported Content", "Could not process shared item")
        )
    }
}
