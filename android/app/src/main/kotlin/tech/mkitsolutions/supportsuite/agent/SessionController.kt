// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

package tech.mkitsolutions.supportsuite.agent

import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import tech.mkitsolutions.supportsuite.core.session.AgentStatus
import tech.mkitsolutions.supportsuite.core.session.AgentUserInterface
import tech.mkitsolutions.supportsuite.core.session.ConsentPrompt

/** One line in the chat view; [author] is empty for notices of the app (e.g. a received file). */
data class ChatLine(val author: String, val text: String, val fromCustomer: Boolean)

/** A supporter wants to send a file; the customer decides. */
class FilePrompt(val supporter: String?, val fileName: String, val size: Long)

/** Everything the screen shows about the session. */
data class SessionUiState(
    val running: Boolean = false,
    val status: AgentStatus? = null,
    val detail: String? = null,
    val supporters: List<String> = emptyList(),
    val securityCodes: Map<String, String> = emptyMap(),
    val chat: List<ChatLine> = emptyList(),
    val pendingConsent: ConsentPrompt? = null,
    val pendingFile: FilePrompt? = null,
    /** The customer allowed screen capture and it is running (Android asks separately, after the consent). */
    val screenShared: Boolean = false,
    /** The customer enabled the accessibility service: supporters with *control* can tap and type. */
    val controlAvailable: Boolean = false,
)

/**
 * The bridge between the session (running in [SupportService]) and the screen ([MainActivity]): the session reports
 * here, the screen observes [state] and answers the consent question. One session at a time.
 */
object SessionController : AgentUserInterface {
    private const val MAX_CHAT_LINES = 500

    private val mutableState = MutableStateFlow(SessionUiState())
    val state: StateFlow<SessionUiState> = mutableState.asStateFlow()

    @Volatile
    private var consentAnswer: CompletableDeferred<Boolean>? = null

    @Volatile
    private var fileAnswer: CompletableDeferred<Boolean>? = null

    /** Android's screen-capture dialog is open (the activity waits for its result). */
    @Volatile
    var screenRequestOpen = false

    /**
     * Whether the customer has a question open – consent for a supporter, an incoming file, Android's capture dialog.
     * Supporters' input is not injected meanwhile, so a supporter with control cannot answer in the customer's place
     * (docs/security-review.md, F9).
     */
    fun customerDeciding(): Boolean = state.value.let { it.pendingConsent != null || it.pendingFile != null } || screenRequestOpen

    /** A new session starts: forget the previous one. */
    fun reset() {
        consentAnswer?.complete(false)
        consentAnswer = null
        fileAnswer?.complete(false)
        fileAnswer = null
        screenRequestOpen = false
        mutableState.value = SessionUiState(running = true, controlAvailable = ControlService.instance != null)
    }

    fun stopped() = mutableState.update { it.copy(running = false, pendingConsent = null, pendingFile = null, supporters = emptyList(), screenShared = false) }

    fun screenShared(shared: Boolean) = mutableState.update { it.copy(screenShared = shared) }

    fun controlAvailable(available: Boolean) = mutableState.update { it.copy(controlAvailable = available) }

    /** The customer's answer to the open question; anything but an explicit "allow" denies. */
    fun answerConsent(granted: Boolean) {
        consentAnswer?.complete(granted)
    }

    fun addChat(line: ChatLine) = mutableState.update { it.copy(chat = (it.chat + line).takeLast(MAX_CHAT_LINES)) }

    /** A short notice of the app in the chat view (file received, clipboard sent …). */
    fun addNotice(text: String) = addChat(ChatLine("", text, fromCustomer = false))

    /** The customer's answer to the open file question; anything but an explicit "accept" declines. */
    fun answerFile(accepted: Boolean) {
        fileAnswer?.complete(accepted)
    }

    /** Asks whether to accept an incoming file; one question at a time (an older one counts as declined). */
    suspend fun requestFile(prompt: FilePrompt): Boolean {
        val answer = CompletableDeferred<Boolean>()
        fileAnswer?.complete(false)
        fileAnswer = answer
        mutableState.update { it.copy(pendingFile = prompt) }
        try {
            return answer.await()
        } finally {
            if (fileAnswer === answer) {
                fileAnswer = null
            }

            mutableState.update { if (it.pendingFile === prompt) it.copy(pendingFile = null) else it }
        }
    }

    override fun onStatusChanged(status: AgentStatus, detail: String?) =
        mutableState.update { it.copy(status = status, detail = detail) }

    override suspend fun requestConsent(prompt: ConsentPrompt): Boolean {
        val answer = CompletableDeferred<Boolean>()
        consentAnswer?.complete(false) // one question at a time; an older one counts as denied
        consentAnswer = answer
        mutableState.update { it.copy(pendingConsent = prompt) }
        try {
            return answer.await()
        } finally {
            if (consentAnswer === answer) {
                consentAnswer = null
            }

            mutableState.update { if (it.pendingConsent === prompt) it.copy(pendingConsent = null) else it }
        }
    }

    override fun onSecurityCode(supporterName: String, code: String) =
        mutableState.update { it.copy(securityCodes = it.securityCodes + (supporterName to code)) }

    override fun onSupportersChanged(names: List<String>) =
        mutableState.update { it.copy(supporters = names, securityCodes = it.securityCodes.filterKeys { name -> name in names }) }
}
