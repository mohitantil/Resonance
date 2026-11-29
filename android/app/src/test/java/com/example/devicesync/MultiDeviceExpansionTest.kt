package com.example.devicesync

import com.example.devicesync.crypto.SessionCrypto
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import java.io.DataInputStream
import java.net.ServerSocket
import java.security.MessageDigest
import java.util.Base64
import kotlin.random.Random

class MultiDeviceExpansionTest {

    @Test
    fun `isHotspotIp recognizes Wi-Fi Direct 192_168_49 subnet as hotspot`() {
        assertTrue(isHotspotIp("192.168.49.12", emptyList()))
        assertTrue(isHotspotIp("192.168.43.1", emptyList()))
        assertTrue(isHotspotIp("192.168.137.5", emptyList()))
    }

    @Test
    fun `SessionCrypto handles 0-byte exact 64KB and 64KB+1 chunk boundaries`() {
        val alice = SessionCrypto().apply { generateKeyPair() }
        val bob = SessionCrypto().apply { generateKeyPair() }
        alice.deriveSharedSecret(bob.getPublicKeyBase64())
        bob.deriveSharedSecret(alice.getPublicKeyBase64())

        for (size in listOf(0, SessionCrypto.STREAM_CHUNK_SIZE, SessionCrypto.STREAM_CHUNK_SIZE + 1, 512_000)) {
            val data = Random(size).nextBytes(size)
            val enc = ByteArrayOutputStream()
            alice.encryptStreamChunked(ByteArrayInputStream(data), enc) {}
            val dec = ByteArrayOutputStream()
            val decodedLen = bob.decryptStreamChunked(ByteArrayInputStream(enc.toByteArray()), dec) {}
            assertEquals("Size mismatch at $size", size.toLong(), decodedLen)
            assertArrayEquals("Payload mismatch at $size", data, dec.toByteArray())
        }
    }

    @Test
    fun `SimpleWebSocketClient handles fragmented frames, extended 16-bit lengths, and Ping-Pong`() = runBlocking {
        val ss = ServerSocket(0)
        val port = ss.localPort
        val longPayload = "CLIP-" + "A".repeat(2000)
        val pongReceived = CompletableDeferred<Boolean>()
        val msgReceived = CompletableDeferred<String>()

        val serverJob = launch(Dispatchers.IO) {
            ss.accept().use { sock ->
                val rawIn = sock.getInputStream().buffered()
                var key = ""
                val line = StringBuilder()
                while (true) {
                    val b = rawIn.read()
                    if (b == -1) break
                    if (b == '\n'.code) {
                        val s = line.toString().trimEnd('\r')
                        if (s.isEmpty()) break
                        if (s.startsWith("Sec-WebSocket-Key:", ignoreCase = true)) {
                            key = s.substringAfter(':').trim()
                        }
                        line.clear()
                    } else line.append(b.toChar())
                }
                val accept = Base64.getEncoder().encodeToString(
                    MessageDigest.getInstance("SHA-1")
                        .digest((key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11").toByteArray(Charsets.US_ASCII))
                )
                val out = sock.getOutputStream()
                out.write(
                    ("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: $accept\r\n\r\n")
                        .toByteArray(Charsets.US_ASCII)
                )
                out.flush()

                // Send Ping (0x89, payload "hi") and verify client sends masked Pong (0x8A)
                out.write(0x89)
                out.write(2)
                out.write("hi".toByteArray(Charsets.US_ASCII))
                out.flush()

                val dataIn = DataInputStream(rawIn)
                val pb0 = dataIn.readUnsignedByte()
                val pb1 = dataIn.readUnsignedByte()
                assertEquals(0x8A, pb0)
                val pLen = pb1 and 0x7F
                val mask = ByteArray(4).also { dataIn.readFully(it) }
                val pData = ByteArray(pLen).also { dataIn.readFully(it) }
                for (i in pData.indices) pData[i] = (pData[i].toInt() xor mask[i % 4].toInt()).toByte()
                pongReceived.complete(String(pData, Charsets.US_ASCII) == "hi")

                // Send fragmented extended 16-bit text frame: part 1 (FIN=0, opcode=1, len=1000), part 2 (FIN=1, opcode=0, len=1005)
                val fullBytes = longPayload.toByteArray(Charsets.UTF_8)
                val split = 1000
                // Frame 1: 0x01, 126, length=split
                out.write(0x01)
                out.write(126)
                out.write((split shr 8) and 0xFF)
                out.write(split and 0xFF)
                out.write(fullBytes, 0, split)
                // Frame 2: 0x80, 126, length=(fullBytes.size - split)
                val rem = fullBytes.size - split
                out.write(0x80)
                out.write(126)
                out.write((rem shr 8) and 0xFF)
                out.write(rem and 0xFF)
                out.write(fullBytes, split, rem)
                // Close 1000
                out.write(0x88); out.write(2); out.write(0x03); out.write(0xE8)
                out.flush()
            }
        }

        val client = SimpleWebSocketClient("127.0.0.1", port)
        val clientJob = launch(Dispatchers.IO) {
            client.connectAndRun(
                onOpen = {},
                onTextMessage = { msgReceived.complete(it) },
                onClosed = { _, _ -> }
            )
        }

        withTimeout(5_000L) {
            assertTrue("Expected Ping->Pong match", pongReceived.await())
            assertEquals(longPayload, msgReceived.await())
        }
        clientJob.join()
        serverJob.join()
        ss.close()
    }
}
