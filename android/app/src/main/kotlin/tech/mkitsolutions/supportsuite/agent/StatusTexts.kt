// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

package tech.mkitsolutions.supportsuite.agent

import android.content.Context
import tech.mkitsolutions.supportsuite.core.session.AgentStatus

/** Localized texts for states, errors and permissions (res/values, res/values-de). */
object StatusTexts {
    fun of(context: Context, state: SessionUiState): String = when (state.status) {
        null, AgentStatus.CONNECTING -> context.getString(R.string.status_connecting, state.detail.orEmpty())
        AgentStatus.WAITING_FOR_SUPPORTER -> context.getString(R.string.status_waiting)
        AgentStatus.AWAITING_CONSENT -> context.getString(R.string.status_awaiting_consent)
        AgentStatus.ACTIVE -> context.getString(R.string.status_active)
        AgentStatus.RECONNECTING -> context.getString(R.string.status_reconnecting)
        AgentStatus.ENDED -> state.detail?.let { context.getString(R.string.status_error, reason(context, it)) } ?: context.getString(R.string.status_ended)
    }

    /** An error code or end reason in words; unknown codes are shown as they are. */
    fun reason(context: Context, code: String): String = when (code) {
        "AUTH_FAILED" -> context.getString(R.string.error_AUTH_FAILED)
        "PROTOCOL_MISMATCH" -> context.getString(R.string.error_PROTOCOL_MISMATCH)
        "CONNECTION_FAILED" -> context.getString(R.string.error_CONNECTION_FAILED)
        "CONNECTION_LOST" -> context.getString(R.string.error_CONNECTION_LOST)
        "IP_BLOCKED" -> context.getString(R.string.error_IP_BLOCKED)
        "RECORDING_UNSUPPORTED" -> context.getString(R.string.error_RECORDING_UNSUPPORTED)
        "ended_by_supporter" -> context.getString(R.string.reason_ended_by_supporter)
        "ended_by_customer" -> context.getString(R.string.reason_ended_by_customer)
        "consent_denied" -> context.getString(R.string.reason_consent_denied)
        "consent_timeout" -> context.getString(R.string.reason_consent_timeout)
        "code_expired" -> context.getString(R.string.reason_code_expired)
        "connection_lost" -> context.getString(R.string.reason_connection_lost)
        else -> code
    }

    fun permissions(context: Context, names: List<String>): String = names.joinToString(", ") { name ->
        when (name) {
            "view" -> context.getString(R.string.permission_view)
            "control" -> context.getString(R.string.permission_control)
            "files" -> context.getString(R.string.permission_files)
            "shell" -> context.getString(R.string.permission_shell)
            "clipboard" -> context.getString(R.string.permission_clipboard)
            "shell_admin" -> context.getString(R.string.permission_shell_admin)
            else -> name
        }
    }
}
