package com.example.devicesync

import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.DataInputStream
import java.net.ServerSocket
import java.security.MessageDigest
import java.util.Base64

class SimpleWebSocketClientTest {

    @Test
    fun `client completes RFC 6455 handshake exchanges text frames and handles close`() = runBlocking {
        val serverSocket = ServerSocket(0)
        val port = serverSocket.localPort
        val receivedOnServer = CompletableDeferred<String>()
        val receivedOnClient = CompletableDeferred<String>()
        val closedCode = CompletableDeferred<Int>()

        val serverJob = launch(Dispatchers.IO) {
            serverSocket.accept().use { sock ->
                val rawIn = sock.getInputStream().buffered()
                val readerLines = mutableListOf<String>()
                var currentLine = StringBuilder()
                while (true) {
                    val b = rawIn.read()
                    if (b == -1) break
                    if (b == '\n'.code) {
                        val line = currentLine.toString().trimEnd('\r')
                        if (line.isEmpty()) break
                        readerLines.add(line)
                        currentLine.clear()
                    } else {
                        currentLine.append(b.toChar())
                    }
                }
                val wsKey = readerLines.first { it.startsWith("Sec-WebSocket-Key:", ignoreCase = true) }
                    .substringAfter(':').trim()
                val accept = Base64.getEncoder().encodeToString(
                    MessageDigest.getInstance("SHA-1")
                        .digest((wsKey + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11").toByteArray(Charsets.US_ASCII))
                )
                val out = sock.getOutputStream()
                out.write(
                    ("HTTP/1.1 101 Switching Protocols\r\n" +
                        "Upgrade: websocket\r\n" +
                        "Connection: Upgrade\r\n" +
                        "Sec-WebSocket-Accept: $accept\r\n\r\n").toByteArray(Charsets.US_ASCII)
                )
                out.flush()

                // Read masked client frame
                val dataIn = DataInputStream(rawIn)
                val b0 = dataIn.readUnsignedByte()
                val b1 = dataIn.readUnsignedByte()
                assertEquals(0x81, b0)
                val len = b1 and 0x7F
                assertTrue((b1 and 0x80) != 0)
                val mask = ByteArray(4).also { dataIn.readFully(it) }
                val payload = ByteArray(len).also { dataIn.readFully(it) }
                for (i in payload.indices) {
                    payload[i] = (payload[i].toInt() xor mask[i % 4].toInt()).toByte()
                }
                receivedOnServer.complete(String(payload, Charsets.UTF_8))

                // Send unmasked server text frame
                val reply = "hello-from-server".toByteArray(Charsets.UTF_8)
                out.write(0x81)
                out.write(reply.size)
                out.write(reply)
                out.flush()

                // Send Close frame with code 1008
                out.write(0x88)
                out.write(2)
                out.write((1008 shr 8) and 0xFF)
                out.write(1008 and 0xFF)
                out.flush()
            }
        }

        val client = SimpleWebSocketClient(host = "127.0.0.1", port = port, path = "/sync")
        val clientJob = launch(Dispatchers.IO) {
            client.connectAndRun(
                onOpen = {
                    client.sendText("hello-from-client")
                },
                onTextMessage = { msg ->
                    receivedOnClient.complete(msg)
                },
                onClosed = { code, _ ->
                    closedCode.complete(code)
                }
            )
        }

        withTimeout(5_000L) {
            assertEquals("hello-from-client", receivedOnServer.await())
            assertEquals("hello-from-server", receivedOnClient.await())
            assertEquals(1008, closedCode.await())
        }

        clientJob.join()
        serverJob.join()
        serverSocket.close()
    }
}
