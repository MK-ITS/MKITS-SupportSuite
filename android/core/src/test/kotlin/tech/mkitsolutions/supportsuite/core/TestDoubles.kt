// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

package tech.mkitsolutions.supportsuite.core

import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.channels.Channel
import tech.mkitsolutions.supportsuite.core.session.AgentStatus
import tech.mkitsolutions.supportsuite.core.session.AgentUserInterface
import tech.mkitsolutions.supportsuite.core.session.ConsentPrompt
import tech.mkitsolutions.supportsuite.core.transport.FrameConnection
import tech.mkitsolutions.supportsuite.core.transport.FrameConnector
import tech.mkitsolutions.supportsuite.protocol.v0.Frame
import java.io.IOException
import java.util.concurrent.CopyOnWriteArrayList

/** A connector that hands out the given connections in turn. */
internal fun connector(open: (String) -> FrameConnection): FrameConnector = object : FrameConnector {
    override suspend fun connect(endpoint: String): FrameConnection = open(endpoint)
}

/** The server side of the connection, scripted by the test. */
internal class FakeConnection : FrameConnection {
    private val toAgent = Channel<Frame>(Channel.UNLIMITED)
    private val fromAgent = Channel<Frame>(Channel.UNLIMITED)
    val sent = CopyOnWriteArrayList<Frame>()

    @Volatile
    var endpoint: String? = null

    @Volatile
    var closed = false

    suspend fun next(): Frame = fromAgent.receive()

    fun push(frame: Frame) {
        toAgent.trySend(frame)
    }

    fun disconnect() {
        toAgent.close()
    }

    override suspend fun send(frame: Frame) {
        if (closed) throw IOException("closed")
        sent.add(frame)
        fromAgent.send(frame)
    }

    override suspend fun receive(): Frame? = toAgent.receiveCatching().getOrNull()

    override fun close() {
        closed = true
        toAgent.close()
    }
}

internal class RecordingUi(private val grant: Boolean) : AgentUserInterface {
    val statuses = CopyOnWriteArrayList<AgentStatus>()
    val prompts = CopyOnWriteArrayList<ConsentPrompt>()
    val securityCode = CompletableDeferred<String>()

    override fun onStatusChanged(status: AgentStatus, detail: String?) {
        statuses.add(status)
    }

    override suspend fun requestConsent(prompt: ConsentPrompt): Boolean {
        prompts.add(prompt)
        return grant
    }

    override fun onSecurityCode(supporterName: String, code: String) {
        securityCode.complete(code)
    }

    override fun onSupportersChanged(names: List<String>) {
    }
}
