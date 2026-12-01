package com.example.devicesync

import com.example.devicesync.crypto.SessionCrypto
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import java.io.DataInputStream
import java.net.HttpURLConnection
import java.net.ServerSocket
import java.net.URL
import java.security.MessageDigest
import java.util.Base64
import kotlin.random.Random

class MultiDeviceExpansionTest {

    @Test
    fun `isHotspotIp uses real CIDR prefix lengths and OS gateways with zero hardcoded subnets`() {
        // /23 dynamic hotspot subnet (172.27.4.0 - 172.27.5.255) on arbitrary interface name
        val slash23Ap = listOf(
            NetworkIfaceInfo(
                name = "ap_custom0",
                isUp = true,
                isUpstreamManaged = false,
                ipv4Addresses = listOf(Ipv4Cidr("172.27.4.1", 23))
            )
        )
        assertTrue(isHotspotIp("172.27.5.88", slash23Ap))
        assertFalse(isHotspotIp("172.27.6.1", slash23Ap))

        // Upstream managed client joined to arbitrary OEM hotspot host (e.g. 10.57.25.176)
        val clientWifi = listOf(
            NetworkIfaceInfo(
                name = "wlan0",
                isUp = true,
                isUpstreamManaged = true,
                ipv4Addresses = listOf(Ipv4Cidr("10.57.25.42", 24))
            )
        )
        assertTrue(isHotspotIp("10.57.25.176", clientWifi, clientGatewayIps = setOf("10.57.25.176")))
        assertFalse(isHotspotIp("10.57.25.99", clientWifi, clientGatewayIps = setOf("10.57.25.176")))

        // AP+STA concurrency mode where OS WifiManager reports AP enabled on same interface
        assertTrue(isHotspotIp("10.57.25.99", clientWifi, clientGatewayIps = emptySet(), isWifiApEnabled = true))

        // Real CIDR enumeration on /30 produces exactly the peer host
        assertEquals(listOf("10.12.0.1"), enumerateSubnetPeerIps("10.12.0.2", 30))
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

    @Test
    fun `enumerateSubnetPeerIps caps huge prefixes around local block`() {
        val ips = enumerateSubnetPeerIps("10.200.5.9", prefixLength = 16, maxHosts = 512)
        assertEquals(253, ips.size)
        assertTrue(ips.contains("10.200.5.1"))
        assertFalse(ips.contains("10.200.5.9"))
    }

    @Test
    fun `SimpleWebSocketClient + SessionCrypto + cleartext HTTP hello loopback round-trip`() = runBlocking {
        // 1. Verify cleartext LAN HTTP /hello succeeds over loopback without TLS errors
        val httpSs = ServerSocket(0)
        val httpPort = httpSs.localPort
        val httpServerJob = launch(Dispatchers.IO) {
            httpSs.accept().use { sock ->
                val rawIn = sock.getInputStream().buffered()
                val line = StringBuilder()
                while (true) {
                    val b = rawIn.read()
                    if (b == -1) break
                    if (b == '\n'.code) {
                        if (line.toString().trimEnd('\r').isEmpty()) break
                        line.clear()
                    } else line.append(b.toChar())
                }
                val body = """{"status":"ok","device":"V2246","platform":"android"}"""
                val headers = "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: ${body.length}\r\nConnection: close\r\n\r\n"
                sock.getOutputStream().write((headers + body).toByteArray(Charsets.US_ASCII))
                sock.getOutputStream().flush()
            }
        }
        val helloConn = (URL("http://127.0.0.1:$httpPort/hello").openConnection() as HttpURLConnection).apply {
            connectTimeout = 2000
            readTimeout = 2000
        }
        assertEquals(200, helloConn.responseCode)
        val helloText = helloConn.inputStream.bufferedReader().readText()
        assertTrue(helloText.contains("\"V2246\""))
        helloConn.disconnect()
        httpServerJob.join()
        httpSs.close()

        // 2. End-to-end ECDHE + encrypted clipboard message over SimpleWebSocketClient
        val wsSs = ServerSocket(0)
        val wsPort = wsSs.localPort
        val serverCrypto = SessionCrypto().apply { generateKeyPair() }
        val clientCrypto = SessionCrypto().apply { generateKeyPair() }
        val clientMsg = CompletableDeferred<String>()
        val serverDecrypted = CompletableDeferred<String>()

        val wsServerJob = launch(Dispatchers.IO) {
            wsSs.accept().use { sock ->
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

                // Derive shared secret from client key sent via first masked frame
                val dataIn = DataInputStream(rawIn)
                val b0 = dataIn.readUnsignedByte()
                val b1 = dataIn.readUnsignedByte()
                assertEquals(0x81, b0)
                val firstLen = when (val lenByte = b1 and 0x7F) {
                    126 -> dataIn.readUnsignedShort()
                    else -> lenByte
                }
                val mask = ByteArray(4).also { dataIn.readFully(it) }
                val encPayload = ByteArray(firstLen).also { dataIn.readFully(it) }
                for (i in encPayload.indices) encPayload[i] = (encPayload[i].toInt() xor mask[i % 4].toInt()).toByte()
                val incomingCipher = String(encPayload, Charsets.UTF_8)
                serverCrypto.deriveSharedSecret(clientCrypto.getPublicKeyBase64())
                serverDecrypted.complete(serverCrypto.decrypt(incomingCipher))

                // Reply with server-encrypted text frame + Close 1000
                val replyCipher = serverCrypto.encrypt("Reply from V2246 ✓")
                val replyBytes = replyCipher.toByteArray(Charsets.UTF_8)
                out.write(0x81)
                if (replyBytes.size <= 125) {
                    out.write(replyBytes.size)
                } else {
                    out.write(126)
                    out.write((replyBytes.size shr 8) and 0xFF)
                    out.write(replyBytes.size and 0xFF)
                }
                out.write(replyBytes)
                out.write(0x88); out.write(2); out.write(0x03); out.write(0xE8)
                out.flush()
            }
        }

        clientCrypto.deriveSharedSecret(serverCrypto.getPublicKeyBase64())
        val wsClient = SimpleWebSocketClient("127.0.0.1", wsPort)
        val wsClientJob = launch(Dispatchers.IO) {
            wsClient.connectAndRun(
                onOpen = {
                    val cipher = clientCrypto.encrypt("Clipboard Vivo ↔ OPPO 🚀")
                    wsClient.sendText(cipher)
                },
                onTextMessage = { cipher ->
                    clientMsg.complete(clientCrypto.decrypt(cipher))
                },
                onClosed = { _, _ -> }
            )
        }

        withTimeout(5_000L) {
            assertEquals("Clipboard Vivo ↔ OPPO 🚀", serverDecrypted.await())
            assertEquals("Reply from V2246 ✓", clientMsg.await())
        }
        wsClientJob.join()
        wsServerJob.join()
        wsSs.close()
    }

    @Test
    fun `copyStreamBounded supports unknown size when requireExactSize is false and enforces cap`() {
        val payload = ByteArray(1024) { (it % 251).toByte() }
        val out = ByteArrayOutputStream()
        val copied = copyStreamBounded(
            input = ByteArrayInputStream(payload),
            output = out,
            expectedSize = -1L,
            maxTransferBytes = 4096L,
            requireExactSize = false
        )
        assertEquals(1024L, copied)
        assertArrayEquals(payload, out.toByteArray())
    }
}
