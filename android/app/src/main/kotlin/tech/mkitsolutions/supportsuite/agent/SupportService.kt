// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

package tech.mkitsolutions.supportsuite.agent

import android.Manifest
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.content.pm.ServiceInfo
import android.os.Build
import android.os.IBinder
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.flow.collectLatest
import kotlinx.coroutines.launch
import tech.mkitsolutions.supportsuite.core.session.AgentSession
import tech.mkitsolutions.supportsuite.core.session.AgentSessionOptions
import tech.mkitsolutions.supportsuite.core.session.ChatHandler
import tech.mkitsolutions.supportsuite.core.transport.OkHttpFrameConnector
import tech.mkitsolutions.supportsuite.protocol.v0.MachineInfo
import java.net.URI

/**
 * Runs one support session as a foreground service, so it keeps going while the customer uses other apps. The
 * notification is always visible while a session runs (the customer always sees that someone may connect).
 */
class SupportService : Service() {
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
    private var session: AgentSession? = null
    private var sessionJob: Job? = null

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        when (intent?.action) {
            ACTION_START -> start(intent)
            ACTION_END -> scope.launch { session?.end() }
        }

        return START_NOT_STICKY // a session never restarts by itself
    }

    override fun onDestroy() {
        scope.cancel()
        SessionController.answerConsent(false)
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
        val agent = AgentSession(
            AgentSessionOptions(server, code, machineInfo(), BuildConfig.VERSION_NAME),
            OkHttpFrameConnector(), SessionController, listOf(chat),
        )
        session = agent
        sessionJob = scope.launch {
            try {
                agent.run()
            } finally {
                chatHandler = null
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
                    val text = if (state.pendingConsent != null) getString(R.string.notification_consent) else StatusTexts.of(this@SupportService, state)
                    notificationManager().notify(NOTIFICATION_ID, notification(text, consent = state.pendingConsent != null))
                }
            }
        }
    }

    private fun startInForeground(text: String, consent: Boolean) {
        startForeground(NOTIFICATION_ID, notification(text, consent), ServiceInfo.FOREGROUND_SERVICE_TYPE_DATA_SYNC)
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
        private const val EXTRA_SERVER = "server"
        private const val EXTRA_CODE = "code"
        private const val CHANNEL_ID = "session"
        private const val NOTIFICATION_ID = 1

        /** The chat of the running session (to send the customer's messages). */
        @Volatile
        var chatHandler: ChatHandler? = null
            private set

        fun start(context: Context, server: String, code: String) {
            context.startForegroundService(
                Intent(context, SupportService::class.java).setAction(ACTION_START).putExtra(EXTRA_SERVER, server).putExtra(EXTRA_CODE, code),
            )
        }

        fun end(context: Context) {
            context.startService(Intent(context, SupportService::class.java).setAction(ACTION_END))
        }
    }
}
