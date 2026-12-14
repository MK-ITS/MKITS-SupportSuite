// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

package tech.mkitsolutions.supportsuite.core.transport

import com.google.protobuf.InvalidProtocolBufferException
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.suspendCancellableCoroutine
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.Response
import okhttp3.WebSocket
import okhttp3.WebSocketListener
import okio.ByteString
import okio.ByteString.Companion.toByteString
import tech.mkitsolutions.supportsuite.core.protocol.ProtocolVersion
import tech.mkitsolutions.supportsuite.protocol.v0.Frame
import java.io.IOException
import java.util.concurrent.TimeUnit
import kotlin.coroutines.resume
import kotlin.coroutines.resumeWithException

/** WebSocket connections over OkHttp with the `mkits.v0` sub-protocol. TLS is checked by the system's trust store. */
class OkHttpFrameConnector(
    private val client: OkHttpClient = OkHttpClient.Builder()
        .connectTimeout(15, TimeUnit.SECONDS)
        .pingInterval(0, TimeUnit.SECONDS) // the protocol has its own heartbeat (Ping/Pong frames, AgentSession's idle timeout)
        .build(),
) : FrameConnector {
    override suspend fun connect(endpoint: String): FrameConnection = suspendCancellableCoroutine { continuation ->
        val connection = OkHttpFrameConnection()
        val request = Request.Builder().url(endpoint).header("Sec-WebSocket-Protocol", ProtocolVersion.SUB_PROTOCOL).build()
        val socket = client.newWebSocket(request, object : WebSocketListener() {
            override fun onOpen(webSocket: WebSocket, response: Response) {
                if (response.header("Sec-WebSocket-Protocol") != ProtocolVersion.SUB_PROTOCOL) {
                    webSocket.close(NORMAL_CLOSURE, null)
                    if (continuation.isActive) continuation.resumeWithException(IOException("The server did not accept the protocol."))
                    return
                }

                connection.attach(webSocket)
                if (continuation.isActive) continuation.resume(connection)
            }

            override fun onMessage(webSocket: WebSocket, bytes: ByteString) = connection.deliver(bytes)

            override fun onClosing(webSocket: WebSocket, code: Int, reason: String) {
                webSocket.close(NORMAL_CLOSURE, null)
                connection.closed()
            }

            override fun onClosed(webSocket: WebSocket, code: Int, reason: String) = connection.closed()

            override fun onFailure(webSocket: WebSocket, t: Throwable, response: Response?) {
                connection.closed()
                if (continuation.isActive) continuation.resumeWithException(IOException("Cannot connect to the server.", t))
            }
        })
        continuation.invokeOnCancellation { socket.cancel() }
    }

    private companion object {
        const val NORMAL_CLOSURE = 1000
    }
}

private class OkHttpFrameConnection : FrameConnection {
    // Bounded: a peer that floods frames faster than the session handles them is disconnected instead of filling memory.
    private val incoming = Channel<Frame>(MAX_QUEUED_FRAMES)

    @Volatile
    private var socket: WebSocket? = null

    fun attach(webSocket: WebSocket) {
        socket = webSocket
    }

    fun deliver(bytes: ByteString) {
        if (bytes.size > ProtocolVersion.MAX_FRAME_BYTES) {
            return
        }

        val frame = try {
            Frame.parseFrom(bytes.toByteArray())
        } catch (e: InvalidProtocolBufferException) {
            return // malformed message from the network: ignored (forward compatibility, hostile input)
        }

        val result = incoming.trySend(frame)
        if (result.isFailure && !result.isClosed) {
            close() // the queue is full: drop the connection rather than buffer without limit
        }
    }

    fun closed() {
        incoming.close()
    }

    override suspend fun send(frame: Frame) {
        val webSocket = socket ?: throw IOException("Not connected.")
        if (!webSocket.send(frame.toByteArray().toByteString())) {
            throw IOException("The connection is closed.")
        }
    }

    override suspend fun receive(): Frame? = incoming.receiveCatching().getOrNull()

    override fun close() {
        socket?.close(1000, null)
        incoming.close()
    }

    private companion object {
        const val MAX_QUEUED_FRAMES = 256
    }
}
