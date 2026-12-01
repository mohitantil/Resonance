package com.example.devicesync

import java.io.InputStream
import java.io.OutputStream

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

internal fun validateUploadFileSize(
    rawHeader: String?,
    maxTransferBytes: Long = FileTransferManager.MAX_TRANSFER_BYTES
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
        return UploadSizeValidation.Invalid(413, "file exceeds 5GB limit")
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
    maxTransferBytes: Long = FileTransferManager.MAX_TRANSFER_BYTES,
    bufferSize: Int = 64 * 1024,
    requireExactSize: Boolean = true,
    onBytesCopied: (Long) -> Unit = {}
): Long {
    if (requireExactSize && expectedSize <= 0L) {
        throw UploadBoundsException(400, "X-File-Size must be greater than 0")
    }
    if (expectedSize > maxTransferBytes) {
        throw UploadBoundsException(413, "file exceeds 5GB limit")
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

internal data class NetworkIfaceInfo(
    val name: String,
    val isUp: Boolean,
    val ipv4Addresses: List<String>
)

internal fun isTetherInterfaceName(name: String): Boolean {
    val lower = name.lowercase()
    return lower.startsWith("ap") ||
        lower.startsWith("wlan1") ||
        lower.startsWith("wlan2") ||
        lower.startsWith("softap") ||
        lower.startsWith("sap") ||
        lower.startsWith("rndis") ||
        lower.startsWith("swlan") ||
        lower.startsWith("ncm")
}

internal fun isHotspotIp(
    remoteIp: String?,
    interfaces: List<NetworkIfaceInfo>
): Boolean {
    if (remoteIp.isNullOrBlank()) return false
    if (remoteIp.startsWith("192.168.43.") ||
        remoteIp.startsWith("192.168.49.") ||
        remoteIp.startsWith("192.168.137.") ||
        remoteIp.startsWith("172.20.10.")
    ) {
        return true
    }

    return interfaces.any { iface ->
        isTetherInterfaceName(iface.name) &&
            iface.isUp &&
            iface.ipv4Addresses.any { host ->
                !host.contains(':') &&
                    host.substringBeforeLast('.', "").let { prefix ->
                        prefix.isNotEmpty() && remoteIp.startsWith("$prefix.")
                    }
            }
    }
}
