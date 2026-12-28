// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

package tech.mkitsolutions.supportsuite.core.files

/**
 * Rules for files received over the file channel (docs/protocol.md §5, threat T14) – the same as
 * `Common/Files/TransferFiles.cs`: the peer's name is sanitized and transfer ids are opaque tokens.
 */
object TransferFiles {
    /** Largest chunk on the wire. */
    const val CHUNK_SIZE = 64 * 1024

    /** Most bytes a sender has on the way before the receiver acknowledged them (`FileAck`), far below the relay's 16 MiB queue limit. */
    const val ACK_WINDOW = 2L * 1024 * 1024

    /** A sender gives up (reason `timeout`) when no acknowledgment arrives for this long. */
    const val ACK_TIMEOUT_MILLIS = 60_000L

    /**
     * After `FileComplete` a sender waits this long for `FileAck{saved}` or a `FileCancel` (checksum, storage); no answer
     * counts as sent – a receiver before protocol 0.8 never confirms.
     */
    const val SAVE_TIMEOUT_MILLIS = 30_000L

    /** Largest file accepted or offered. */
    const val MAX_FILE_SIZE = 4L * 1024 * 1024 * 1024

    private const val MAX_NAME = 200
    private const val MAX_EXTENSION = 20

    private val reservedNames = setOf(
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    )

    /**
     * Makes a received name safe: no directories, no characters invalid on Windows or Linux, no control or format
     * characters (bidirectional overrides could disguise the extension), no reserved device names,
     * no trailing dots/spaces, at most 200 characters. Never returns an empty name.
     */
    fun sanitizeFileName(name: String?): String {
        val candidate = name.orEmpty().replace('\\', '/').substringAfterLast('/')
        val cleaned = buildString(candidate.length) {
            // By code point, so format characters outside the BMP (U+E0001…) are found too.
            candidate.codePoints().forEach { c ->
                // Format characters include the bidirectional overrides: "invoice\u202Efdp.exe" would show as "invoiceexe.pdf".
                val format = Character.getType(c) == Character.FORMAT.toInt()
                if (Character.isISOControl(c) || format || (c < 0x80 && Char(c) in "<>:\"|?*")) {
                    append('_')
                } else {
                    appendCodePoint(c)
                }
            }
        }

        var result = cleaned.trim().trimEnd('.', ' ')
        if (result.length > MAX_NAME) {
            val dot = result.lastIndexOf('.')
            val extension = if (dot >= 0) result.substring(dot) else ""
            result = if (extension.isNotEmpty() && extension.length <= MAX_EXTENSION) {
                result.take(MAX_NAME - extension.length) + extension
            } else {
                result.take(MAX_NAME)
            }
        }

        if (result.isEmpty() || result.all { it == '.' }) {
            return "file"
        }

        val stem = result.substringBefore('.')
        return if (reservedNames.any { it.equals(stem, ignoreCase = true) }) "_$result" else result
    }

    /** Transfer ids are opaque tokens: 1–64 letters, digits, '-' or '_'. */
    fun isValidTransferId(transferId: String?): Boolean =
        !transferId.isNullOrEmpty() && transferId.length <= 64 &&
            transferId.all { it in 'a'..'z' || it in 'A'..'Z' || it in '0'..'9' || it == '-' || it == '_' }
}
