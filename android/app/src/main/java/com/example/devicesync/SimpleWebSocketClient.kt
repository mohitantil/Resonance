package com.example.devicesync

import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext
import java.io.BufferedInputStream
import java.io.ByteArrayOutputStream
import java.io.DataInputStream
import java.io.EOFException
import java.io.OutputStream
import java.net.InetSocketAddress
import java.net.Socket
import java.security.MessageDigest
import java.security.SecureRandom
import java.util.Base64

/**
 * Lightweight RFC 6455 WebSocket client implemented directly on java.net.Socket.
 * Requires zero extra Gradle dependencies and enforces strict socket timeouts for dead-peer detection.
 */
class SimpleWebSocketClient(
    private val host: String,
    private val port: Int,
    private val path: String = "/sync",
    private val readTimeoutMs: Int = 120_000
) {
    private var socket: Socket? = null
    private var output: OutputStream? = null
    private val sendMutex = Mutex()
    private val random = SecureRandom()

    @Volatile
    var isOpen: Boolean = false
        private set

    suspend fun connectAndRun(
        onOpen: suspend () -> Unit,
        onTextMessage: suspend (String) -> Unit,
        onClosed: suspend (code: Int, reason: String) -> Unit
    ) = withContext(Dispatchers.IO) {
        val sock = Socket()
        socket = sock
        var closeCode = 1006
        var closeReason = "Connection lost"

        try {
            sock.tcpNoDelay = true
            sock.soTimeout = readTimeoutMs
            sock.connect(InetSocketAddress(host, port), 4_000)

            val rawIn = BufferedInputStream(sock.getInputStream(), 16 * 1024)
            val dataIn = DataInputStream(rawIn)
            val out = sock.getOutputStream()
            output = out

            performHandshake(rawIn, out)
            isOpen = true
            onOpen()

            val fragBuffer = ByteArrayOutputStream()
            var fragOpcode = -1

            while (isOpen && !sock.isClosed) {
                val b0 = dataIn.read()
                if (b0 < 0) break
                val b1 = dataIn.read()
                if (b1 < 0) break

                val fin = (b0 and 0x80) != 0
                val opcode = b0 and 0x0F
                val masked = (b1 and 0x80) != 0
                var len = (b1 and 0x7F).toLong()

                if (len == 126L) {
                    len = dataIn.readUnsignedShort().toLong()
                } else if (len == 127L) {
                    len = dataIn.readLong()
                }
                if (len < 0 || len > 16L * 1024L * 1024L) {
                    throw IllegalStateException("WebSocket frame too large: $len")
                }

                val maskKey = if (masked) ByteArray(4).also { dataIn.readFully(it) } else null
                val payload = ByteArray(len.toInt())
                if (len > 0) dataIn.readFully(payload)
                if (maskKey != null) {
                    for (i in payload.indices) {
                        payload[i] = (payload[i].toInt() xor maskKey[i % 4].toInt()).toByte()
                    }
                }

                when (opcode) {
                    0x8 -> { // Close
                        if (payload.size >= 2) {
                            closeCode = ((payload[0].toInt() and 0xFF) shl 8) or (payload[1].toInt() and 0xFF)
                            closeReason = if (payload.size > 2) String(payload, 2, payload.size - 2, Charsets.UTF_8) else ""
                        } else {
                            closeCode = 1000
                            closeReason = ""
                        }
                        break
                    }
                    0x9 -> { // Ping -> Pong
                        sendFrame(0xA, payload)
                    }
                    0xA -> Unit // Pong
                    0x1, 0x0 -> { // Text or Continuation
                        if (opcode == 0x1) {
                            fragBuffer.reset()
                            fragOpcode = 0x1
                        }
                        if (fragOpcode == 0x1) {
                            if (fragBuffer.size() + payload.size > 1_048_576) {
                                throw IllegalStateException("WebSocket fragmented text message exceeds 1 MB limit")
                            }
                            fragBuffer.write(payload)
                            if (fin) {
                                val message = String(fragBuffer.toByteArray(), Charsets.UTF_8)
                                fragBuffer.reset()
                                fragOpcode = -1
                                onTextMessage(message)
                            }
                        }
                    }
                }
            }
        } catch (_: EOFException) {
            closeCode = 1006
        } catch (e: Exception) {
            closeReason = e.message ?: "Socket error"
        } finally {
            isOpen = false
            try { sock.close() } catch (_: Exception) {}
            socket = null
            output = null
            onClosed(closeCode, closeReason)
        }
    }

    private fun performHandshake(input: BufferedInputStream, out: OutputStream) {
        val keyBytes = ByteArray(16).also { random.nextBytes(it) }
        val wsKey = Base64.getEncoder().encodeToString(keyBytes)

        val request = buildString {
            append("GET $path HTTP/1.1\r\n")
            append("Host: $host:$port\r\n")
            append("Upgrade: websocket\r\n")
            append("Connection: Upgrade\r\n")
            append("Sec-WebSocket-Key: $wsKey\r\n")
            append("Sec-WebSocket-Version: 13\r\n\r\n")
        }
        out.write(request.toByteArray(Charsets.US_ASCII))
        out.flush()

        val headerBuf = ByteArrayOutputStream()
        var matchState = 0
        while (headerBuf.size() < 8192) {
            val b = input.read()
            if (b < 0) throw EOFException("Closed during WebSocket handshake")
            headerBuf.write(b)
            matchState = when {
                matchState == 0 && b == '\r'.code -> 1
                matchState == 1 && b == '\n'.code -> 2
                matchState == 2 && b == '\r'.code -> 3
                matchState == 3 && b == '\n'.code -> 4
                b == '\r'.code -> 1
                else -> 0
            }
            if (matchState == 4) break
        }

        val headerStr = String(headerBuf.toByteArray(), Charsets.US_ASCII)
        val firstLine = headerStr.lineSequence().firstOrNull() ?: ""
        if (!firstLine.contains("101")) {
            throw IllegalStateException("WebSocket upgrade failed: $firstLine")
        }

        val expectedAccept = Base64.getEncoder().encodeToString(
            MessageDigest.getInstance("SHA-1")
                .digest((wsKey + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11").toByteArray(Charsets.US_ASCII))
        )
        val acceptLine = headerStr.lines()
            .firstOrNull { it.startsWith("sec-websocket-accept:", ignoreCase = true) }
            ?.substringAfter(':')?.trim()
        if (acceptLine != expectedAccept) {
            throw IllegalStateException("Invalid Sec-WebSocket-Accept header")
        }
    }

    suspend fun sendText(text: String) {
        sendFrame(0x1, text.toByteArray(Charsets.UTF_8))
    }

    suspend fun close(code: Int = 1000, reason: String = "Closing") {
        if (!isOpen) {
            try { socket?.close() } catch (_: Exception) {}
            return
        }
        try {
            val reasonBytes = reason.toByteArray(Charsets.UTF_8).take(120).toByteArray()
            val body = ByteArray(2 + reasonBytes.size)
            body[0] = ((code shr 8) and 0xFF).toByte()
            body[1] = (code and 0xFF).toByte()
            System.arraycopy(reasonBytes, 0, body, 2, reasonBytes.size)
            sendFrame(0x8, body)
        } catch (_: Exception) {
        } finally {
            isOpen = false
            try { socket?.close() } catch (_: Exception) {}
        }
    }

    private suspend fun sendFrame(opcode: Int, payload: ByteArray) = sendMutex.withLock {
        val out = output ?: throw IllegalStateException("WebSocket output closed")
        withContext(Dispatchers.IO) {
            val frame = ByteArrayOutputStream(payload.size + 14)
            frame.write(0x80 or (opcode and 0x0F))

            val len = payload.size
            when {
                len <= 125 -> frame.write(0x80 or len)
                len <= 65535 -> {
                    frame.write(0x80 or 126)
                    frame.write((len shr 8) and 0xFF)
                    frame.write(len and 0xFF)
                }
                else -> {
                    frame.write(0x80 or 127)
                    val l = len.toLong()
                    for (shift in 56 downTo 0 step 8) {
                        frame.write(((l ushr shift) and 0xFF).toInt())
                    }
                }
            }

            val mask = ByteArray(4).also { random.nextBytes(it) }
            frame.write(mask)
            for (i in payload.indices) {
                frame.write((payload[i].toInt() xor mask[i % 4].toInt()) and 0xFF)
            }
            out.write(frame.toByteArray())
            out.flush()
        }
    }
}
