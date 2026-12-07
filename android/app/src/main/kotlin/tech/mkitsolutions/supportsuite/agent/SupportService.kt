// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

package tech.mkitsolutions.supportsuite.agent

import android.Manifest
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.content.pm.ServiceInfo
import android.media.projection.MediaProjectionManager
import android.net.Uri
import android.os.Build
import android.os.Handler
import android.os.IBinder
import android.os.Looper
import android.provider.OpenableColumns
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.flow.collectLatest
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import tech.mkitsolutions.supportsuite.core.clipboard.ClipboardHandler
import tech.mkitsolutions.supportsuite.core.files.FileTransferHandler
import tech.mkitsolutions.supportsuite.core.files.OutgoingFile
import tech.mkitsolutions.supportsuite.core.input.TouchInputHandler
import tech.mkitsolutions.supportsuite.core.screen.ScreenStreamer
import tech.mkitsolutions.supportsuite.core.session.AgentSession
import tech.mkitsolutions.supportsuite.core.session.AgentSessionOptions
import tech.mkitsolutions.supportsuite.core.session.ChatHandler
import tech.mkitsolutions.supportsuite.core.transport.OkHttpFrameConnector
import tech.mkitsolutions.supportsuite.protocol.v0.MachineInfo
import java.io.IOException
import java.net.URI

/**
 * Runs one support session as a foreground service, so it keeps going while the customer uses other apps. The
 * notification is always visible while a session runs (the customer always sees that someone may connect). Once the
 * customer allowed screen capture in the system dialog, the service also holds the MediaProjection (foreground type
 * mediaProjection) until the session ends or the projection is stopped.
 */
class SupportService : Service() {
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
    private val mainHandler = Handler(Looper.getMainLooper())
    private var session: AgentSession? = null
    private var sessionJob: Job? = null
    private val screen = SwitchableScreenSource()
    private var streamer: ScreenStreamer? = null

    @Volatile
    private var capture: ScreenCapture? = null

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        when (intent?.action) {
            ACTION_START -> start(intent)
            ACTION_END -> scope.launch { session?.end() }
            ACTION_CAPTURE -> startCapture(intent)
            ACTION_SEND_FILE -> intent.data?.let { sendFile(it) }
        }

        if (sessionJob?.isActive != true && intent?.action != ACTION_START) {
            stopSelf(startId) // nothing to end or share without a session
        }

        return START_NOT_STICKY // a session never restarts by itself
    }

    override fun onDestroy() {
        stopCapture()
        streamer?.close()
        scope.cancel()
        SessionController.answerConsent(false)
        SessionController.answerFile(false)
        SessionController.stopped()
        super.onDestroy()
    }

    private fun start(intent: Intent) {
        if (sessionJob?.isActive == true) {
            return
        }

        val server = URI(intent.getStringExtra(EXTRA_SERVER).orEmpty())
        val code = intent.getStringExtra(EXTRA_CODE).orEmpty()
        startInForeground(getString(R.string.status_connecting, server.host.orEmpty()), consent = false)

        SessionController.reset()
        val chat = ChatHandler { author, text -> SessionController.addChat(ChatLine(author, text, fromCustomer = false)) }
        chatHandler = chat
        val screenStreamer = ScreenStreamer(screen, scope)
        streamer = screenStreamer
        val injector = SessionInjector(this)
        val files = FileTransferHandler(DownloadsFileUi(this), scope)
        fileHandler = files
        val clipboard = ClipboardHandler { text ->
            // Writing the clipboard is allowed in the background (reading is not); Android shows its own notice.
            mainHandler.post { getSystemService(ClipboardManager::class.java).setPrimaryClip(ClipData.newPlainText("MKITS Support", text)) }
        }
        clipboardHandler = clipboard
        val agent = AgentSession(
            AgentSessionOptions(server, code, machineInfo(), BuildConfig.VERSION_NAME),
            OkHttpFrameConnector(), SessionController, listOf(chat, screenStreamer, TouchInputHandler(injector), files, clipboard),
        )
        session = agent
        sessionJob = scope.launch {
            try {
                agent.run()
            } finally {
                injector.active = false // no input after the session, whatever is still queued
                chatHandler = null
                fileHandler = null
                clipboardHandler = null
                stopCapture()
                screenStreamer.close()
                SessionController.stopped()
                stopForeground(STOP_FOREGROUND_REMOVE)
                stopSelf()
            }
        }

        // The notification follows the session: status, and a hint while a supporter waits for consent.
        scope.launch {
            SessionController.state.collectLatest { state ->
                val allowed = Build.VERSION.SDK_INT < Build.VERSION_CODES.TIRAMISU ||
                    checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) == PackageManager.PERMISSION_GRANTED
                if (state.running && allowed) {
                    val text = when {
                        state.pendingConsent != null -> getString(R.string.notification_consent)
                        state.pendingFile != null -> getString(R.string.notification_file)
                        state.screenShared -> getString(R.string.notification_screen_shared, StatusTexts.of(this@SupportService, state))
                        else -> StatusTexts.of(this@SupportService, state)
                    }
                    notificationManager().notify(NOTIFICATION_ID, notification(text, consent = state.pendingConsent != null || state.pendingFile != null))
                }
            }
        }
    }

    private fun startInForeground(text: String, consent: Boolean, projection: Boolean = false) {
        val type = ServiceInfo.FOREGROUND_SERVICE_TYPE_DATA_SYNC or (if (projection) ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PROJECTION else 0)
        startForeground(NOTIFICATION_ID, notification(text, consent), type)
    }

    /** The customer allowed screen capture in the system dialog: start the projection for the running session. */
    private fun startCapture(intent: Intent) {
        val screenStreamer = streamer
        val resultCode = intent.getIntExtra(EXTRA_RESULT_CODE, 0)
        val grant = grantOf(intent)
        if (sessionJob?.isActive != true || screenStreamer == null || capture != null || grant == null) {
            return
        }

        // Android 14+: the service must run as a mediaProjection foreground service before it takes the projection.
        startInForeground(getString(R.string.notification_screen_shared, StatusTexts.of(this, SessionController.state.value)), consent = false, projection = true)
        val projection = try {
            getSystemService(MediaProjectionManager::class.java).getMediaProjection(resultCode, grant)
        } catch (e: SecurityException) {
            null // the grant was already used or is not valid (any more)
        }

        if (projection == null) {
            startInForeground(StatusTexts.of(this, SessionController.state.value), consent = false)
            return
        }

        capture = ScreenCapture(
            this, projection,
            onResized = { scope.launch { screenStreamer.sourceChanged() } },
            onStopped = { mainHandler.post { captureEnded() } },
        ).also { screen.current = it }
        SessionController.screenShared(true)
        scope.launch { screenStreamer.sourceChanged() }
    }

    /** The projection stopped (customer, system, screen lock): the supporters see that no screen is shared. */
    private fun captureEnded() {
        if (capture == null) {
            return
        }

        capture = null
        screen.current = null
        SessionController.screenShared(false)
        streamer?.let { scope.launch { it.sourceChanged() } }
        if (sessionJob?.isActive == true) {
            startInForeground(StatusTexts.of(this, SessionController.state.value), consent = false)
        }
    }

    /** Sends a file the customer picked to every supporter allowed to receive files (each one decides). */
    private fun sendFile(uri: Uri) {
        val files = fileHandler ?: return
        scope.launch {
            val (name, size) = withContext(Dispatchers.IO) { describe(uri) } ?: return@launch
            val sent = try {
                withContext(Dispatchers.IO) {
                    files.sendFile(OutgoingFile(name, size) { contentResolver.openInputStream(uri) ?: throw IOException("The file cannot be read.") })
                }
            } catch (e: IOException) {
                false
            } catch (e: SecurityException) {
                false // access to the picked file is gone
            }

            SessionController.addNotice(getString(if (sent) R.string.file_sent else R.string.file_not_sent, name))
        }
    }

    /** Name and size of a picked document; `null` if the provider does not tell. */
    private fun describe(uri: Uri): Pair<String, Long>? =
        contentResolver.query(uri, arrayOf(OpenableColumns.DISPLAY_NAME, OpenableColumns.SIZE), null, null, null)?.use { cursor ->
            if (!cursor.moveToFirst() || cursor.isNull(1)) null else (cursor.getString(0) ?: "file") to cursor.getLong(1)
        }

    private fun stopCapture() {
        val running = capture ?: return
        capture = null
        screen.current = null
        running.close()
    }

    private fun notification(text: String, consent: Boolean): Notification {
        val manager = notificationManager()
        if (manager.getNotificationChannel(CHANNEL_ID) == null) {
            manager.createNotificationChannel(NotificationChannel(CHANNEL_ID, getString(R.string.notification_channel), NotificationManager.IMPORTANCE_HIGH))
        }

        val open = PendingIntent.getActivity(
            this, 0, Intent(this, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_SINGLE_TOP),
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT,
        )
        return Notification.Builder(this, CHANNEL_ID)
            .setSmallIcon(android.R.drawable.ic_dialog_info)
            .setContentTitle(getString(R.string.notification_title))
            .setContentText(text)
            .setContentIntent(open)
            .setOngoing(true)
            .setCategory(if (consent) Notification.CATEGORY_CALL else Notification.CATEGORY_SERVICE)
            .setOnlyAlertOnce(!consent)
            .build()
    }

    private fun notificationManager() = getSystemService(NotificationManager::class.java)

    private fun machineInfo(): MachineInfo = MachineInfo.newBuilder()
        .setMachineName("${Build.MANUFACTURER} ${Build.MODEL}".trim())
        .setOsName("Android")
        .setOsVersion(Build.VERSION.RELEASE.orEmpty())
        .build()

    companion object {
        private const val ACTION_START = "tech.mkitsolutions.supportsuite.agent.START"
        private const val ACTION_END = "tech.mkitsolutions.supportsuite.agent.END"
        private const val ACTION_CAPTURE = "tech.mkitsolutions.supportsuite.agent.CAPTURE"
        private const val ACTION_SEND_FILE = "tech.mkitsolutions.supportsuite.agent.SEND_FILE"
        private const val EXTRA_RESULT_CODE = "resultCode"
        private const val EXTRA_GRANT = "grant"
        private const val EXTRA_SERVER = "server"
        private const val EXTRA_CODE = "code"
        private const val CHANNEL_ID = "session"
        private const val NOTIFICATION_ID = 1

        /** The chat of the running session (to send the customer's messages). */
        @Volatile
        var chatHandler: ChatHandler? = null
            private set

        /** The clipboard of the running session (to send the customer's clipboard on request). */
        @Volatile
        var clipboardHandler: ClipboardHandler? = null
            private set

        @Volatile
        private var fileHandler: FileTransferHandler? = null

        /** Sends a document the customer picked (ACTION_OPEN_DOCUMENT) in the running session. */
        fun sendFile(context: Context, uri: Uri) {
            context.startService(Intent(context, SupportService::class.java).setAction(ACTION_SEND_FILE).setData(uri))
        }

        fun start(context: Context, server: String, code: String) {
            context.startForegroundService(
                Intent(context, SupportService::class.java).setAction(ACTION_START).putExtra(EXTRA_SERVER, server).putExtra(EXTRA_CODE, code),
            )
        }

        fun end(context: Context) {
            context.startService(Intent(context, SupportService::class.java).setAction(ACTION_END))
        }

        /** Hands the result of the system's screen-capture dialog to the running session. */
        fun startCapture(context: Context, resultCode: Int, grant: Intent) {
            context.startService(
                Intent(context, SupportService::class.java).setAction(ACTION_CAPTURE).putExtra(EXTRA_RESULT_CODE, resultCode).putExtra(EXTRA_GRANT, grant),
            )
        }

        private fun grantOf(intent: Intent): Intent? =
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                intent.getParcelableExtra(EXTRA_GRANT, Intent::class.java)
            } else {
                @Suppress("DEPRECATION") // the typed variant exists from Android 13 on; minSdk is 29 (Android 10)
                intent.getParcelableExtra(EXTRA_GRANT)
            }
    }
}
