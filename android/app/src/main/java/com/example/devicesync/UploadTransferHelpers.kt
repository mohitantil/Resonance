package com.example.devicesync

import android.content.Context
import android.net.ConnectivityManager
import android.net.NetworkCapabilities
import android.net.wifi.WifiManager
import android.os.Build
import java.io.InputStream
import java.io.OutputStream
import java.net.Inet4Address
import java.net.NetworkInterface

internal class UploadBoundsException(
    val statusCode: Int,
    message: String
) : Exception(message)

internal sealed class UploadSizeValidation {
    data class Valid(val fileSize: Long) : UploadSizeValidation()
    data class Invalid(val statusCode: Int, val errorMessage: String) : UploadSizeValidation()
}

internal sealed class UploadEncryptionValidation {
    data class Valid(val useChunkedAesGcm: Boolean) : UploadEncryptionValidation()
    data class Invalid(val statusCode: Int, val errorMessage: String) : UploadEncryptionValidation()
}

private fun formatLimitExceededMessage(maxTransferBytes: Long): String {
    val oneGb = 1024L * 1024L * 1024L
    return if (maxTransferBytes > 0L && maxTransferBytes % oneGb == 0L) {
        "file exceeds ${maxTransferBytes / oneGb}GB limit"
    } else {
        "file exceeds transfer limit"
    }
}

internal fun validateUploadFileSize(
    rawHeader: String?,
    maxTransferBytes: Long = FileTransferManager.MAX_WIFI_TRANSFER_BYTES
): UploadSizeValidation {
    if (rawHeader.isNullOrBlank()) {
        return UploadSizeValidation.Invalid(411, "X-File-Size header is required")
    }
    val parsed = rawHeader.trim().toLongOrNull()
        ?: return UploadSizeValidation.Invalid(400, "invalid X-File-Size header")
    if (parsed <= 0L) {
        return UploadSizeValidation.Invalid(400, "X-File-Size must be greater than 0")
    }
    if (parsed > maxTransferBytes) {
        return UploadSizeValidation.Invalid(413, formatLimitExceededMessage(maxTransferBytes))
    }
    return UploadSizeValidation.Valid(parsed)
}

internal fun validateUploadEncryptionMode(
    isHotspot: Boolean,
    rawMode: String?
): UploadEncryptionValidation {
    val normalized = rawMode?.trim()?.takeIf { it.isNotEmpty() } ?: "NONE"
    return when (normalized) {
        "CHUNKED_AES_GCM" -> UploadEncryptionValidation.Valid(useChunkedAesGcm = true)
        "NONE" -> {
            if (!isHotspot) {
                UploadEncryptionValidation.Invalid(403, "encryption required on shared Wi-Fi")
            } else {
                UploadEncryptionValidation.Valid(useChunkedAesGcm = false)
            }
        }
        else -> UploadEncryptionValidation.Invalid(400, "unsupported X-Encryption-Mode")
    }
}

internal fun copyStreamBounded(
    input: InputStream,
    output: OutputStream,
    expectedSize: Long,
    maxTransferBytes: Long = FileTransferManager.MAX_WIFI_TRANSFER_BYTES,
    bufferSize: Int = 64 * 1024,
    requireExactSize: Boolean = true,
    onBytesCopied: (Long) -> Unit = {}
): Long {
    if (requireExactSize && expectedSize <= 0L) {
        throw UploadBoundsException(400, "X-File-Size must be greater than 0")
    }
    if (expectedSize > maxTransferBytes) {
        throw UploadBoundsException(413, formatLimitExceededMessage(maxTransferBytes))
    }

    val hardCap = if (expectedSize > 0L) minOf(expectedSize, maxTransferBytes) else maxTransferBytes
    val buffer = ByteArray(bufferSize)
    var totalRead = 0L

    while (true) {
        val read = input.read(buffer)
        if (read < 0) break
        if (read == 0) continue

        if (read.toLong() > hardCap - totalRead) {
            throw UploadBoundsException(400, "Upload exceeded declared X-File-Size ($expectedSize bytes)")
        }

        output.write(buffer, 0, read)
        totalRead += read
        onBytesCopied(totalRead)
    }

    output.flush()
    if (requireExactSize && expectedSize > 0L && totalRead != expectedSize) {
        throw UploadBoundsException(400, "Incomplete upload: expected $expectedSize bytes, got $totalRead")
    }
    return totalRead
}

internal data class Ipv4Cidr(
    val address: String,
    val prefixLength: Int = 24
)

internal data class NetworkIfaceInfo(
    val name: String,
    val isUp: Boolean,
    val isLoopback: Boolean = false,
    val isPointToPoint: Boolean = false,
    val isUpstreamManaged: Boolean = false,
    val ipv4Addresses: List<Ipv4Cidr> = emptyList()
)

internal data class RuntimeNetworkSnapshot(
    val interfaces: List<NetworkIfaceInfo>,
    val clientGatewayIps: Set<String>,
    val isWifiApEnabled: Boolean
)

internal fun parseIpv4Int(ip: String?): Int? {
    if (ip.isNullOrBlank()) return null
    val normalized = ip.substringBefore('%').trim()
    val parts = normalized.split('.')
    if (parts.size != 4) return null
    var acc = 0
    for (p in parts) {
        val v = p.toIntOrNull() ?: return null
        if (v !in 0..255) return null
        acc = (acc shl 8) or v
    }
    return acc
}

internal fun intToIpv4(ip: Int): String =
    "${(ip ushr 24) and 0xFF}.${(ip ushr 16) and 0xFF}.${(ip ushr 8) and 0xFF}.${ip and 0xFF}"

internal fun isPrivateRfc1918Ipv4(ip: String?): Boolean {
    val raw = parseIpv4Int(ip) ?: return false
    val b0 = (raw ushr 24) and 0xFF
    val b1 = (raw ushr 16) and 0xFF
    return b0 == 10 ||
        (b0 == 172 && b1 in 16..31) ||
        (b0 == 192 && b1 == 168)
}

internal fun isSameIpv4Subnet(ipA: String, ipB: String, prefixLength: Int): Boolean {
    if (prefixLength !in 1..32) return false
    val a = parseIpv4Int(ipA) ?: return false
    val b = parseIpv4Int(ipB) ?: return false
    val mask = if (prefixLength == 32) -1 else (-1 shl (32 - prefixLength))
    return (a and mask) == (b and mask)
}

internal fun enumerateSubnetPeerIps(
    localIp: String,
    prefixLength: Int,
    maxHosts: Int = 512
): List<String> {
    val ipInt = parseIpv4Int(localIp) ?: return emptyList()
    if (!isPrivateRfc1918Ipv4(localIp)) return emptyList()

    val effectivePrefix = prefixLength.coerceIn(1, 30)
    val mask = -1 shl (32 - effectivePrefix)
    val net = ipInt and mask
    val bcast = net or mask.inv()
    val first = net + 1
    val last = bcast - 1
    if (last < first) return emptyList()

    // If a corporate/emulator subnet has more than maxHosts addresses, center on local /24 block
    val span = (last.toLong() and 0xFFFFFFFFL) - (first.toLong() and 0xFFFFFFFFL) + 1L
    val scanFirst: Int
    val scanLast: Int
    if (span <= maxHosts) {
        scanFirst = first
        scanLast = last
    } else {
        val blockMask = -1 shl 8
        val blockBase = ipInt and blockMask
        scanFirst = blockBase + 1
        scanLast = blockBase + 254
    }

    val result = ArrayList<String>((scanLast - scanFirst).coerceAtLeast(0))
    var cur = scanFirst
    while (true) {
        if (cur != ipInt) result.add(intToIpv4(cur))
        if (cur == scanLast) break
        cur++
    }
    return result
}

internal fun isLocalHotspotInterface(iface: NetworkIfaceInfo): Boolean {
    return iface.isUp &&
        !iface.isLoopback &&
        !iface.isPointToPoint &&
        !iface.isUpstreamManaged &&
        iface.ipv4Addresses.any { cidr ->
            cidr.prefixLength in 1..30 && isPrivateRfc1918Ipv4(cidr.address)
        }
}

internal fun isHotspotIp(
    remoteIp: String?,
    interfaces: List<NetworkIfaceInfo>,
    clientGatewayIps: Set<String> = emptySet(),
    isWifiApEnabled: Boolean = false
): Boolean {
    if (remoteIp.isNullOrBlank()) return false
    val normalizedRemote = remoteIp.substringBefore('%').trim()
    if (normalizedRemote == "127.0.0.1" || normalizedRemote == "::1") return false

    // 1. Peer is on the subnet of an unmanaged local tether/hotspot AP interface
    val localApMatch = interfaces.any { iface ->
        isLocalHotspotInterface(iface) &&
            iface.ipv4Addresses.any { cidr ->
                isSameIpv4Subnet(normalizedRemote, cidr.address, cidr.prefixLength)
            }
    }
    if (localApMatch) return true

    // 2. OS reports Wi-Fi AP enabled (supports AP+STA concurrency sharing an interface)
    if (isWifiApEnabled && interfaces.any { iface ->
            iface.isUp && !iface.isLoopback && !iface.isPointToPoint &&
                iface.ipv4Addresses.any { cidr ->
                    cidr.prefixLength in 1..30 &&
                        isPrivateRfc1918Ipv4(cidr.address) &&
                        isSameIpv4Subnet(normalizedRemote, cidr.address, cidr.prefixLength)
                }
        }) {
        return true
    }

    // 3. We are connected as a client where the peer's IP is our OS-assigned gateway / DHCP server
    return normalizedRemote in clientGatewayIps
}

@Suppress("MissingPermission")
internal fun collectRuntimeNetworkSnapshot(context: Context?): RuntimeNetworkSnapshot {
    val managedUpstreamIfaces = HashSet<String>()
    val clientGateways = LinkedHashSet<String>()
    var wifiApEnabled = false

    if (context != null) {
        runCatching {
            val cm = context.applicationContext.getSystemService(Context.CONNECTIVITY_SERVICE) as? ConnectivityManager
            if (cm != null) {
                @Suppress("DEPRECATION")
                for (net in cm.allNetworks) {
                    val caps = cm.getNetworkCapabilities(net)
                    val lp = cm.getLinkProperties(net) ?: continue
                    val ifName = lp.interfaceName
                    val hasDefaultRoute = lp.routes.any { it.isDefaultRoute }
                    val dhcpServer = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                        (lp.dhcpServerAddress as? Inet4Address)?.takeIf { !it.isAnyLocalAddress && !it.isLoopbackAddress }?.hostAddress
                    } else null
                    val isCellularOrVpn = caps?.hasTransport(NetworkCapabilities.TRANSPORT_CELLULAR) == true ||
                        caps?.hasTransport(NetworkCapabilities.TRANSPORT_VPN) == true ||
                        caps?.hasCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET) == true

                    if (!ifName.isNullOrBlank() && (isCellularOrVpn || hasDefaultRoute || dhcpServer != null)) {
                        managedUpstreamIfaces.add(ifName)
                    }

                    val isLanOrWifiTransport = caps == null ||
                        (!caps.hasTransport(NetworkCapabilities.TRANSPORT_CELLULAR) &&
                            !caps.hasTransport(NetworkCapabilities.TRANSPORT_VPN))
                    if (isLanOrWifiTransport) {
                        if (dhcpServer != null) clientGateways.add(dhcpServer)
                        for (route in lp.routes) {
                            val gw = (route.gateway as? Inet4Address)
                                ?.takeIf { !it.isAnyLocalAddress && !it.isLoopbackAddress }
                                ?.hostAddress
                            if (gw != null && (route.isDefaultRoute || route.hasGateway())) {
                                clientGateways.add(gw)
                            }
                        }
                    }
                }
            }
        }

        runCatching {
            val wm = context.applicationContext.getSystemService(Context.WIFI_SERVICE) as? WifiManager
            if (wm != null) {
                val stateMethod = wm.javaClass.methods.firstOrNull { it.name == "isWifiApEnabled" && it.parameterCount == 0 }
                if (stateMethod != null) {
                    wifiApEnabled = (stateMethod.invoke(wm) as? Boolean) == true
                } else {
                    val apState = wm.javaClass.methods.firstOrNull { it.name == "getWifiApState" && it.parameterCount == 0 }
                        ?.invoke(wm) as? Int
                    wifiApEnabled = apState == 13
                }
            }
        }
    }

    val interfaces = runCatching {
        NetworkInterface.getNetworkInterfaces()?.toList().orEmpty().map { iface ->
            val ipv4s = iface.interfaceAddresses.mapNotNull { addr ->
                val inet4 = addr.address as? Inet4Address ?: return@mapNotNull null
                val host = inet4.hostAddress ?: return@mapNotNull null
                val prefix = addr.networkPrefixLength.toInt().let { if (it in 1..32) it else 24 }
                Ipv4Cidr(host, prefix)
            }
            NetworkIfaceInfo(
                name = iface.name,
                isUp = iface.isUp,
                isLoopback = iface.isLoopback,
                isPointToPoint = iface.isPointToPoint,
                isUpstreamManaged = iface.name in managedUpstreamIfaces,
                ipv4Addresses = ipv4s
            )
        }
    }.getOrElse { emptyList() }

    return RuntimeNetworkSnapshot(
        interfaces = interfaces,
        clientGatewayIps = clientGateways,
        isWifiApEnabled = wifiApEnabled
    )
}
