package com.example.devicesync

import android.app.Notification

import android.app.NotificationChannel

import android.app.NotificationManager

import android.app.PendingIntent

import android.app.Service

import android.content.ClipData

import android.content.ClipboardManager

import android.content.Context

import android.content.Intent

import android.net.Uri

import android.net.nsd.NsdManager

import android.net.nsd.NsdServiceInfo

import android.net.wifi.WifiManager

import android.os.Build

import android.os.IBinder

import android.os.PowerManager

import android.util.Log

import androidx.core.app.NotificationCompat

import com.example.devicesync.crypto.PeerTrustEvaluator

import com.example.devicesync.crypto.PeerTrustOutcome

import com.example.devicesync.crypto.SessionCrypto

import kotlinx.coroutines.sync.Mutex

import kotlinx.coroutines.sync.withLock

import kotlin.time.Duration.Companion.seconds

import com.example.devicesync.data.ClipboardRepository

import com.example.devicesync.data.StoragePreferences

import com.example.devicesync.data.SyncDatabase

import com.example.devicesync.data.TransferRepository

import com.example.devicesync.data.TrustedDevice

import com.example.devicesync.data.TrustedDeviceDao

import com.google.gson.Gson

import com.google.gson.JsonParser

import io.ktor.http.*

import io.ktor.server.application.*

import io.ktor.server.engine.*

import io.ktor.server.netty.*

import io.ktor.server.plugins.origin

import io.ktor.server.request.*

import io.ktor.server.response.*

import io.ktor.server.routing.*

import io.ktor.server.websocket.*

import io.ktor.utils.io.*

import io.ktor.utils.io.jvm.javaio.toInputStream

import io.ktor.websocket.*

import kotlinx.coroutines.*

import java.net.DatagramPacket

import java.net.DatagramSocket

import java.net.NetworkInterface

import java.net.URLEncoder

import java.util.UUID

import java.util.concurrent.ConcurrentHashMap

class SyncForegroundService : Service() {

    data class ClientSession(

        val session: WebSocketSession,

        val remoteIp: String,

        val isHotspot: Boolean,

        val crypto: SessionCrypto = SessionCrypto(),

        val sessionToken: String = UUID.randomUUID().toString(),

        @Volatile var deviceId: String = "",
        @Volatile var deviceName: String = "Peer",
        @Volatile var platform: String = "unknown",
        @Volatile var isApproved: Boolean = false,
        @Volatile var isHandshakePending: Boolean = false

    ) {
        val sendMutex: Mutex = Mutex()
        private val sentIconPackages = LinkedHashSet<String>()

        fun hasSentIconPackage(pkg: String): Boolean {
            if (pkg.isBlank()) return true
            synchronized(sentIconPackages) {
                if (sentIconPackages.remove(pkg)) {
                    sentIconPackages.add(pkg)
                    return true
                }
                return false
            }
        }

        fun markIconPackageSent(pkg: String) {
            if (pkg.isBlank()) return
            synchronized(sentIconPackages) {
                if (!sentIconPackages.contains(pkg)) {
                    while (sentIconPackages.size >= 50) {
                        val eldest = sentIconPackages.iterator().next()
                        sentIconPackages.remove(eldest)
                    }
                    sentIconPackages.add(pkg)
                }
            }
        }
    }

    data class ConnectionRequest(

        val sessionId: String,

        val deviceId: String,

        val deviceName: String,

        val platform: String = "unknown",

        val fingerprint: String = "",

        val onResult: (Boolean) -> Unit

    )

    companion object {

        private const val TAG = "SyncService"

        private const val CHANNEL_ID = "sync_channel"

        private const val TRANSFER_CHANNEL_ID = "transfer_channel"

        private const val CLIPBOARD_CHANNEL_ID = "clipboard_channel"

        private const val NOTIFICATION_ID = 1

        private const val CLIPBOARD_NOTIFICATION_ID = 2

        private const val PORT = 7777

        private val _connectedClients = ConcurrentHashMap<String, ClientSession>()
        @Volatile private var peerClientManager: PeerClientManager? = null
        @Volatile private var appContext: Context? = null
        val connectedPeerLabel = kotlinx.coroutines.flow.MutableStateFlow<String?>(null)

        fun refreshConnectedPeerLabel() {
            val serverPeer = _connectedClients.values.firstOrNull { it.isApproved && it.crypto.isEstablished }
            val clientLabel = peerClientManager?.takeIf { it.isAuthenticated }?.let { "${it.connectedPeerName ?: "Peer"} (${it.connectedPeerIp ?: ""})" }
            connectedPeerLabel.value = when {
                serverPeer != null -> "${serverPeer.deviceName} (${serverPeer.remoteIp})"
                clientLabel != null -> clientLabel
                else -> null
            }
        }

        fun getConnectedInboundPeers(): List<DiscoveredDevice> =
            _connectedClients.values
                .filter { it.isApproved && it.crypto.isEstablished }
                .map { DiscoveredDevice(ip = it.remoteIp, name = it.deviceName, platform = it.platform, deviceId = it.deviceId, isHotspot = it.isHotspot) }

        fun isInboundPeerConnected(ip: String): Boolean =
            _connectedClients.values.any { it.isApproved && it.crypto.isEstablished && it.remoteIp == ip }

        suspend fun discoverPeers(): List<DiscoveredDevice> = peerClientManager?.discoverPeers() ?: emptyList()

        suspend fun connectToPeer(ip: String): Boolean = peerClientManager?.connectToPeer(ip, manual = true) ?: false

        val lastPeerConnectError: String?
            get() = peerClientManager?.lastConnectError

        suspend fun manualDisconnect() {
            peerClientManager?.disconnect(manual = true)
            _connectedClients.entries.toList().forEach { (id, sess) ->
                _connectedClients.remove(id)
                sess.isApproved = false
                sess.crypto.reset()
                try { sess.session.close(CloseReason(CloseReason.Codes.NORMAL, "Manual disconnect")) } catch (_: Exception) {}
            }
            refreshConnectedPeerLabel()
        }

        private val _gson = Gson()

        // Tracks the last clipboard text written programmatically by DeviceSync (prevents echo loops)

        @Volatile

        private var lastProgrammaticClip: String? = null

        fun markLocalClipboardWrite(content: String) {

            lastProgrammaticClip = content

        }

        val pendingConnectionRequest = kotlinx.coroutines.flow.MutableStateFlow<ConnectionRequest?>(null)

        val connectedClientsCount: Int
            get() = _connectedClients.values.count { it.isApproved && it.crypto.isEstablished } +
                (if (peerClientManager?.isAuthenticated == true) 1 else 0)

        /**

         * Immediately revokes and closes any active WebSocket/HTTP sessions for the given deviceId (fixes SEC-01).

         */

        fun revokeAndDisconnectDevice(deviceId: String) {
            if (peerClientManager?.connectedPeerDeviceId == deviceId) {
                CoroutineScope(Dispatchers.IO).launch { peerClientManager?.disconnect(manual = true) }
            }

            val matching = _connectedClients.entries.filter { it.value.deviceId == deviceId }

            matching.forEach { (sessionId, clientSession) ->

                clientSession.isApproved = false

                clientSession.crypto.reset()

                _connectedClients.remove(sessionId)

                CoroutineScope(Dispatchers.IO).launch {

                    try {

                        clientSession.session.close(

                            CloseReason(CloseReason.Codes.VIOLATED_POLICY, "Device trust revoked")

                        )

                    } catch (_: Exception) { }

                }

            }

        }

        fun areAllClientsOnHotspot(): Boolean {
            val active = _connectedClients.values.filter { it.isApproved && it.crypto.isEstablished }
            if (active.isNotEmpty()) {
                return active.all { it.isHotspot }
            }
            peerClientManager?.takeIf { it.isAuthenticated }?.let { return it.isHotspotMode }
            return isLocalHotspotInterfaceActive()
        }

        fun isLocalHotspotInterfaceActive(): Boolean {
            return try {
                val snap = collectRuntimeNetworkSnapshot(appContext)
                snap.isWifiApEnabled || snap.interfaces.any { isLocalHotspotInterface(it) }
            } catch (_: Exception) {
                false
            }
        }

        fun isHotspotIp(remoteIp: String?): Boolean {
            if (remoteIp.isNullOrBlank()) return false
            val snap = collectRuntimeNetworkSnapshot(appContext)
            return isHotspotIp(
                remoteIp = remoteIp,
                interfaces = snap.interfaces,
                clientGatewayIps = snap.clientGatewayIps,
                isWifiApEnabled = snap.isWifiApEnabled
            )
        }

        fun hasConnectedWindowsPeer(): Boolean {
            if (_connectedClients.values.any { it.isApproved && it.crypto.isEstablished && it.platform.equals("windows", ignoreCase = true) }) {
                return true
            }
            val client = peerClientManager ?: return false
            return client.isAuthenticated && client.connectedPeerPlatform.equals("windows", ignoreCase = true)
        }

        private suspend fun sendEncryptedToClientSession(clientSession: ClientSession, json: String): Boolean {
            if (!clientSession.isApproved || !clientSession.crypto.isEstablished) return false
            return try {
                val res = withTimeoutOrNull(4_000L) {
                    clientSession.sendMutex.withLock {
                        if (!clientSession.isApproved || !clientSession.crypto.isEstablished) return@withLock false
                        val encrypted = clientSession.crypto.encrypt(json)
                        val envelope = _gson.toJson(mapOf("type" to "encrypted", "payload" to encrypted))
                        clientSession.session.send(Frame.Text(envelope))
                        true
                    }
                }
                res == true
            } catch (e: Exception) {
                Log.e(TAG, "Error sending encrypted frame to WebSocket client", e)
                false
            }
        }

        /**
         * Sends an AES-256-GCM encrypted JSON payload ONLY to approved, key-exchanged clients.
         * Never falls back to plaintext (fixes SEC-01 and SEC-03).
         */
        suspend fun sendEncryptedToAllClients(json: String) {
            coroutineScope {
                peerClientManager?.takeIf { it.isAuthenticated }?.let { client ->
                    launch { client.sendEncryptedPayload(json) }
                }
                for (clientSession in _connectedClients.values) {
                    if (clientSession.isApproved && clientSession.crypto.isEstablished) {
                        launch { sendEncryptedToClientSession(clientSession, json) }
                    }
                }
            }
        }

        /**
         * Sends a notification payload ONLY to authenticated peers whose verified platform is "windows".
         * Includes iconBase64 only on the first alert for that package in each individual session.
         */
        suspend fun sendNotificationToWindowsPeers(
            packageName: String,
            buildPayloadJson: (includeIcon: Boolean) -> String
        ) {
            coroutineScope {
                val client = peerClientManager
                if (client != null && client.isAuthenticated && client.connectedPeerPlatform.equals("windows", ignoreCase = true)) {
                    launch {
                        val needIcon = packageName.isNotBlank() && !client.hasSentIconPackage(packageName)
                        val json = buildPayloadJson(needIcon)
                        if (client.sendEncryptedPayload(json) && needIcon) {
                            client.markIconPackageSent(packageName)
                        }
                    }
                }

                for (clientSession in _connectedClients.values) {
                    if (clientSession.isApproved && clientSession.crypto.isEstablished && clientSession.platform.equals("windows", ignoreCase = true)) {
                        launch {
                            val needIcon = packageName.isNotBlank() && !clientSession.hasSentIconPackage(packageName)
                            val json = buildPayloadJson(needIcon)
                            if (sendEncryptedToClientSession(clientSession, json) && needIcon) {
                                clientSession.markIconPackageSent(packageName)
                            }
                        }
                    }
                }
            }
        }

        suspend fun sendNotificationDismissedToWindowsPeers(key: String) {
            if (key.isBlank()) return
            val json = _gson.toJson(mapOf("type" to "notification_dismissed", "key" to key))
            sendNotificationToWindowsPeers("") { json }
        }

        fun notifyFilesAvailable(transfers: List<FileTransferManager.TransferInfo>) {
            val client = peerClientManager
            if (_connectedClients.values.none { it.isApproved && it.crypto.isEstablished } && client != null && client.isAuthenticated) {
                client.uploadStagedTransfers(transfers)
                return
            }
            val payload = mapOf(
                "type" to "files_available",
                "count" to transfers.size,
                "transfers" to transfers.map {
                    mapOf(
                        "token" to it.token,
                        "fileName" to it.fileName,
                        "mimeType" to it.mimeType,
                        "size" to it.size
                    )
                }
            )
            val json = _gson.toJson(payload)
            CoroutineScope(Dispatchers.IO).launch {
                sendEncryptedToAllClients(json)
            }
        }

    }

    private var server: EmbeddedServer<NettyApplicationEngine, NettyApplicationEngine.Configuration>? = null

    private val serviceScope = CoroutineScope(Dispatchers.IO + SupervisorJob())

    private lateinit var clipboardRepo: ClipboardRepository

    private lateinit var transferRepo: TransferRepository

    private lateinit var trustedDeviceDao: TrustedDeviceDao

    private lateinit var clipboardManager: ClipboardManager

    private val gson = Gson()

    private val connectedClients get() = _connectedClients

    @Volatile

    private var lastSetContent: String? = null

    private var nsdManager: NsdManager? = null

    private var nsdRegistrationListener: NsdManager.RegistrationListener? = null

    private var udpSocket: DatagramSocket? = null

    private var multicastLock: WifiManager.MulticastLock? = null

    private var wifiLock: WifiManager.WifiLock? = null

    private var partialWakeLock: PowerManager.WakeLock? = null

    private fun acquireMulticastLock() {

        try {

            val wifiManager = applicationContext.getSystemService(Context.WIFI_SERVICE) as? WifiManager

            multicastLock = wifiManager?.createMulticastLock("Resonance:UdpDiscoveryLock")?.apply {

                setReferenceCounted(false)

                acquire()

            }

            @Suppress("DEPRECATION")
            val wifiMode = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                WifiManager.WIFI_MODE_FULL_LOW_LATENCY
            } else {
                WifiManager.WIFI_MODE_FULL_HIGH_PERF
            }
            wifiLock = wifiManager?.createWifiLock(wifiMode, "Resonance:WifiKeepAlive")?.apply {
                setReferenceCounted(false)
                acquire()
            }

            val pm = applicationContext.getSystemService(Context.POWER_SERVICE) as? PowerManager
            partialWakeLock = pm?.newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, "Resonance:SyncWakeLock")?.apply {
                setReferenceCounted(false)
                acquire()
            }

            Log.i(TAG, "Wi-Fi MulticastLock, WifiLock, and WakeLock acquired for persistent background sync")

        } catch (e: Exception) {

            Log.e(TAG, "Failed to acquire Multicast/Wake locks", e)

        }

    }

    override fun onCreate() {

        super.onCreate()
        appContext = applicationContext

        createNotificationChannels()

        startForeground(NOTIFICATION_ID, createNotification("Starting..."))

        val db = SyncDatabase.getInstance(applicationContext)

        clipboardRepo = ClipboardRepository(db.clipboardDao())

        transferRepo = TransferRepository(db.transferDao())

        trustedDeviceDao = db.trustedDeviceDao()

        clipboardManager = getSystemService(Context.CLIPBOARD_SERVICE) as ClipboardManager

        // Amendment A2: Clean up stale in_progress transfers older than 30 minutes

        serviceScope.launch {

            try {

                val cutoff = System.currentTimeMillis() - 30L * 60L * 1000L

                db.transferDao().failStaleTransfers(cutoff)

            } catch (e: Exception) {

                Log.w(TAG, "Failed to clean up stale transfers", e)

            }

        }

        startSignalingServer()

        startUdpBeaconResponder()

        registerNsdService()

        startClipboardListener()

        acquireMulticastLock()
        peerClientManager = PeerClientManager(
            context = applicationContext,
            scope = serviceScope,
            transferRepo = transferRepo,
            trustedDeviceDao = trustedDeviceDao,
            onClipboardPayload = { clipId, src, senderDevId, senderName, content ->
                val myId = StoragePreferences.getOrCreateDeviceId(applicationContext)
                if (senderDevId == null || senderDevId != myId) {
                    handleClipboardMessage(clipId, senderName ?: src, content)
                }
            },
            onNotificationUpdate = { msg -> updateNotification(msg) },
            onFileReceivedNotify = { name, uri, mime, peerName -> showFileReceivedNotification(name, uri, mime, peerName) },
            requestApproval = { sid, did, dname, plat, fp -> requestUserApproval(sid, did, dname, plat, fp) },
            onCancelApproval = { sid -> cancelPendingApproval(sid) },
            onStateChanged = { refreshConnectedPeerLabel() }
        )
        startBackgroundKeepaliveLoop()

    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int = START_STICKY

    override fun onTimeout(startId: Int, fgsType: Int) {
        Log.w(TAG, "Foreground service timeout reached for type $fgsType; stopping cleanly")
        stopSelf()
    }

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onDestroy() {

        val clientToClose = peerClientManager
        peerClientManager = null
        connectedPeerLabel.value = null
        if (clientToClose != null) {
            CoroutineScope(Dispatchers.IO).launch { clientToClose.disconnect(manual = false) }
        }
        super.onDestroy()

        serviceScope.cancel()

        server?.stop(1000, 2000)

        try { udpSocket?.close(); udpSocket = null } catch (_: Exception) {}

        unregisterNsdService()

        try { multicastLock?.release(); multicastLock = null } catch (_: Exception) {}
        try { if (wifiLock?.isHeld == true) wifiLock?.release(); wifiLock = null } catch (_: Exception) {}
        try { if (partialWakeLock?.isHeld == true) partialWakeLock?.release(); partialWakeLock = null } catch (_: Exception) {}

    }

    private fun registerNsdService() {

        try {

            nsdManager = getSystemService(Context.NSD_SERVICE) as? NsdManager

            val serviceInfo = NsdServiceInfo().apply {

                serviceName = "DeviceSync-${Build.MODEL ?: "Android"}"

                serviceType = "_devicesync._tcp."

                port = PORT

            }

            nsdRegistrationListener = object : NsdManager.RegistrationListener {

                override fun onServiceRegistered(serviceInfo: NsdServiceInfo) {

                    Log.d(TAG, "NSD service registered: ${serviceInfo.serviceName}")

                }

                override fun onRegistrationFailed(serviceInfo: NsdServiceInfo, errorCode: Int) {

                    Log.e(TAG, "NSD registration failed: $errorCode")

                }

                override fun onServiceUnregistered(serviceInfo: NsdServiceInfo) {

                    Log.d(TAG, "NSD service unregistered")

                }

                override fun onUnregistrationFailed(serviceInfo: NsdServiceInfo, errorCode: Int) {

                    Log.e(TAG, "NSD unregistration failed: $errorCode")

                }

            }

            nsdManager?.registerService(serviceInfo, NsdManager.PROTOCOL_DNS_SD, nsdRegistrationListener)

        } catch (e: Exception) {

            Log.e(TAG, "Failed to register NSD service: ${e.message}")

        }

    }

    private fun unregisterNsdService() {

        try {

            nsdRegistrationListener?.let { nsdManager?.unregisterService(it) }

            nsdRegistrationListener = null

        } catch (e: Exception) {

            Log.e(TAG, "Failed to unregister NSD service: ${e.message}")

        }

    }


    private fun startBackgroundKeepaliveLoop() {
        serviceScope.launch(Dispatchers.IO) {
            var deferCount = 0
            var sweepCycle = 0
            var lastNetSignature = ""
            val myId = StoragePreferences.getOrCreateDeviceId(applicationContext)
            while (isActive) {
                delay(8_000L)
                val client = peerClientManager ?: continue
                val currentNetSig = try {
                    val snap = collectRuntimeNetworkSnapshot(applicationContext)
                    snap.interfaces.joinToString(";") { it.name + ":" + it.ipv4Addresses.joinToString(",") { c -> "${c.address}/${c.prefixLength}" } }
                } catch (_: Exception) { "" }
                if (currentNetSig != lastNetSignature && lastNetSignature.isNotEmpty()) {
                    client.resetRejection()
                }
                lastNetSignature = currentNetSig

                if (connectedClientsCount > 0 ||
                    _connectedClients.values.any { it.isHandshakePending } ||
                    pendingConnectionRequest.value != null ||
                    client.isConnected ||
                    client.isAuthenticated ||
                    client.manuallyDisconnected ||
                    client.wasRejectedByPeer
                ) {
                    deferCount = 0
                    sweepCycle = 0
                    continue
                }
                // Do not fight as client if we are currently hosting a local hotspot AP
                if (isLocalHotspotInterfaceActive()) continue

                sweepCycle++
                val discoveredByIp = LinkedHashMap<String, DiscoveredDevice>()
                coroutineScope {
                    val udpTask = async { client.discoverViaUdpQuick(700) }
                    val nsdTask = async { client.discoverViaNsd(700) }
                    for (p in udpTask.await()) discoveredByIp[p.ip] = p
                    for (p in nsdTask.await()) discoveredByIp[p.ip] = p
                }

                val candidates = LinkedHashSet<String>()
                candidates.addAll(discoveredByIp.keys)
                candidates.addAll(client.getGatewayCandidates())

                var connected = false
                for (ip in candidates) {
                    val peer = client.probePeerHello(ip, timeoutMs = 600) ?: continue
                    val isTrusted = peer.deviceId.isNotEmpty() && trustedDeviceDao.countById(peer.deviceId) > 0
                    if (peer.isHotspot || isTrusted) {
                        if (!peer.isHotspot && peer.deviceId.isNotEmpty() && myId > peer.deviceId && deferCount < 1) {
                            deferCount++
                            break
                        }
                        deferCount = 0
                        connected = client.connectToPeer(ip, manual = false)
                        if (connected) break
                    }
                }

                // Periodically sweep local CIDR subnets if UDP broadcast & gateway probes didn't connect
                if (!connected && sweepCycle % 3 == 0) {
                    for (peer in client.discoverPeers()) {
                        val isTrusted = peer.deviceId.isNotEmpty() && trustedDeviceDao.countById(peer.deviceId) > 0
                        if (peer.isHotspot || isTrusted) {
                            if (!peer.isHotspot && peer.deviceId.isNotEmpty() && myId > peer.deviceId && deferCount < 1) {
                                deferCount++
                                break
                            }
                            deferCount = 0
                            if (client.connectToPeer(peer.ip, manual = false)) break
                        }
                    }
                }
            }
        }
    }

    private fun startUdpBeaconResponder() {

        serviceScope.launch(Dispatchers.IO) {

            try {

                val socket = DatagramSocket(null).apply {

                    reuseAddress = true

                    bind(java.net.InetSocketAddress(PORT))

                }

                udpSocket = socket

                val buffer = ByteArray(1024)

                while (isActive && !socket.isClosed) {

                    val packet = DatagramPacket(buffer, buffer.size)

                    socket.receive(packet)

                    val msg = String(packet.data, 0, packet.length, Charsets.UTF_8)

                    if (msg.contains("devicesync_ping") || msg.contains("discover")) {

                        val responseJson = gson.toJson(

                            mapOf(

                                "type" to "devicesync_pong",
                                "device" to StoragePreferences.getDeviceName(this@SyncForegroundService),
                                "deviceId" to StoragePreferences.getOrCreateDeviceId(this@SyncForegroundService),
                                "platform" to "android",

                                "port" to PORT,

                                "protocol" to "2.0"

                            )

                        )

                        val sendData = responseJson.toByteArray(Charsets.UTF_8)

                        val replyPacket = DatagramPacket(sendData, sendData.size, packet.socketAddress)

                        socket.send(replyPacket)

                    }

                }

            } catch (e: Exception) {

                if (isActive) Log.d(TAG, "UDP beacon responder ended: ${e.message}")

            }

        }

    }

    private fun startSignalingServer() {

        serviceScope.launch {

            try {

                server = embeddedServer(Netty, port = PORT, host = "0.0.0.0") {

                    install(WebSockets) {
                        pingPeriod = 25.seconds
                        timeout = 75.seconds
                        maxFrameSize = 1_048_576L
                    }

                    routing {

                        get("/hello") {

                            val remoteIp = call.request.origin.remoteHost

                            val isHotspot = isHotspotIp(remoteIp)

                            call.respondText(

                                gson.toJson(

                                    mapOf(

                                        "status" to "ok",

                                        "device" to StoragePreferences.getDeviceName(this@SyncForegroundService),
                                        "deviceId" to StoragePreferences.getOrCreateDeviceId(this@SyncForegroundService),
                                        "platform" to "android",
                                        "protocol" to "2.0",

                                        "networkMode" to if (isHotspot) "HOTSPOT_DIRECT" else "SHARED_WIFI_LAN",

                                        "features" to listOf("clipboard", "file_transfer", "file_upload", "e2ee")

                                    )

                                ),

                                ContentType.Application.Json

                            )

                        }

                        get("/transfers") {

                            val authHeader = call.request.headers["Authorization"]

                            val token = authHeader?.removePrefix("Bearer ")

                            if (token == null || !connectedClients.values.any { it.isApproved && it.sessionToken == token }) {

                                call.respondText("""{"error":"unauthorized"}""", ContentType.Application.Json, HttpStatusCode.Unauthorized)

                                return@get

                            }

                            val transfers = FileTransferManager.listTransfers().map {

                                mapOf(

                                    "token" to it.token,

                                    "fileName" to it.fileName,

                                    "mimeType" to it.mimeType,

                                    "size" to it.size

                                )

                            }

                            call.respondText(gson.toJson(transfers), ContentType.Application.Json)

                        }

                        get("/transfer/{token}") {

                            val authHeader = call.request.headers["Authorization"]

                            val sessionToken = authHeader?.removePrefix("Bearer ")

                            val clientSession = connectedClients.values.find { it.isApproved && it.sessionToken == sessionToken }

                            if (clientSession == null) {

                                call.respondText("""{"error":"unauthorized"}""", ContentType.Application.Json, HttpStatusCode.Unauthorized)

                                return@get

                            }

                            val token = call.parameters["token"] ?: run {

                                call.respondText("""{"error":"missing token"}""", ContentType.Application.Json, HttpStatusCode.BadRequest)

                                return@get

                            }

                            val info = FileTransferManager.getTransfer(token) ?: run {

                                call.respondText("""{"error":"not found"}""", ContentType.Application.Json, HttpStatusCode.NotFound)

                                return@get

                            }

                            val maxForSession = FileTransferManager.maxTransferBytesForNetwork(clientSession.isHotspot)

                            if (info.size > maxForSession) {

                                call.respondText("""{"error":"file exceeds network transfer limit"}""", ContentType.Application.Json, HttpStatusCode.PayloadTooLarge)

                                return@get

                            }

                            // Mode A (Hotspot client) = Raw stream; Mode B (Shared Wi-Fi client) = Chunked AES-256-GCM

                            val useEncryption = !clientSession.isHotspot

                            val encodedName = URLEncoder.encode(info.fileName, "UTF-8").replace("+", "%20")

                            val encryptionMode = if (useEncryption) "CHUNKED_AES_GCM" else "NONE"

                            call.response.header(HttpHeaders.ContentDisposition, "attachment; filename*=UTF-8''$encodedName")

                            call.response.header("X-File-Size", info.size.toString())

                            call.response.header("X-Encryption-Mode", encryptionMode)

                            var lastNotifiedPct = -1

                            var lastNotifiedTimeMs = 0L

                            updateNotification("Sending: ${info.fileName}...")

                            try {

                                call.respondOutputStream(

                                    contentType = ContentType.parse(info.mimeType),

                                    status = HttpStatusCode.OK

                                ) {

                                    withContext(Dispatchers.IO) {

                                        FileTransferManager.openStream(applicationContext, token)?.use { inputStream ->

                                            if (useEncryption) {

                                                clientSession.crypto.encryptStreamChunked(inputStream, this@respondOutputStream) { bytesSent ->

                                                    FileTransferManager.updateProgress(

                                                        token = token,

                                                        fileName = info.fileName,

                                                        bytesTransferred = bytesSent,

                                                        totalBytes = info.size,

                                                        status = "in_progress"

                                                    )

                                                    if (info.size > 0L) {

                                                        val pct = ((bytesSent * 100L) / info.size).toInt()

                                                        val now = System.currentTimeMillis()

                                                        if (pct != lastNotifiedPct && (now - lastNotifiedTimeMs >= 500L || pct == 100)) {

                                                            lastNotifiedPct = pct

                                                            lastNotifiedTimeMs = now

                                                            updateNotification("Sending ${info.fileName}: $pct%")

                                                        }

                                                    }

                                                }

                                            } else {

                                                val buffer = ByteArray(64 * 1024)

                                                var totalSent = 0L

                                                while (true) {

                                                    val read = inputStream.read(buffer)

                                                    if (read <= 0) break

                                                    this@respondOutputStream.write(buffer, 0, read)

                                                    totalSent += read

                                                    FileTransferManager.updateProgress(

                                                        token = token,

                                                        fileName = info.fileName,

                                                        bytesTransferred = totalSent,

                                                        totalBytes = info.size,

                                                        status = "in_progress"

                                                    )

                                                    if (info.size > 0L) {

                                                        val pct = ((totalSent * 100L) / info.size).toInt()

                                                        val now = System.currentTimeMillis()

                                                        if (pct != lastNotifiedPct && (now - lastNotifiedTimeMs >= 500L || pct == 100)) {

                                                            lastNotifiedPct = pct

                                                            lastNotifiedTimeMs = now

                                                            updateNotification("Sending ${info.fileName}: $pct%")

                                                        }

                                                    }

                                                }

                                                this@respondOutputStream.flush()

                                            }

                                        } ?: throw IllegalStateException("Cannot open input stream for ${info.uri}")

                                    }

                                }

                                Log.i(TAG, "Streamed ${info.fileName} (${info.size} bytes, mode=$encryptionMode)")

                            } catch (e: Exception) {

                                Log.e(TAG, "Stream interrupted for token $token (will allow client retry)", e)

                                FileTransferManager.updateProgress(token, info.fileName, 0L, info.size, "in_progress")

                                updateNotification("Send interrupted: ${info.fileName} (retrying...)")

                            }

                        }

                        delete("/transfer/{token}") {

                            val authHeader = call.request.headers["Authorization"]

                            val sessionToken = authHeader?.removePrefix("Bearer ")

                            if (sessionToken == null || !connectedClients.values.any { it.isApproved && it.sessionToken == sessionToken }) {

                                call.respondText("""{"error":"unauthorized"}""", ContentType.Application.Json, HttpStatusCode.Unauthorized)

                                return@delete

                            }

                            val token = call.parameters["token"]

                            val outcome = call.request.queryParameters["status"] ?: "completed"

                            if (token != null) {

                                val info = FileTransferManager.getTransfer(token)

                                val succeeded = outcome != "failed"

                                FileTransferManager.markTransferFinished(applicationContext, token, success = succeeded)

                                if (info != null) {

                                    val msg = if (succeeded) "Sent: ${info.fileName} ✓" else "Send failed: ${info.fileName}"
                                    updateNotification(msg)
                                    if (!succeeded) {
                                        FileTransferManager.reportTransferFailure(msg)
                                    }

                                }

                                call.respondText(gson.toJson(mapOf("status" to if (succeeded) "completed" else "failed")), ContentType.Application.Json)

                            } else {

                                call.respondText("""{"error":"missing token"}""", ContentType.Application.Json, HttpStatusCode.BadRequest)

                            }

                        }

                        // ─── File Upload Endpoint (Windows -> Android) ──────

                        post("/upload") {

                            val authHeader = call.request.headers["Authorization"]

                            val sessionToken = authHeader?.removePrefix("Bearer ")

                            val clientSession = connectedClients.values.find { it.isApproved && it.sessionToken == sessionToken }

                            if (clientSession == null) {

                                call.respondText("""{"error":"unauthorized"}""", ContentType.Application.Json, HttpStatusCode.Unauthorized)

                                return@post

                            }

                            val maxForSession = FileTransferManager.maxTransferBytesForNetwork(clientSession.isHotspot)

                            val sizeValidation = validateUploadFileSize(call.request.header("X-File-Size"), maxTransferBytes = maxForSession)

                            if (sizeValidation is UploadSizeValidation.Invalid) {

                                call.respondText(

                                    gson.toJson(mapOf("error" to sizeValidation.errorMessage)),

                                    ContentType.Application.Json,

                                    HttpStatusCode.fromValue(sizeValidation.statusCode)

                                )

                                return@post

                            }

                            val fileSize = (sizeValidation as UploadSizeValidation.Valid).fileSize

                            val encValidation = validateUploadEncryptionMode(

                                isHotspot = clientSession.isHotspot,

                                rawMode = call.request.header("X-Encryption-Mode")

                            )

                            if (encValidation is UploadEncryptionValidation.Invalid) {

                                call.respondText(

                                    gson.toJson(mapOf("error" to encValidation.errorMessage)),

                                    ContentType.Application.Json,

                                    HttpStatusCode.fromValue(encValidation.statusCode)

                                )

                                return@post

                            }

                            val useChunkedAesGcm = (encValidation as UploadEncryptionValidation.Valid).useChunkedAesGcm

                            val rawFileName = call.request.header("X-File-Name") ?: "file_${System.currentTimeMillis()}"

                            val decodedFileName = java.net.URLDecoder.decode(rawFileName, "UTF-8")

                            val fileName = java.io.File(decodedFileName).name.replace(Regex("[\\\\/:*?\"<>|]"), "_")

                            val mimeType = call.request.header("Content-Type") ?: "application/octet-stream"

                            val destination = StoragePreferences.openDestinationStream(

                                applicationContext, fileName, mimeType

                            )

                            if (destination == null) {

                                call.respondText("""{"error":"cannot create destination file"}""", ContentType.Application.Json, HttpStatusCode.InternalServerError)

                                return@post

                            }

                            val clientTransferId = call.request.header("X-Transfer-Id")?.takeIf { it.isNotBlank() }

                            val transferId = clientTransferId ?: UUID.randomUUID().toString()

                            transferRepo.addTransfer(

                                fileName = fileName,

                                fileSize = fileSize,

                                mimeType = mimeType,

                                direction = "received",

                                status = "in_progress",

                                localUriOrPath = destination.uri.toString(),

                                transferId = transferId

                            )

                            FileTransferManager.updateProgress(transferId, fileName, 0L, fileSize, "in_progress")

                            updateNotification("Receiving: $fileName...")

                            var lastNotifiedPct = -1

                            var lastNotifiedTimeMs = 0L

                            val maxAllowedBytes = minOf(fileSize, maxForSession)

                            try {

                                val totalRead = withContext(Dispatchers.IO) {

                                    destination.outputStream.use { outStream ->

                                        call.receiveChannel().toInputStream().use { netIn ->

                                            val onProgress: (Long) -> Unit = { bytesTransferred ->

                                                FileTransferManager.updateProgress(transferId, fileName, bytesTransferred, fileSize, "in_progress")

                                                val pct = ((bytesTransferred * 100L) / fileSize).toInt().coerceIn(0, 100)

                                                val now = System.currentTimeMillis()

                                                if (pct != lastNotifiedPct && (now - lastNotifiedTimeMs >= 500L || pct == 100)) {

                                                    lastNotifiedPct = pct

                                                    lastNotifiedTimeMs = now

                                                    updateNotification("Receiving $fileName: $pct%")

                                                }

                                            }

                                            if (useChunkedAesGcm) {

                                                clientSession.crypto.decryptStreamChunked(

                                                    input = netIn,

                                                    output = outStream,

                                                    maxPlainBytes = maxAllowedBytes,

                                                    onBytesProcessed = onProgress

                                                )

                                            } else {

                                                copyStreamBounded(

                                                    input = netIn,

                                                    output = outStream,

                                                    expectedSize = fileSize,

                                                    maxTransferBytes = maxForSession,

                                                    onBytesCopied = onProgress

                                                )

                                            }

                                        }

                                    }

                                }

                                if (totalRead != fileSize) {

                                    throw UploadBoundsException(

                                        statusCode = HttpStatusCode.BadRequest.value,

                                        message = "Incomplete upload: expected $fileSize bytes, got $totalRead"

                                    )

                                }

                                StoragePreferences.finalizeDestination(applicationContext, destination)

                                FileTransferManager.updateProgress(transferId, fileName, totalRead, totalRead, "completed")

                                transferRepo.updateTransferStatus(transferId, "completed", destination.uri.toString())

                                updateNotification("Received: $fileName ✓")

                                showFileReceivedNotification(fileName, destination.uri, mimeType)

                                call.respondText(

                                    gson.toJson(mapOf("status" to "received", "fileName" to fileName, "bytes" to totalRead)),

                                    ContentType.Application.Json

                                )

                            } catch (e: Exception) {

                                Log.e(TAG, "Error handling file upload", e)

                                StoragePreferences.deleteDestination(applicationContext, destination)

                                FileTransferManager.updateProgress(transferId, fileName, 0L, fileSize, "failed")

                                transferRepo.updateTransferStatus(transferId, "failed", null)

                                val failMsg = "Receive failed: $fileName"
                                updateNotification(failMsg)
                                FileTransferManager.reportTransferFailure(failMsg)

                                val status = when (e) {

                                    is UploadBoundsException -> HttpStatusCode.fromValue(e.statusCode)

                                    is SecurityException, is javax.crypto.AEADBadTagException, is java.io.EOFException -> HttpStatusCode.BadRequest

                                    else -> HttpStatusCode.InternalServerError

                                }

                                try {

                                    call.respondText(

                                        gson.toJson(mapOf("error" to "upload failed: ${e.message}")),

                                        ContentType.Application.Json,

                                        status

                                    )

                                } catch (_: Exception) { }

                            }

                        }

                        webSocket("/sync") {

                            val sessionId = UUID.randomUUID().toString()

                            val remoteIp = call.request.origin.remoteHost

                            val clientSession = ClientSession(

                                session = this,

                                remoteIp = remoteIp,

                                isHotspot = isHotspotIp(remoteIp)

                            )

                            connectedClients[sessionId] = clientSession

                            Log.i(TAG, "Windows client connected: $sessionId ($remoteIp, hotspot=${clientSession.isHotspot})")

                            try {

                                for (frame in incoming) {

                                    if (frame is Frame.Text) {

                                        val text = frame.readText()

                                        try {

                                            routeMessage(sessionId, text)

                                        } catch (e: Exception) {

                                            Log.e(TAG, "Error routing WebSocket message", e)

                                        }

                                    }

                                }

                            } finally {

                                if (!clientSession.isApproved && pendingConnectionRequest.value?.sessionId == sessionId) {

                                    pendingConnectionRequest.value?.onResult?.invoke(false)

                                    pendingConnectionRequest.value = null

                                }

                                clientSession.crypto.reset()

                                connectedClients.remove(sessionId)

                                Log.i(TAG, "Windows client disconnected: $sessionId")

                                updateNotification("Windows disconnected")
                                refreshConnectedPeerLabel()

                            }

                        }

                    }

                }.start(wait = false)

                Log.i(TAG, "Signaling server started on port $PORT")

                updateNotification("Server running on :$PORT")

            } catch (e: Exception) {

                Log.e(TAG, "Failed to start server", e)

            }

        }

    }

    private suspend fun routeMessage(sessionId: String, rawJson: String, isDecrypted: Boolean = false) {

        val jsonObj = try {

            JsonParser.parseString(rawJson).asJsonObject

        } catch (e: Exception) {

            Log.w(TAG, "Non-JSON WebSocket message: $rawJson")

            return

        }

        val type = jsonObj.get("type")?.asString

        val clientSession = connectedClients[sessionId] ?: return

        when (type) {

            "key_exchange" -> {
                if (isDecrypted || clientSession.isApproved || clientSession.isHandshakePending) return

                val remotePubKey = jsonObj.get("pubKey")?.asString ?: ""
                val deviceId = (jsonObj.get("deviceId")?.asString ?: "").trim()
                val deviceName = jsonObj.get("deviceName")?.asString ?: "Unknown Peer"
                val platform = jsonObj.get("platform")?.asString ?: "unknown"
                val identityPubKey = jsonObj.get("identityPubKey")?.asString ?: ""
                val keySig = jsonObj.get("keySig")?.asString ?: ""

                val pinned = if (deviceId.isNotBlank()) trustedDeviceDao.getById(deviceId) else null
                when (val outcome = PeerTrustEvaluator.evaluateKeyExchange(
                    deviceId = deviceId,
                    platform = platform,
                    ephPubKey = remotePubKey,
                    identityPubKey = identityPubKey,
                    keySig = keySig,
                    networkMode = null,
                    pinnedRecord = pinned
                )) {
                    is PeerTrustOutcome.Rejected -> {
                        Log.w(TAG, "Rejected inbound key_exchange ($sessionId): ${outcome.reason}")
                        clientSession.session.close(CloseReason(CloseReason.Codes.VIOLATED_POLICY, outcome.reason))
                        return
                    }
                    is PeerTrustOutcome.Trusted -> {
                        if (shouldDropForSplitBrain(clientSession, deviceId)) return
                        trustedDeviceDao.insert(
                            TrustedDevice(
                                deviceId = deviceId,
                                deviceName = deviceName,
                                approvedAt = System.currentTimeMillis(),
                                platform = outcome.normalizedPlatform,
                                identityKey = identityPubKey
                            )
                        )
                        completeInboundKeyExchange(sessionId, clientSession, deviceId, deviceName, outcome.normalizedPlatform, remotePubKey)
                    }
                    is PeerTrustOutcome.NeedsApproval -> {
                        clientSession.isHandshakePending = true
                        serviceScope.launch {
                            try {
                                val approved = requestUserApproval(sessionId, deviceId, deviceName, outcome.normalizedPlatform, outcome.fingerprint)
                                if (!approved || connectedClients[sessionId] !== clientSession) {
                                    clientSession.session.close(CloseReason(CloseReason.Codes.VIOLATED_POLICY, "Connection rejected"))
                                    return@launch
                                }
                                if (shouldDropForSplitBrain(clientSession, deviceId)) return@launch
                                trustedDeviceDao.insert(
                                    TrustedDevice(
                                        deviceId = deviceId,
                                        deviceName = deviceName,
                                        approvedAt = System.currentTimeMillis(),
                                        platform = outcome.normalizedPlatform,
                                        identityKey = identityPubKey
                                    )
                                )
                                completeInboundKeyExchange(sessionId, clientSession, deviceId, deviceName, outcome.normalizedPlatform, remotePubKey)
                            } catch (e: Exception) {
                                Log.e(TAG, "Inbound approval failed for $sessionId", e)
                                try { clientSession.session.close(CloseReason(CloseReason.Codes.VIOLATED_POLICY, "Handshake error")) } catch (_: Exception) {}
                            } finally {
                                clientSession.isHandshakePending = false
                            }
                        }
                    }
                }
            }

            "encrypted" -> {

                if (isDecrypted || !clientSession.isApproved || !clientSession.crypto.isEstablished) {

                    Log.w(TAG, "Rejected encrypted frame on session $sessionId (isDecrypted=$isDecrypted)")

                    return

                }

                val encryptedPayload = jsonObj.get("payload")?.asString ?: return

                val decrypted = try {
                    clientSession.crypto.decrypt(encryptedPayload)
                } catch (e: Exception) {
                    Log.w(TAG, "Decrypt failed on session $sessionId: ${e.message}")
                    return
                }

                routeMessage(sessionId, decrypted, isDecrypted = true)

            }

            "notification", "notification_dismissed" -> {
                // Strictly one-way (Android -> Windows); ignore any inbound notification packets safely
                Log.d(TAG, "Ignoring inbound $type packet on Android host")
            }

            "clipboard" -> {
                if (!clientSession.isApproved || !isDecrypted) return
                val clipboardId = jsonObj.get("clipboardId")?.asString ?: return
                val source = jsonObj.get("source")?.asString ?: return
                val senderDeviceId = jsonObj.get("senderDeviceId")?.asString
                val senderName = jsonObj.get("senderName")?.asString
                val content = jsonObj.get("content")?.asString ?: return
                if (senderDeviceId == null || senderDeviceId != StoragePreferences.getOrCreateDeviceId(applicationContext)) {
                    handleClipboardMessage(clipboardId, senderName ?: source, content)
                }
            }

            "ping" -> {

                val pong = gson.toJson(mapOf("type" to "pong"))

                clientSession.sendMutex.withLock {
                    clientSession.session.send(Frame.Text(pong))
                }

            }

            "pong" -> Unit

            "files_available" -> Unit

            null -> {

                if (!clientSession.isApproved || !isDecrypted) return

                val payload = gson.fromJson(rawJson, ClipboardPayload::class.java)

                if (payload.clipboardId != null && payload.content != null && payload.source != null) {
                    if (payload.senderDeviceId == null || payload.senderDeviceId != StoragePreferences.getOrCreateDeviceId(applicationContext)) {
                        handleClipboardMessage(payload.clipboardId, payload.senderName ?: payload.source, payload.content)
                    }
                }

            }

        }

    }

    private suspend fun handleClipboardMessage(clipboardId: String, source: String, content: String) {

        val inserted = clipboardRepo.addItem(

            content = content,

            source = source,

            clipboardId = clipboardId

        )

        if (inserted) {

            markLocalClipboardWrite(content)

            withContext(Dispatchers.Main) {

                try {

                    val clip = ClipData.newPlainText("sync", content)

                    clipboardManager.setPrimaryClip(clip)

                } catch (e: Exception) {

                    Log.w(TAG, "Direct setPrimaryClip skipped by OS: ${e.message}")

                }

            }

            updateNotification("Received: ${content.take(30)}...")

            showClipboardReceivedNotification(content, source)

        }

    }

    private fun startClipboardListener() {

        clipboardManager.addPrimaryClipChangedListener {

            serviceScope.launch {

                try {

                    val clip = withContext(Dispatchers.Main) { clipboardManager.primaryClip }

                    val text = clip?.getItemAt(0)?.text?.toString() ?: return@launch

                    // Ignore clipboard changes that originated from Windows or our own Copy buttons

                    if (text == lastProgrammaticClip) {

                        return@launch

                    }

                    val newId = UUID.randomUUID().toString()

                    val inserted = clipboardRepo.addItem(

                        content = text,

                        source = "android",

                        clipboardId = newId

                    )

                    if (inserted) {

                        lastProgrammaticClip = text

                        val payload = ClipboardPayload(
                            clipboardId = newId,
                            source = "android",
                            content = text,
                            senderDeviceId = StoragePreferences.getOrCreateDeviceId(applicationContext),
                            senderName = StoragePreferences.getDeviceName(applicationContext)
                        )

                        sendEncryptedToAllClients(gson.toJson(payload))

                        updateNotification("Sent: ${text.take(30)}...")

                    }

                } catch (e: Exception) {

                    Log.e(TAG, "Error in clipboard listener", e)

                }

            }

        }

    }

    private fun createNotificationChannels() {

        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {

            val manager = getSystemService(NotificationManager::class.java)

            val syncChannel = NotificationChannel(

                CHANNEL_ID,

                "Sync Agent Service",

                NotificationManager.IMPORTANCE_LOW

            ).apply {

                description = "Local Device Sync Agent background service"

            }

            manager.createNotificationChannel(syncChannel)

            val transferChannel = NotificationChannel(

                TRANSFER_CHANNEL_ID,

                "File Transfers",

                NotificationManager.IMPORTANCE_HIGH

            ).apply {

                description = "Notifications for received files"

            }

            manager.createNotificationChannel(transferChannel)

            val clipboardChannel = NotificationChannel(

                CLIPBOARD_CHANNEL_ID,

                "Clipboard Sync",

                NotificationManager.IMPORTANCE_HIGH

            ).apply {

                description = "Notifications with quick copy action for text received from PC"

            }

            manager.createNotificationChannel(clipboardChannel)

        }

    }

    private fun createNotification(statusText: String): Notification {

        return NotificationCompat.Builder(this, CHANNEL_ID)

            .setContentTitle("DeviceSync")

            .setContentText(statusText)

            .setSmallIcon(android.R.drawable.ic_menu_share)

            .setOngoing(true)

            .build()

    }

    private fun updateNotification(statusText: String) {

        val notification = createNotification(statusText)

        val manager = getSystemService(NotificationManager::class.java)

        manager.notify(NOTIFICATION_ID, notification)

    }

    private fun showFileReceivedNotification(fileName: String, uri: Uri, mimeType: String, peerName: String = "Peer Device") {

        val viewIntent = Intent(Intent.ACTION_VIEW).apply {

            setDataAndType(uri, mimeType)

            flags = Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_ACTIVITY_NEW_TASK

        }

        val pendingIntent = PendingIntent.getActivity(

            this,

            fileName.hashCode(),

            viewIntent,

            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE

        )

        val notification = NotificationCompat.Builder(this, TRANSFER_CHANNEL_ID)

            .setContentTitle("File Received 📥")

            .setContentText("$fileName from $peerName")

            .setSmallIcon(android.R.drawable.stat_sys_download_done)

            .setContentIntent(pendingIntent)

            .setAutoCancel(true)

            .build()

        val manager = getSystemService(NotificationManager::class.java)

        manager.notify((System.currentTimeMillis() % 10000).toInt() + 100, notification)

    }

    private suspend fun shouldDropForSplitBrain(clientSession: ClientSession, deviceId: String): Boolean {
        val outbound = peerClientManager
        if (outbound != null && outbound.isConnected && outbound.connectedPeerDeviceId == deviceId) {
            val myId = StoragePreferences.getOrCreateDeviceId(applicationContext)
            if (myId < deviceId) {
                clientSession.session.close(CloseReason(CloseReason.Codes.NORMAL, "Deterministic client tie-breaker"))
                return true
            } else {
                outbound.disconnect(manual = false)
            }
        }
        return false
    }

    private suspend fun completeInboundKeyExchange(
        sessionId: String,
        clientSession: ClientSession,
        deviceId: String,
        deviceName: String,
        normalizedPlatform: String,
        remotePubKey: String
    ) {
        clientSession.deviceId = deviceId
        clientSession.deviceName = deviceName
        clientSession.platform = normalizedPlatform
        clientSession.crypto.generateKeyPair()
        clientSession.crypto.deriveSharedSecret(remotePubKey)

        val ephPub = clientSession.crypto.getPublicKeyBase64()
        val netMode = if (clientSession.isHotspot) "HOTSPOT_DIRECT" else "SHARED_WIFI_LAN"
        val myId = StoragePreferences.getOrCreateDeviceId(applicationContext)
        val (idPub, idPriv) = StoragePreferences.getOrCreateIdentityKeyPair(applicationContext)
        val transcript = SessionCrypto.buildKeyExchangeTranscript(myId, "android", idPub, ephPub, netMode)
        val keySig = SessionCrypto.signTranscript(idPriv, transcript)

        val response = gson.toJson(
            mapOf(
                "type" to "key_exchange",
                "pubKey" to ephPub,
                "identityPubKey" to idPub,
                "keySig" to keySig,
                "sessionToken" to clientSession.sessionToken,
                "networkMode" to netMode,
                "deviceId" to myId,
                "deviceName" to StoragePreferences.getDeviceName(applicationContext),
                "platform" to "android"
            )
        )

        clientSession.sendMutex.withLock {
            clientSession.isApproved = true
            clientSession.session.send(Frame.Text(response))
        }

        Log.i(TAG, "Key exchange completed with session $sessionId (hotspot=${clientSession.isHotspot}, platform=$normalizedPlatform)")
        updateNotification("🔒 Connected to ${clientSession.deviceName}")
        refreshConnectedPeerLabel()
    }

    private suspend fun requestUserApproval(
        sessionId: String,
        deviceId: String,
        deviceName: String,
        platform: String,
        fingerprint: String
    ): Boolean {
        pendingConnectionRequest.value?.onResult?.invoke(false)
        val deferred = CompletableDeferred<Boolean>()
        pendingConnectionRequest.value = ConnectionRequest(
            sessionId = sessionId,
            deviceId = deviceId,
            deviceName = deviceName,
            platform = platform,
            fingerprint = fingerprint
        ) { result ->
            deferred.complete(result)
            if (pendingConnectionRequest.value?.sessionId == sessionId) {
                pendingConnectionRequest.value = null
            }
        }

        showConnectionRequestNotification(deviceName, fingerprint)
        return try {
            withTimeoutOrNull(60_000L) { deferred.await() } ?: false
        } finally {
            cancelPendingApproval(sessionId)
            cancelConnectionRequestNotification()
        }
    }

    private fun cancelPendingApproval(sessionId: String) {
        val current = pendingConnectionRequest.value
        if (current != null && current.sessionId == sessionId) {
            current.onResult(false)
            if (pendingConnectionRequest.value?.sessionId == sessionId) {
                pendingConnectionRequest.value = null
            }
        }
        cancelConnectionRequestNotification()
    }

    private fun showConnectionRequestNotification(deviceName: String, fingerprint: String = "") {
        val openAppIntent = Intent(this, MainActivity::class.java).apply {
            flags = Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_SINGLE_TOP
        }
        val pendingOpenAppIntent = PendingIntent.getActivity(
            this, 3, openAppIntent,
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )
        val detail = if (fingerprint.isNotBlank()) {
            "$deviceName (Key: $fingerprint) wants to pair — tap to Approve or Decline"
        } else {
            "$deviceName wants to pair — tap to Approve or Decline"
        }
        val notification = NotificationCompat.Builder(this, CLIPBOARD_CHANNEL_ID)
            .setContentTitle("🔗 Connection Request")
            .setContentText(detail)
            .setSmallIcon(android.R.drawable.ic_menu_share)
            .setContentIntent(pendingOpenAppIntent)
            .setPriority(NotificationCompat.PRIORITY_HIGH)
            .setAutoCancel(true)
            .build()
        getSystemService(NotificationManager::class.java).notify(3, notification)
    }

    private fun cancelConnectionRequestNotification() {
        getSystemService(NotificationManager::class.java).cancel(3)
    }

    private fun showClipboardReceivedNotification(content: String, sourceLabel: String = "Peer") {

        val copyIntent = Intent(this, ClipboardCopyActivity::class.java).apply {

            putExtra(ClipboardCopyActivity.EXTRA_CONTENT, content)

            flags = Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_CLEAR_TOP

        }

        val pendingCopyIntent = PendingIntent.getActivity(

            this,

            (System.currentTimeMillis() % 10000).toInt(),

            copyIntent,

            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE

        )

        val openAppIntent = Intent(this, MainActivity::class.java).apply {

            flags = Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_SINGLE_TOP

        }

        val pendingOpenAppIntent = PendingIntent.getActivity(

            this,

            0,

            openAppIntent,

            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE

        )

        val notification = NotificationCompat.Builder(this, CLIPBOARD_CHANNEL_ID)

            .setContentTitle("📋 $sourceLabel Clipboard")

            .setContentText(content)

            .setStyle(NotificationCompat.BigTextStyle().bigText(content))

            .setSmallIcon(android.R.drawable.ic_menu_set_as)

            .setContentIntent(pendingOpenAppIntent)

            .addAction(

                android.R.drawable.ic_menu_set_as,

                "📋 Copy to Clipboard",

                pendingCopyIntent

            )

            .setAutoCancel(true)

            .setPriority(NotificationCompat.PRIORITY_HIGH)

            .build()

        val manager = getSystemService(NotificationManager::class.java)

        manager.notify(CLIPBOARD_NOTIFICATION_ID, notification)

    }

}

data class ClipboardPayload(
    val clipboardId: String? = null,
    val source: String? = null,
    val content: String? = null,
    val type: String = "clipboard",
    val senderDeviceId: String? = null,
    val senderName: String? = null
)

