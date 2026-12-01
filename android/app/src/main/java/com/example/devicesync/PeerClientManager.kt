package com.example.devicesync

import android.content.Context
import android.net.nsd.NsdManager
import android.net.nsd.NsdServiceInfo
import android.util.Log
import com.example.devicesync.crypto.SessionCrypto
import com.example.devicesync.data.StoragePreferences
import com.example.devicesync.data.TransferRepository
import com.example.devicesync.data.TrustedDevice
import com.example.devicesync.data.TrustedDeviceDao
import com.google.gson.Gson
import com.google.gson.JsonParser
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitAll
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Semaphore
import kotlinx.coroutines.sync.withPermit
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull
import java.io.BufferedInputStream
import java.io.BufferedOutputStream
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.HttpURLConnection
import java.net.Inet4Address
import java.net.InetAddress
import java.net.NetworkInterface
import java.net.URL
import java.net.URLEncoder
import java.util.Collections
import java.util.concurrent.ConcurrentHashMap

data class DiscoveredDevice(
    val ip: String,
    val name: String,
    val platform: String = "unknown",
    val deviceId: String = "",
    val isHotspot: Boolean = false
)

/**
 * Symmetric outbound peer client running inside SyncForegroundService.
 * Enables an Android device to connect as Client to either another Android phone
 * or a Windows PC running PeerServer, with identical E2EE, hotspot zero-copy streaming,
 * 5 GB chunked transfers, heartbeat ping/pong, and background reconnect persistence.
 */
class PeerClientManager(
    private val context: Context,
    private val scope: CoroutineScope,
    private val transferRepo: TransferRepository,
    private val trustedDeviceDao: TrustedDeviceDao,
    private val onClipboardPayload: suspend (clipboardId: String, source: String, senderDeviceId: String?, senderName: String?, content: String) -> Unit,
    private val onNotificationUpdate: (String) -> Unit,
    private val onFileReceivedNotify: (fileName: String, uri: android.net.Uri, mimeType: String, peerName: String) -> Unit,
    private val onStateChanged: () -> Unit
) {
    companion object {
        private const val TAG = "PeerClient"
        private const val PORT = 7777
    }

    private val gson = Gson()
    private val crypto = SessionCrypto()
    private val activeDownloadTokens = Collections.synchronizedSet(HashSet<String>())

    @Volatile private var wsClient: SimpleWebSocketClient? = null
    @Volatile private var wsJob: Job? = null
    @Volatile private var heartbeatJob: Job? = null
    @Volatile var sessionToken: String? = null
        private set
    @Volatile var connectedPeerIp: String? = null
        private set
    @Volatile var connectedPeerDeviceId: String? = null
        private set
    @Volatile var connectedPeerName: String? = null
        private set
    @Volatile var connectedPeerPlatform: String? = null
        private set
    @Volatile var isHotspotMode: Boolean = true
        private set
    @Volatile var manuallyDisconnected: Boolean = false
        private set
    @Volatile var wasRejectedByPeer: Boolean = false
        private set
    @Volatile var lastConnectError: String? = null
        private set

    private val _connectedPeerLabel = MutableStateFlow<String?>(null)
    val connectedPeerLabel: StateFlow<String?> = _connectedPeerLabel.asStateFlow()

    val isConnected: Boolean
        get() = wsClient?.isOpen == true

    val isAuthenticated: Boolean
        get() = isConnected && crypto.isEstablished && !sessionToken.isNullOrBlank()

    suspend fun probePeerHello(ip: String, timeoutMs: Int = 1200): DiscoveredDevice? = withContext(Dispatchers.IO) {
        if (isLocalIp(ip)) return@withContext null
        var conn: HttpURLConnection? = null
        try {
            conn = (URL("http://$ip:$PORT/hello").openConnection() as HttpURLConnection).apply {
                connectTimeout = timeoutMs
                readTimeout = timeoutMs
                requestMethod = "GET"
            }
            if (conn.responseCode != 200) return@withContext null
            val body = conn.inputStream.bufferedReader().use { it.readText() }
            if (!body.contains("protocol") && !body.contains("device")) return@withContext null
            val obj = JsonParser.parseString(body).asJsonObject
            val devId = obj.get("deviceId")?.asString ?: ""
            val myId = StoragePreferences.getOrCreateDeviceId(context)
            if (devId.isNotEmpty() && devId == myId) return@withContext null
            val name = obj.get("device")?.asString ?: ip
            val platform = obj.get("platform")?.asString ?: "unknown"
            val netMode = obj.get("networkMode")?.asString ?: ""
            DiscoveredDevice(ip = ip, name = name, platform = platform, deviceId = devId, isHotspot = netMode == "HOTSPOT_DIRECT")
        } catch (e: Exception) {
            Log.d(TAG, "probePeerHello($ip) failed: ${e.javaClass.simpleName}: ${e.message}")
            null
        } finally {
            conn?.disconnect()
        }
    }

    suspend fun discoverViaUdpQuick(timeoutMs: Int = 800): List<DiscoveredDevice> = withContext(Dispatchers.IO) {
        val found = ConcurrentHashMap<String, DiscoveredDevice>()
        val myId = StoragePreferences.getOrCreateDeviceId(context)
        var udpSock: DatagramSocket? = null
        try {
            udpSock = DatagramSocket().apply { broadcast = true; soTimeout = timeoutMs }
            val ping = "{\"type\":\"devicesync_ping\"}".toByteArray(Charsets.UTF_8)
            udpSock.send(DatagramPacket(ping, ping.size, InetAddress.getByName("255.255.255.255"), PORT))
            getSubnetBroadcastAddresses().forEach { bcast ->
                try { udpSock.send(DatagramPacket(ping, ping.size, bcast, PORT)) } catch (_: Exception) {}
            }
            val buf = ByteArray(1024)
            val deadline = System.currentTimeMillis() + timeoutMs
            while (System.currentTimeMillis() < deadline) {
                try {
                    val pkt = DatagramPacket(buf, buf.size)
                    udpSock.receive(pkt)
                    val ip = pkt.address.hostAddress ?: continue
                    if (isLocalIp(ip)) continue
                    val msg = String(pkt.data, 0, pkt.length, Charsets.UTF_8)
                    if (msg.contains("devicesync_pong")) {
                        val obj = runCatching { JsonParser.parseString(msg).asJsonObject }.getOrNull()
                        val devId = obj?.get("deviceId")?.asString ?: ""
                        if (devId.isNotEmpty() && devId == myId) continue
                        val name = obj?.get("device")?.asString ?: ip
                        val platform = obj?.get("platform")?.asString ?: "unknown"
                        found[ip] = DiscoveredDevice(ip = ip, name = name, platform = platform, deviceId = devId)
                    }
                } catch (_: Exception) {
                    break
                }
            }
        } catch (e: Exception) {
            Log.d(TAG, "UDP scan exception: ${e.message}")
        } finally {
            try { udpSock?.close() } catch (_: Exception) {}
        }
        found.values.toList()
    }

    suspend fun discoverViaNsd(timeoutMs: Int = 1000): List<DiscoveredDevice> = withContext(Dispatchers.IO) {
        val nsd = runCatching {
            context.applicationContext.getSystemService(Context.NSD_SERVICE) as? NsdManager
        }.getOrNull() ?: return@withContext emptyList()

        val found = ConcurrentHashMap<String, DiscoveredDevice>()
        val seenServices = Collections.synchronizedSet(HashSet<String>())
        val resolveJobs = Collections.synchronizedSet(HashSet<Job>())
        val myId = StoragePreferences.getOrCreateDeviceId(context)
        val myName = StoragePreferences.getDeviceName(context)

        val discoveryListener = object : NsdManager.DiscoveryListener {
            override fun onDiscoveryStarted(regType: String) {}
            override fun onDiscoveryStopped(serviceType: String) {}
            override fun onStartDiscoveryFailed(serviceType: String, errorCode: Int) {}
            override fun onStopDiscoveryFailed(serviceType: String, errorCode: Int) {}
            override fun onServiceLost(serviceInfo: NsdServiceInfo) {}

            override fun onServiceFound(serviceInfo: NsdServiceInfo) {
                val svcName = serviceInfo.serviceName ?: return
                if (!seenServices.add(svcName)) return
                @Suppress("DEPRECATION")
                runCatching {
                    nsd.resolveService(serviceInfo, object : NsdManager.ResolveListener {
                        override fun onResolveFailed(si: NsdServiceInfo, errorCode: Int) {}
                        override fun onServiceResolved(resolved: NsdServiceInfo) {
                            @Suppress("DEPRECATION")
                            val host = resolved.host as? Inet4Address ?: return
                            val ip = host.hostAddress ?: return
                            if (isLocalIp(ip)) return
                            val job = scope.launch(Dispatchers.IO) {
                                val peer = probePeerHello(ip, timeoutMs = 700)
                                    ?: DiscoveredDevice(
                                        ip = ip,
                                        name = resolved.serviceName?.takeIf { it != myName } ?: ip,
                                        platform = "unknown"
                                    )
                                if (peer.deviceId.isEmpty() || peer.deviceId != myId) {
                                    found[ip] = peer
                                }
                            }
                            resolveJobs.add(job)
                        }
                    })
                }
            }
        }

        try {
            nsd.discoverServices("_devicesync._tcp.", NsdManager.PROTOCOL_DNS_SD, discoveryListener)
            delay(timeoutMs.toLong())
            val pending = synchronized(resolveJobs) { resolveJobs.toList() }
            pending.forEach { withTimeoutOrNull(500L) { it.join() } }
        } catch (e: Exception) {
            Log.d(TAG, "NSD browse exception: ${e.message}")
        } finally {
            runCatching { nsd.stopServiceDiscovery(discoveryListener) }
        }
        found.values.toList()
    }

    suspend fun discoverPeers(): List<DiscoveredDevice> = withContext(Dispatchers.IO) {
        val discovered = ConcurrentHashMap<String, DiscoveredDevice>()
        val myId = StoragePreferences.getOrCreateDeviceId(context)

        // 0. Include currently connected peer(s) first so live sessions stay intact
        if (isAuthenticated && !connectedPeerIp.isNullOrBlank()) {
            val cip = connectedPeerIp!!
            discovered[cip] = DiscoveredDevice(
                ip = cip,
                name = connectedPeerName ?: cip,
                platform = connectedPeerPlatform ?: "unknown",
                deviceId = connectedPeerDeviceId ?: "",
                isHotspot = isHotspotMode
            )
        }
        for (inbound in SyncForegroundService.getConnectedInboundPeers()) {
            discovered[inbound.ip] = inbound
        }

        // 1. Run UDP broadcast ping + mDNS (NSD) browse + dynamic OS gateway/DHCP probes
        val stage1Direct = getGatewayCandidates()
        coroutineScope {
            val udpTask = async { discoverViaUdpQuick(timeoutMs = 1000) }
            val nsdTask = async { discoverViaNsd(timeoutMs = 1000) }
            val gwTask = async {
                stage1Direct.filter { !isLocalIp(it) }.map { ip ->
                    async { probePeerHello(ip, timeoutMs = 800) }
                }.awaitAll().filterNotNull()
            }
            for (peer in udpTask.await()) if (peer.deviceId != myId) discovered[peer.ip] = peer
            for (peer in nsdTask.await()) if (peer.deviceId != myId) discovered[peer.ip] = peer
            for (peer in gwTask.await()) if (peer.deviceId != myId) discovered[peer.ip] = peer
        }

        // 2. Sweep CIDR subnets only if Stage 1 found zero peers (avoids SoftAP SYN storms!)
        if (discovered.isEmpty()) {
            val sem = Semaphore(16)
            coroutineScope {
                getLocalSubnetIps()
                    .filter { !isLocalIp(it) && !discovered.containsKey(it) }
                    .map { ip ->
                        async {
                            sem.withPermit {
                                val peer = probePeerHello(ip, timeoutMs = 450)
                                if (peer != null && peer.deviceId != myId) {
                                    discovered[ip] = peer
                                }
                            }
                        }
                    }.awaitAll()
            }
        }

        discovered.values.sortedBy { it.name.lowercase() }
    }

    suspend fun connectToPeer(ip: String, manual: Boolean = true): Boolean {
        lastConnectError = null
        if (ip.isBlank() || isLocalIp(ip)) {
            lastConnectError = "Invalid peer IP"
            return false
        }
        if (manual) {
            manuallyDisconnected = false
            wasRejectedByPeer = false
        }

        // Already connected & encrypted to this peer — return immediately instead of resetting healthy socket
        if ((isAuthenticated && connectedPeerIp == ip) || SyncForegroundService.isInboundPeerConnected(ip)) {
            return true
        }

        val peerMeta = probePeerHello(ip, timeoutMs = 1500) ?: run {
            lastConnectError = "Peer unreachable at $ip:$PORT"
            return false
        }
        val myId = StoragePreferences.getOrCreateDeviceId(context)
        if (peerMeta.deviceId.isNotEmpty() && peerMeta.deviceId == myId) {
            lastConnectError = "Cannot connect to this same device"
            return false
        }

        disconnectInternal(manual = false)

        val netSnap = collectRuntimeNetworkSnapshot(context)
        connectedPeerIp = ip
        connectedPeerDeviceId = peerMeta.deviceId
        connectedPeerName = peerMeta.name
        connectedPeerPlatform = peerMeta.platform
        isHotspotMode = peerMeta.isHotspot || isHotspotIp(
            remoteIp = ip,
            interfaces = netSnap.interfaces,
            clientGatewayIps = netSnap.clientGatewayIps,
            isWifiApEnabled = netSnap.isWifiApEnabled
        )
        StoragePreferences.setLastPeerIp(context, ip)

        val client = SimpleWebSocketClient(host = ip, port = PORT, path = "/sync")
        wsClient = client

        val authSignal = kotlinx.coroutines.CompletableDeferred<Boolean>()

        wsJob = scope.launch(Dispatchers.IO) {
            client.connectAndRun(
                onOpen = {
                    crypto.generateKeyPair()
                    val hello = gson.toJson(
                        mapOf(
                            "type" to "key_exchange",
                            "pubKey" to crypto.getPublicKeyBase64(),
                            "deviceId" to myId,
                            "deviceName" to StoragePreferences.getDeviceName(context),
                            "platform" to "android"
                        )
                    )
                    client.sendText(hello)

                    heartbeatJob?.cancel()
                    heartbeatJob = scope.launch(Dispatchers.IO) {
                        while (isActive && client.isOpen) {
                            delay(25_000L)
                            if (client.isOpen) {
                                try {
                                    client.sendText("""{"type":"ping"}""")
                                } catch (_: Exception) {
                                    break
                                }
                            }
                        }
                    }
                },
                onTextMessage = { raw ->
                    handleIncomingWsText(raw, authSignal)
                },
                onClosed = { code, reason ->
                    if (code == 1008) {
                        wasRejectedByPeer = true
                        lastConnectError = "Connection declined on peer"
                    } else if (!authSignal.isCompleted) {
                        lastConnectError = reason.ifBlank { "WebSocket closed ($code)" }
                    }
                    if (!authSignal.isCompleted) authSignal.complete(false)
                    cleanupAfterSocketClose()
                }
            )
        }

        val ok = kotlinx.coroutines.withTimeoutOrNull(65_000L) { authSignal.await() }
        if (ok == null) lastConnectError = "Timed out waiting for peer approval"
        return ok == true
    }

    fun resetRejection() {
        wasRejectedByPeer = false
    }

    fun resetManualDisconnect() {
        manuallyDisconnected = false
    }

    suspend fun disconnect(manual: Boolean = true) {
        disconnectInternal(manual)
    }

    private suspend fun disconnectInternal(manual: Boolean) {
        if (manual) manuallyDisconnected = true
        heartbeatJob?.cancel()
        heartbeatJob = null
        val client = wsClient
        wsClient = null
        try { client?.close(1000, if (manual) "Manual disconnect" else "Switching connection") } catch (_: Exception) {}
        wsJob?.cancel()
        wsJob = null
        cleanupAfterSocketClose()
    }

    private fun cleanupAfterSocketClose() {
        heartbeatJob?.cancel()
        heartbeatJob = null
        sessionToken = null
        crypto.reset()
        _connectedPeerLabel.value = null
        onStateChanged()
    }

    suspend fun sendEncryptedPayload(innerJson: String): Boolean {
        val client = wsClient ?: return false
        if (!isAuthenticated) return false
        return try {
            val enc = crypto.encrypt(innerJson)
            val env = gson.toJson(mapOf("type" to "encrypted", "payload" to enc))
            client.sendText(env)
            true
        } catch (e: Exception) {
            Log.e(TAG, "Failed sending encrypted outbound message", e)
            false
        }
    }

    fun uploadStagedTransfers(transfers: List<FileTransferManager.TransferInfo>) {
        if (!isAuthenticated || transfers.isEmpty()) return
        scope.launch(Dispatchers.IO) {
            for (info in transfers) {
                uploadSingleTransfer(info)
            }
        }
    }

    private suspend fun uploadSingleTransfer(info: FileTransferManager.TransferInfo) {
        val ip = connectedPeerIp ?: return
        val token = sessionToken ?: return
        val useEncryption = !isHotspotMode

        var conn: HttpURLConnection? = null
        var succeeded = false
        try {
            onNotificationUpdate("Sending: ${info.fileName}...")
            conn = (URL("http://$ip:$PORT/upload").openConnection() as HttpURLConnection).apply {
                connectTimeout = 10_000
                readTimeout = 4 * 3600 * 1000
                requestMethod = "POST"
                doOutput = true
                setRequestProperty("Authorization", "Bearer $token")
                setRequestProperty("X-Transfer-Id", info.token)
                setRequestProperty("X-File-Name", URLEncoder.encode(info.fileName, "UTF-8").replace("+", "%20"))
                setRequestProperty("X-File-Size", info.size.toString())
                setRequestProperty("X-Encryption-Mode", if (useEncryption) "CHUNKED_AES_GCM" else "NONE")
                setRequestProperty("Content-Type", info.mimeType)
                if (useEncryption) {
                    setChunkedStreamingMode(64 * 1024)
                } else {
                    setFixedLengthStreamingMode(info.size)
                }
            }

            var lastNotifiedPct = -1
            var lastNotifiedTimeMs = 0L

            FileTransferManager.openStream(context, info.token)?.use { inputStream ->
                BufferedOutputStream(conn.outputStream, 64 * 1024).use { outStream ->
                    val onProgress: (Long) -> Unit = { sent ->
                        FileTransferManager.updateProgress(info.token, info.fileName, sent, info.size, "in_progress")
                        if (info.size > 0L) {
                            val pct = ((sent * 100L) / info.size).toInt().coerceIn(0, 100)
                            val now = System.currentTimeMillis()
                            if (pct != lastNotifiedPct && (now - lastNotifiedTimeMs >= 500L || pct == 100)) {
                                lastNotifiedPct = pct
                                lastNotifiedTimeMs = now
                                onNotificationUpdate("Sending ${info.fileName}: $pct%")
                            }
                        }
                    }

                    if (useEncryption) {
                        crypto.encryptStreamChunked(inputStream, outStream, onProgress)
                    } else {
                        copyStreamBounded(
                            input = inputStream,
                            output = outStream,
                            expectedSize = info.size,
                            requireExactSize = info.size > 0L,
                            onBytesCopied = onProgress
                        )
                    }
                    outStream.flush()
                }
            } ?: throw IllegalStateException("Cannot open input stream for ${info.fileName}")

            succeeded = conn.responseCode in 200..299
            onNotificationUpdate(if (succeeded) "Sent: ${info.fileName} ✓" else "Send failed: ${info.fileName}")
        } catch (e: Exception) {
            Log.e(TAG, "Outbound upload error for ${info.fileName}", e)
            onNotificationUpdate("Send failed: ${info.fileName}")
            succeeded = false
        } finally {
            conn?.disconnect()
            FileTransferManager.markTransferFinished(context, info.token, success = succeeded)
        }
    }

    fun fetchAndDownloadPendingTransfers() {
        if (!isAuthenticated) return
        val ip = connectedPeerIp ?: return
        val token = sessionToken ?: return

        scope.launch(Dispatchers.IO) {
            var conn: HttpURLConnection? = null
            try {
                conn = (URL("http://$ip:$PORT/transfers").openConnection() as HttpURLConnection).apply {
                    connectTimeout = 5_000
                    readTimeout = 10_000
                    requestMethod = "GET"
                    setRequestProperty("Authorization", "Bearer $token")
                }
                if (conn.responseCode != 200) return@launch
                val json = conn.inputStream.bufferedReader().use { it.readText() }
                val arr = JsonParser.parseString(json).asJsonArray
                for (el in arr) {
                    val obj = el.asJsonObject
                    val tToken = obj.get("token")?.asString ?: continue
                    val fileName = obj.get("fileName")?.asString ?: "file"
                    val mimeType = obj.get("mimeType")?.asString ?: "application/octet-stream"
                    val fileSize = obj.get("size")?.asLong ?: 0L
                    if (activeDownloadTokens.add(tToken)) {
                        try {
                            downloadSingleFile(ip, token, tToken, fileName, mimeType, fileSize)
                        } finally {
                            activeDownloadTokens.remove(tToken)
                        }
                    }
                }
            } catch (e: Exception) {
                Log.e(TAG, "Failed fetching pending transfers", e)
            } finally {
                conn?.disconnect()
            }
        }
    }

    private suspend fun downloadSingleFile(
        ip: String,
        authToken: String,
        transferToken: String,
        fileName: String,
        mimeType: String,
        fileSize: Long
    ) {
        if (fileSize < 0L || fileSize > FileTransferManager.MAX_TRANSFER_BYTES) return
        val cleanName = java.io.File(fileName).name.replace(Regex("[\\\\/:*?\"<>|]"), "_")
        val destination = StoragePreferences.openDestinationStream(context, cleanName, mimeType) ?: return

        transferRepo.addTransfer(
            fileName = cleanName,
            fileSize = fileSize,
            mimeType = mimeType,
            direction = "received",
            status = "in_progress",
            localUriOrPath = destination.uri.toString(),
            transferId = transferToken
        )
        FileTransferManager.updateProgress(transferToken, cleanName, 0L, fileSize, "in_progress")
        onNotificationUpdate("Receiving: $cleanName...")

        var conn: HttpURLConnection? = null
        var succeeded = false
        var lastNotifiedPct = -1
        var lastNotifiedTimeMs = 0L

        try {
            conn = (URL("http://$ip:$PORT/transfer/$transferToken").openConnection() as HttpURLConnection).apply {
                connectTimeout = 10_000
                readTimeout = 4 * 3600 * 1000
                requestMethod = "GET"
                setRequestProperty("Authorization", "Bearer $authToken")
            }
            if (conn.responseCode != 200) throw IOException("HTTP ${conn.responseCode}")

            val encMode = conn.getHeaderField("X-Encryption-Mode") ?: "NONE"
            val maxAllowed = if (fileSize > 0L) fileSize else FileTransferManager.MAX_TRANSFER_BYTES

            val totalRead = destination.outputStream.use { outStream ->
                BufferedInputStream(conn.inputStream, 64 * 1024).use { netIn ->
                    val onProgress: (Long) -> Unit = { received ->
                        FileTransferManager.updateProgress(transferToken, cleanName, received, fileSize, "in_progress")
                        if (fileSize > 0L) {
                            val pct = ((received * 100L) / fileSize).toInt().coerceIn(0, 100)
                            val now = System.currentTimeMillis()
                            if (pct != lastNotifiedPct && (now - lastNotifiedTimeMs >= 500L || pct == 100)) {
                                lastNotifiedPct = pct
                                lastNotifiedTimeMs = now
                                onNotificationUpdate("Receiving $cleanName: $pct%")
                            }
                        }
                    }
                    if (encMode == "CHUNKED_AES_GCM") {
                        crypto.decryptStreamChunked(netIn, outStream, maxPlainBytes = maxAllowed, onBytesProcessed = onProgress)
                    } else {
                        copyStreamBounded(
                            input = netIn,
                            output = outStream,
                            expectedSize = fileSize,
                            requireExactSize = fileSize > 0L,
                            onBytesCopied = onProgress
                        )
                    }
                }
            }

            if (fileSize > 0L && totalRead != fileSize) {
                throw IOException("Incomplete download: expected $fileSize, got $totalRead")
            }

            StoragePreferences.finalizeDestination(context, destination)
            FileTransferManager.updateProgress(transferToken, cleanName, totalRead, totalRead, "completed")
            transferRepo.updateTransferStatus(transferToken, "completed", destination.uri.toString())
            onNotificationUpdate("Received: $cleanName ✓")
            onFileReceivedNotify(cleanName, destination.uri, mimeType, connectedPeerName ?: "Peer")
            succeeded = true
        } catch (e: Exception) {
            Log.e(TAG, "Outbound download error for $cleanName", e)
            StoragePreferences.deleteDestination(context, destination)
            FileTransferManager.updateProgress(transferToken, cleanName, 0L, fileSize, "failed")
            transferRepo.updateTransferStatus(transferToken, "failed", null)
            onNotificationUpdate("Receive failed: $cleanName")
        } finally {
            conn?.disconnect()
            sendDeleteAck(ip, authToken, transferToken, if (succeeded) "completed" else "failed")
        }
    }

    private fun sendDeleteAck(ip: String, authToken: String, token: String, status: String) {
        var conn: HttpURLConnection? = null
        try {
            conn = (URL("http://$ip:$PORT/transfer/$token?status=$status").openConnection() as HttpURLConnection).apply {
                connectTimeout = 4_000
                readTimeout = 4_000
                requestMethod = "DELETE"
                setRequestProperty("Authorization", "Bearer $authToken")
            }
            conn.responseCode
        } catch (_: Exception) {
        } finally {
            conn?.disconnect()
        }
    }

    private suspend fun handleIncomingWsText(
        rawJson: String,
        authSignal: kotlinx.coroutines.CompletableDeferred<Boolean>,
        isDecrypted: Boolean = false
    ) {
        val obj = try {
            JsonParser.parseString(rawJson).asJsonObject
        } catch (_: Exception) {
            return
        }

        when (obj.get("type")?.asString) {
            "key_exchange" -> {
                val remotePub = obj.get("pubKey")?.asString ?: return
                val tok = obj.get("sessionToken")?.asString ?: return
                val netMode = obj.get("networkMode")?.asString ?: "SHARED_WIFI_LAN"
                val devId = obj.get("deviceId")?.asString ?: connectedPeerDeviceId ?: ""
                val devName = obj.get("deviceName")?.asString ?: connectedPeerName ?: connectedPeerIp ?: "Peer"
                val plat = obj.get("platform")?.asString ?: connectedPeerPlatform ?: "unknown"

                crypto.deriveSharedSecret(remotePub)
                sessionToken = tok
                isHotspotMode = netMode != "SHARED_WIFI_LAN"
                if (devId.isNotEmpty()) connectedPeerDeviceId = devId
                connectedPeerName = devName
                connectedPeerPlatform = plat

                if (devId.isNotEmpty()) {
                    trustedDeviceDao.insert(TrustedDevice(deviceId = devId, deviceName = devName, approvedAt = System.currentTimeMillis()))
                }

                _connectedPeerLabel.value = "$devName (${connectedPeerIp ?: ""})"
                if (!authSignal.isCompleted) authSignal.complete(true)
                onNotificationUpdate("🔒 Connected to $devName")
                onStateChanged()

                fetchAndDownloadPendingTransfers()
            }

            "encrypted" -> {
                if (!isAuthenticated) return
                val enc = obj.get("payload")?.asString ?: return
                val decrypted = crypto.decrypt(enc)
                handleIncomingWsText(decrypted, authSignal, isDecrypted = true)
            }

            "clipboard", null -> {
                if (!isAuthenticated || !isDecrypted) return
                val content = obj.get("content")?.asString ?: return
                val clipboardId = obj.get("clipboardId")?.asString ?: return
                val source = obj.get("source")?.asString ?: "peer"
                val senderId = obj.get("senderDeviceId")?.asString
                val senderName = obj.get("senderName")?.asString
                onClipboardPayload(clipboardId, source, senderId, senderName, content)
            }

            "files_available" -> {
                if (isAuthenticated && isDecrypted) fetchAndDownloadPendingTransfers()
            }

            "pong" -> Unit
        }
    }

    private fun isLocalIp(ip: String): Boolean {
        if (ip == "127.0.0.1" || ip == "::1") return true
        return getLocalAddresses().any { it.hostAddress == ip }
    }

    fun getGatewayCandidates(): List<String> {
        val candidates = LinkedHashSet<String>()
        StoragePreferences.getLastPeerIp(context)?.let { candidates.add(it) }
        val snapshot = collectRuntimeNetworkSnapshot(context)
        candidates.addAll(snapshot.clientGatewayIps)
        return candidates.filter { !isLocalIp(it) }
    }

    private fun getLocalAddresses(): List<Inet4Address> {
        val list = mutableListOf<Inet4Address>()
        try {
            val interfaces = NetworkInterface.getNetworkInterfaces() ?: return list
            for (iface in interfaces) {
                if (!iface.isUp || iface.isLoopback || iface.isPointToPoint) continue
                for (addr in iface.inetAddresses) {
                    if (addr is Inet4Address) list.add(addr)
                }
            }
        } catch (_: Exception) {}
        return list
    }

    fun getLocalSubnetIps(): List<String> {
        val result = LinkedHashSet<String>()
        val snapshot = collectRuntimeNetworkSnapshot(context)
        for (iface in snapshot.interfaces) {
            if (!iface.isUp || iface.isLoopback || iface.isPointToPoint) continue
            for (cidr in iface.ipv4Addresses) {
                result.addAll(enumerateSubnetPeerIps(cidr.address, cidr.prefixLength, maxHosts = 512))
            }
        }
        return result.toList()
    }

    private fun getSubnetBroadcastAddresses(): List<InetAddress> {
        val list = mutableListOf<InetAddress>()
        try {
            val interfaces = NetworkInterface.getNetworkInterfaces() ?: return list
            for (iface in interfaces) {
                if (!iface.isUp || iface.isLoopback) continue
                for (ifAddr in iface.interfaceAddresses) {
                    val bcast = ifAddr.broadcast
                    if (bcast is Inet4Address) list.add(bcast)
                }
            }
        } catch (_: Exception) {}
        return list
    }
}
