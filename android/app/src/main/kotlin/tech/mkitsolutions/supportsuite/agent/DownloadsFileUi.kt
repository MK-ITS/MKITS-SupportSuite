// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

package tech.mkitsolutions.supportsuite.agent

import android.content.ContentValues
import android.content.Context
import android.net.Uri
import android.os.Environment
import android.provider.MediaStore
import android.webkit.MimeTypeMap
import tech.mkitsolutions.supportsuite.core.files.FileTransferUi
import tech.mkitsolutions.supportsuite.core.files.IncomingFile
import java.io.IOException
import java.io.OutputStream

/**
 * Received files go to *Downloads/MKITS Support* through MediaStore (no storage permission needed). A file is written
 * as "pending" – invisible to other apps – and only published after its checksum matched; Android picks a free name
 * if one is taken, so nothing is overwritten. The customer answers each incoming file in the app.
 */
class DownloadsFileUi(private val context: Context) : FileTransferUi {
    override suspend fun confirmIncoming(supporter: String?, fileName: String, size: Long): Boolean =
        SessionController.requestFile(FilePrompt(supporter, fileName, size))

    override fun createIncoming(fileName: String, size: Long): IncomingFile {
        val resolver = context.contentResolver
        val values = ContentValues().apply {
            put(MediaStore.MediaColumns.DISPLAY_NAME, fileName)
            put(MediaStore.MediaColumns.MIME_TYPE, mimeType(fileName))
            put(MediaStore.MediaColumns.RELATIVE_PATH, "${Environment.DIRECTORY_DOWNLOADS}/$FOLDER")
            put(MediaStore.MediaColumns.IS_PENDING, 1)
        }
        val uri = resolver.insert(MediaStore.Downloads.EXTERNAL_CONTENT_URI, values) ?: throw IOException("Cannot create the file.")
        val stream = try {
            resolver.openOutputStream(uri) ?: throw IOException("Cannot open the file.")
        } catch (e: Exception) {
            resolver.delete(uri, null, null)
            throw e as? IOException ?: IOException("Cannot open the file.", e)
        }

        return PendingDownload(uri, stream)
    }

    override fun onFileReceived(fileName: String, location: String) =
        SessionController.addNotice(context.getString(R.string.file_received, location))

    override fun onTransferFailed(fileName: String, reason: String) =
        SessionController.addNotice(context.getString(if (reason == "cancelled") R.string.file_cancelled else R.string.file_failed, fileName))

    private inner class PendingDownload(private val uri: Uri, private val stream: OutputStream) : IncomingFile {
        override fun write(data: ByteArray) = stream.write(data)

        override fun commit(): String {
            stream.close()
            val resolver = context.contentResolver
            // The supporter is told the file was saved only after this returns: a row still pending is not saved.
            val published = try {
                resolver.update(uri, ContentValues().apply { put(MediaStore.MediaColumns.IS_PENDING, 0) }, null, null)
            } catch (e: SecurityException) {
                throw IOException("the download could not be published", e)
            }
            if (published < 1) {
                throw IOException("the download could not be published")
            }

            val name = resolver.query(uri, arrayOf(MediaStore.MediaColumns.DISPLAY_NAME), null, null, null)?.use { cursor ->
                if (cursor.moveToFirst()) cursor.getString(0) else null
            }

            return "${Environment.DIRECTORY_DOWNLOADS}/$FOLDER/${name.orEmpty()}"
        }

        override fun discard() {
            try {
                stream.close()
            } catch (e: IOException) {
                // the file is removed anyway
            }

            try {
                context.contentResolver.delete(uri, null, null)
            } catch (e: SecurityException) {
                // best effort: a pending row is hidden from other apps and removed by the system after a week
            }
        }
    }

    private companion object {
        const val FOLDER = "MKITS Support"

        fun mimeType(fileName: String): String =
            MimeTypeMap.getSingleton().getMimeTypeFromExtension(fileName.substringAfterLast('.', "").lowercase()) ?: "application/octet-stream"
    }
}
