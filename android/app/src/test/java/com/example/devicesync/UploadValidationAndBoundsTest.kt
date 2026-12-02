package com.example.devicesync

import com.example.devicesync.crypto.SessionCrypto
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Assert.fail
import org.junit.Test
import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import javax.crypto.AEADBadTagException

class UploadValidationAndBoundsTest {

    private val wifiMaxBytes = FileTransferManager.MAX_WIFI_TRANSFER_BYTES
    private val hotspotMaxBytes = FileTransferManager.MAX_HOTSPOT_TRANSFER_BYTES

    @Test
    fun `validateUploadFileSize rejects missing invalid non-positive and network-specific oversized headers`() {
        assertEquals(UploadSizeValidation.Invalid(411, "X-File-Size header is required"), validateUploadFileSize(null))
        assertEquals(UploadSizeValidation.Invalid(411, "X-File-Size header is required"), validateUploadFileSize(""))
        assertEquals(UploadSizeValidation.Invalid(411, "X-File-Size header is required"), validateUploadFileSize("   "))

        assertEquals(UploadSizeValidation.Invalid(400, "invalid X-File-Size header"), validateUploadFileSize("abc"))
        assertEquals(
            UploadSizeValidation.Invalid(400, "invalid X-File-Size header"),
            validateUploadFileSize("99999999999999999999999")
        )
        assertEquals(UploadSizeValidation.Invalid(400, "X-File-Size must be greater than 0"), validateUploadFileSize("0"))
        assertEquals(UploadSizeValidation.Invalid(400, "X-File-Size must be greater than 0"), validateUploadFileSize("-42"))

        // Default / Shared Wi-Fi cap: 5 GB allowed, 5 GB + 1 rejected
        assertEquals(
            UploadSizeValidation.Invalid(413, "file exceeds 5GB limit"),
            validateUploadFileSize((wifiMaxBytes + 1L).toString())
        )
        assertEquals(UploadSizeValidation.Valid(wifiMaxBytes), validateUploadFileSize(wifiMaxBytes.toString()))

        // Direct Hotspot cap: 14 GB and 15 GB allowed, 15 GB + 1 rejected
        val fourteenGb = 14L * 1024L * 1024L * 1024L
        assertEquals(
            UploadSizeValidation.Valid(fourteenGb),
            validateUploadFileSize(fourteenGb.toString(), maxTransferBytes = hotspotMaxBytes)
        )
        assertEquals(
            UploadSizeValidation.Valid(hotspotMaxBytes),
            validateUploadFileSize(hotspotMaxBytes.toString(), maxTransferBytes = hotspotMaxBytes)
        )
        assertEquals(
            UploadSizeValidation.Invalid(413, "file exceeds 15GB limit"),
            validateUploadFileSize((hotspotMaxBytes + 1L).toString(), maxTransferBytes = hotspotMaxBytes)
        )

        assertEquals(UploadSizeValidation.Valid(1L), validateUploadFileSize("1"))
        assertEquals(UploadSizeValidation.Valid(1024L), validateUploadFileSize(" 1024 "))
    }

    @Test
    fun `validateUploadEncryptionMode keeps hotspot unencrypted and requires encryption on shared wifi`() {
        assertEquals(UploadEncryptionValidation.Valid(false), validateUploadEncryptionMode(isHotspot = true, rawMode = "NONE"))
        assertEquals(UploadEncryptionValidation.Valid(false), validateUploadEncryptionMode(isHotspot = true, rawMode = null))
        assertEquals(UploadEncryptionValidation.Valid(true), validateUploadEncryptionMode(isHotspot = true, rawMode = "CHUNKED_AES_GCM"))

        assertEquals(
            UploadEncryptionValidation.Invalid(403, "encryption required on shared Wi-Fi"),
            validateUploadEncryptionMode(isHotspot = false, rawMode = "NONE")
        )
        assertEquals(
            UploadEncryptionValidation.Invalid(403, "encryption required on shared Wi-Fi"),
            validateUploadEncryptionMode(isHotspot = false, rawMode = null)
        )
        assertEquals(
            UploadEncryptionValidation.Valid(true),
            validateUploadEncryptionMode(isHotspot = false, rawMode = "CHUNKED_AES_GCM")
        )

        assertEquals(
            UploadEncryptionValidation.Invalid(400, "unsupported X-Encryption-Mode"),
            validateUploadEncryptionMode(isHotspot = true, rawMode = "AES_ECB")
        )
    }

    @Test
    fun `copyStreamBounded copies exact multi-chunk stream and rejects truncated or oversized streams`() {
        val payload = ByteArray(150_000) { (it % 251).toByte() }
        val out = ByteArrayOutputStream()
        val copied = copyStreamBounded(
            input = ByteArrayInputStream(payload),
            output = out,
            expectedSize = payload.size.toLong()
        )
        assertEquals(payload.size.toLong(), copied)
        assertArrayEquals(payload, out.toByteArray())

        // Truncated stream
        val truncatedOut = ByteArrayOutputStream()
        try {
            copyStreamBounded(
                input = ByteArrayInputStream(payload.copyOf(100)),
                output = truncatedOut,
                expectedSize = 200L
            )
            fail("Expected UploadBoundsException for truncated stream")
        } catch (e: UploadBoundsException) {
            assertEquals(400, e.statusCode)
        }

        // Oversized stream stops before writing excess bytes past expectedSize
        val oversizedOut = ByteArrayOutputStream()
        try {
            copyStreamBounded(
                input = ByteArrayInputStream(ByteArray(1000)),
                output = oversizedOut,
                expectedSize = 256L,
                bufferSize = 64
            )
            fail("Expected UploadBoundsException for oversized stream")
        } catch (e: UploadBoundsException) {
            assertEquals(400, e.statusCode)
            assertTrue("Should not write beyond expectedSize", oversizedOut.size() <= 256)
        }
    }

    @Test
    fun `SessionCrypto decryptStreamChunked enforces maxPlainBytes, EOF tag, and AEAD integrity`() {
        val alice = SessionCrypto().apply { generateKeyPair() }
        val bob = SessionCrypto().apply { generateKeyPair() }
        alice.deriveSharedSecret(bob.getPublicKeyBase64())
        bob.deriveSharedSecret(alice.getPublicKeyBase64())

        // String encrypt/decrypt check (verifies java.util.Base64 on JVM)
        val roundTripText = alice.decrypt(bob.encrypt("hello-devicesync"))
        assertEquals("hello-devicesync", roundTripText)

        // Multi-chunk encrypted stream round-trip
        val plain = ByteArray(140_000) { ((it * 7) % 256).toByte() }
        val encryptedOut = ByteArrayOutputStream()
        alice.encryptStreamChunked(ByteArrayInputStream(plain), encryptedOut) {}
        val encryptedBytes = encryptedOut.toByteArray()

        val decryptedOut = ByteArrayOutputStream()
        val totalDecrypted = bob.decryptStreamChunked(
            input = ByteArrayInputStream(encryptedBytes),
            output = decryptedOut,
            maxPlainBytes = plain.size.toLong()
        ) {}
        assertEquals(plain.size.toLong(), totalDecrypted)
        assertArrayEquals(plain, decryptedOut.toByteArray())

        // Exceeding maxPlainBytes fails before writing past cap
        val cappedOut = ByteArrayOutputStream()
        try {
            bob.decryptStreamChunked(
                input = ByteArrayInputStream(encryptedBytes),
                output = cappedOut,
                maxPlainBytes = 70_000L
            ) {}
            fail("Expected SecurityException when decrypted stream exceeds maxPlainBytes")
        } catch (_: SecurityException) {
            assertTrue("Should not write past maxPlainBytes", cappedOut.size() <= 70_000)
        }

        // Truncated encrypted stream (missing EOF tag) fails
        val truncatedCipher = encryptedBytes.copyOf(encryptedBytes.size - 10)
        try {
            bob.decryptStreamChunked(ByteArrayInputStream(truncatedCipher), ByteArrayOutputStream()) {}
            fail("Expected exception on truncated encrypted stream")
        } catch (e: Exception) {
            assertTrue(e is SecurityException || e is java.io.EOFException)
        }

        // Tampered ciphertext fails AEAD tag check
        val tampered = encryptedBytes.copyOf()
        tampered[25] = (tampered[25].toInt() xor 0xFF).toByte()
        try {
            bob.decryptStreamChunked(ByteArrayInputStream(tampered), ByteArrayOutputStream()) {}
            fail("Expected AEADBadTagException on tampered ciphertext")
        } catch (_: AEADBadTagException) {
            // expected
        }
    }

    @Test
    fun `isHotspotIp dynamically validates unmanaged local interfaces, gateway sets, and masks`() {
        assertFalse(isHotspotIp(null, emptyList()))
        assertFalse(isHotspotIp("", emptyList()))
        assertFalse(isHotspotIp("127.0.0.1", emptyList(), clientGatewayIps = setOf("127.0.0.1")))

        val downLocal = listOf(
            NetworkIfaceInfo(
                name = "custom_ap",
                isUp = false,
                ipv4Addresses = listOf(Ipv4Cidr("10.88.14.1", 24))
            )
        )
        assertFalse(isHotspotIp("10.88.14.20", downLocal))

        val upUnmanagedLocal = listOf(
            NetworkIfaceInfo(
                name = "custom_ap",
                isUp = true,
                isUpstreamManaged = false,
                ipv4Addresses = listOf(Ipv4Cidr("10.88.14.1", 24))
            )
        )
        assertTrue(isHotspotIp("10.88.14.20", upUnmanagedLocal))

        val upstreamManagedWifi = listOf(
            NetworkIfaceInfo(
                name = "wlan0",
                isUp = true,
                isUpstreamManaged = true,
                ipv4Addresses = listOf(Ipv4Cidr("192.168.43.5", 24))
            )
        )
        // Managed router client talks to another peer on same subnet -> NOT hotspot (must stay E2EE)
        assertFalse(isHotspotIp("192.168.43.25", upstreamManagedWifi, clientGatewayIps = setOf("192.168.43.1")))
        // Direct connection to our OS-reported gateway/DHCP server -> IS hotspot
        assertTrue(isHotspotIp("192.168.43.1", upstreamManagedWifi, clientGatewayIps = setOf("192.168.43.1")))

        val p2pTunnel = listOf(
            NetworkIfaceInfo(
                name = "carrier_ims",
                isUp = true,
                isPointToPoint = true,
                ipv4Addresses = listOf(Ipv4Cidr("10.10.10.2", 30))
            )
        )
        assertFalse(isHotspotIp("10.10.10.1", p2pTunnel))
    }

    @Test
    fun `computeTransferTimeoutMs scales reasonably with 3 to 45 min bounds and 45s stall timeout`() {
        assertEquals(10_000, FileTransferManager.TRANSFER_CONNECT_TIMEOUT_MS)
        assertEquals(45_000, FileTransferManager.TRANSFER_STALL_TIMEOUT_MS)

        val gb = 1024L * 1024L * 1024L
        assertEquals(3L * 60_000L, FileTransferManager.computeTransferTimeoutMs(10L * 1024L * 1024L))
        assertEquals(7L * 60_000L, FileTransferManager.computeTransferTimeoutMs(gb))
        assertEquals(27L * 60_000L, FileTransferManager.computeTransferTimeoutMs(5L * gb))
        assertEquals(45L * 60_000L, FileTransferManager.computeTransferTimeoutMs(15L * gb))
    }

    @Test
    fun `reportTransferFailure emits non-blank errors to failureEvents`() = runBlocking {
        val captured = CompletableDeferred<String>()
        val collector = launch(start = CoroutineStart.UNDISPATCHED) {
            captured.complete(FileTransferManager.failureEvents.first())
        }
        FileTransferManager.reportTransferFailure("Send failed (stalled (no progress for 45s)): demo.mp4")
        assertEquals("Send failed (stalled (no progress for 45s)): demo.mp4", captured.await())
        collector.cancel()
    }
}
