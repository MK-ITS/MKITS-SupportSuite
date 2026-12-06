// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

package tech.mkitsolutions.supportsuite.core.session

/** Where the session is, for the app's status line and notification. */
enum class AgentStatus { CONNECTING, WAITING_FOR_SUPPORTER, AWAITING_CONSENT, ACTIVE, RECONNECTING, ENDED }

/** What the customer is asked before a supporter may connect. */
data class ConsentPrompt(
    /** The server the app is connected to (host only). */
    val serverHost: String,
    /** The supporter as the server knows them. */
    val supporterName: String,
    /** Wire names of the requested permissions ("view", "control", "files", "shell", "clipboard"). */
    val permissions: List<String>,
)

/**
 * The app side of a session (`IAgentUserInterface` in the C# agent core). Called from the session's coroutine; the
 * app switches to its main thread itself.
 */
interface AgentUserInterface {
    fun onStatusChanged(status: AgentStatus, detail: String?)

    /** Asks the customer; `true` grants. Must never grant without the customer's answer. */
    suspend fun requestConsent(prompt: ConsentPrompt): Boolean

    /** The code to compare with the supporter (e.g. by phone). */
    fun onSecurityCode(supporterName: String, code: String)

    /** The supporters currently connected (for the banner the customer always sees). */
    fun onSupportersChanged(names: List<String>)
}
