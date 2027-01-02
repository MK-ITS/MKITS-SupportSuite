// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

package tech.mkitsolutions.supportsuite.agent

import android.Manifest
import android.app.Activity
import android.app.AlertDialog
import android.content.ClipboardManager
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.graphics.Typeface
import android.media.projection.MediaProjectionConfig
import android.media.projection.MediaProjectionManager
import android.os.Build
import android.os.Bundle
import android.provider.Settings
import android.text.InputType
import android.text.format.Formatter
import android.view.View
import android.view.ViewGroup.LayoutParams.MATCH_PARENT
import android.view.ViewGroup.LayoutParams.WRAP_CONTENT
import android.widget.Button
import android.widget.EditText
import android.widget.LinearLayout
import android.widget.ScrollView
import android.widget.TextView
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.flow.collectLatest
import kotlinx.coroutines.launch
import tech.mkitsolutions.supportsuite.core.session.ConsentPrompt
import java.net.URI

/**
 * The only screen: server and code to start a session; while it runs, its status, the connected supporters with the
 * security codes, the chat and "End session" (always available). The consent question is shown here as a dialog; after
 * "Allow" Android's own screen-capture dialog follows (the customer can also share the screen later, or again).
 */
class MainActivity : Activity() {
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Main)
    private var observer: Job? = null
    private var consentDialog: AlertDialog? = null
    private var shownPrompt: ConsentPrompt? = null
    private var fileDialog: AlertDialog? = null
    private var shownFile: FilePrompt? = null

    private lateinit var form: LinearLayout
    private lateinit var server: EditText
    private lateinit var code: EditText
    private lateinit var status: TextView
    private lateinit var supporters: TextView
    private lateinit var chatLog: TextView
    private lateinit var chatInput: EditText
    private lateinit var sessionPanel: LinearLayout
    private lateinit var screenState: TextView
    private lateinit var shareScreen: Button
    private lateinit var controlState: TextView
    private lateinit var enableControl: Button
    private lateinit var transferButtons: LinearLayout

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(buildLayout())
        server.setText(preferences().getString(PREF_SERVER, ""))
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU && checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED) {
            requestPermissions(arrayOf(Manifest.permission.POST_NOTIFICATIONS), 1)
        }
    }

    override fun onStart() {
        super.onStart()
        observer = scope.launch { SessionController.state.collectLatest { render(it) } }
    }

    override fun onStop() {
        observer?.cancel()
        super.onStop()
    }

    override fun onActivityResult(requestCode: Int, resultCode: Int, data: Intent?) {
        super.onActivityResult(requestCode, resultCode, data)
        if (requestCode == REQUEST_SCREEN) {
            SessionController.screenRequestOpen = false
        }

        if (requestCode == REQUEST_SCREEN && resultCode == RESULT_OK && data != null) {
            SupportService.startCapture(this, resultCode, data)
        }

        val document = data?.data
        if (requestCode == REQUEST_FILE && resultCode == RESULT_OK && document != null) {
            SupportService.sendFile(this, document)
        }
    }

    override fun onDestroy() {
        consentDialog?.dismiss()
        fileDialog?.dismiss()
        scope.cancel()
        super.onDestroy()
    }

    private fun connect() {
        val serverText = server.text.toString().trim()
        val codeText = code.text.toString().filterNot { it.isWhitespace() }
        val uri = runCatching { URI(serverText) }.getOrNull()
        // https only: Android blocks unencrypted connections for apps anyway (no cleartext traffic allowed).
        if (uri == null || uri.host.isNullOrEmpty() || uri.scheme?.lowercase() != "https") {
            server.error = getString(R.string.invalid_server)
            return
        }

        if (codeText.isEmpty()) {
            code.error = getString(R.string.invalid_code)
            return
        }

        preferences().edit().putString(PREF_SERVER, serverText).apply()
        SupportService.start(this, serverText, codeText)
    }

    private fun sendChat() {
        val text = chatInput.text.toString().trim()
        val chat = SupportService.chatHandler ?: return
        if (text.isEmpty()) {
            return
        }

        scope.launch {
            if (chat.send(getString(R.string.chat_author), text, System.currentTimeMillis())) {
                SessionController.addChat(ChatLine(getString(R.string.chat_you), text, fromCustomer = true))
                chatInput.setText("")
            }
        }
    }

    /** The customer picks a document to send (Android's file picker; the app gets access to that file only). */
    private fun pickFile() {
        val intent = Intent(Intent.ACTION_OPEN_DOCUMENT).addCategory(Intent.CATEGORY_OPENABLE).setType("*/*")
        startActivityForResult(intent, REQUEST_FILE)
    }

    /** Sends the clipboard text on the customer's request (Android lets the app read it only now, in front). */
    private fun sendClipboard() {
        val clipboard = SupportService.clipboardHandler ?: return
        val text = getSystemService(ClipboardManager::class.java).primaryClip
            ?.takeIf { it.itemCount > 0 }?.getItemAt(0)?.coerceToText(this)?.toString().orEmpty()
        scope.launch {
            SessionController.addNotice(getString(if (clipboard.send(text)) R.string.clipboard_sent else R.string.clipboard_not_sent))
        }
    }

    private fun render(state: SessionUiState) {
        form.visibility = if (state.running) View.GONE else View.VISIBLE
        sessionPanel.visibility = if (state.running || state.status != null) View.VISIBLE else View.GONE
        status.text = if (state.status == null) "" else StatusTexts.of(this, state)
        val lines = mutableListOf<String>()
        if (state.supporters.isNotEmpty()) {
            lines += getString(R.string.supporters, state.supporters.joinToString(", "))
        }

        state.securityCodes.forEach { (name, securityCode) -> lines += getString(R.string.security_code, name, securityCode) }
        supporters.text = lines.joinToString("\n")
        val connected = state.running && state.supporters.isNotEmpty()
        screenState.visibility = if (connected) View.VISIBLE else View.GONE
        screenState.setText(if (state.screenShared) R.string.screen_shared else R.string.screen_not_shared)
        shareScreen.visibility = if (connected && !state.screenShared) View.VISIBLE else View.GONE
        controlState.visibility = if (state.running) View.VISIBLE else View.GONE
        controlState.setText(if (state.controlAvailable) R.string.control_on else R.string.control_off)
        enableControl.visibility = if (state.running && !state.controlAvailable) View.VISIBLE else View.GONE
        chatLog.text = state.chat.joinToString("\n") { if (it.author.isEmpty()) "– ${it.text}" else "${it.author}: ${it.text}" }
        transferButtons.visibility = if (connected) View.VISIBLE else View.GONE
        showConsent(state.pendingConsent)
        showFileQuestion(state.pendingFile)
    }

    /** Like the consent: stays until answered (or the supporter gives up); never accepts by itself. */
    private fun showFileQuestion(prompt: FilePrompt?) {
        if (prompt === shownFile) {
            return
        }

        fileDialog?.dismiss()
        fileDialog = null
        shownFile = prompt
        if (prompt == null) {
            return
        }

        fileDialog = AlertDialog.Builder(this)
            .setTitle(R.string.file_title)
            .setMessage(
                getString(
                    R.string.file_text, prompt.fileName, Formatter.formatShortFileSize(this, prompt.size),
                    prompt.supporter ?: getString(R.string.file_supporter),
                ),
            )
            .setCancelable(false)
            .setPositiveButton(R.string.file_accept) { _, _ -> SessionController.answerFile(true) }
            .setNegativeButton(R.string.file_decline) { _, _ -> SessionController.answerFile(false) }
            .show()
    }

    /** The question stays until it is answered; it never grants by itself. */
    private fun showConsent(prompt: ConsentPrompt?) {
        if (prompt === shownPrompt) {
            return
        }

        consentDialog?.dismiss()
        consentDialog = null
        shownPrompt = prompt
        if (prompt == null) {
            return
        }

        consentDialog = AlertDialog.Builder(this)
            .setTitle(R.string.consent_title)
            .setMessage(getString(R.string.consent_text, prompt.supporterName, prompt.serverHost, StatusTexts.permissions(this, prompt.permissions)))
            .setCancelable(false)
            .setPositiveButton(R.string.consent_allow) { _, _ ->
                SessionController.answerConsent(true)
                if ("view" in prompt.permissions && !SessionController.state.value.screenShared) {
                    requestScreen() // Android asks itself whether the screen may be captured
                }
            }
            .setNegativeButton(R.string.consent_deny) { _, _ -> SessionController.answerConsent(false) }
            .show()
    }

    /** Android's dialog for screen capture; the whole screen only (Android 14+ would also offer a single app). */
    private fun requestScreen() {
        val manager = getSystemService(MediaProjectionManager::class.java)
        val intent = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE) {
            manager.createScreenCaptureIntent(MediaProjectionConfig.createConfigForDefaultDisplay())
        } else {
            manager.createScreenCaptureIntent()
        }

        SessionController.screenRequestOpen = true // no supporter input until the customer answered Android's dialog
        startActivityForResult(intent, REQUEST_SCREEN)
    }

    private fun buildLayout(): View {
        val padding = (16 * resources.displayMetrics.density).toInt()
        val root = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(padding, padding, padding, padding)
        }

        form = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL }
        form.addView(TextView(this).apply { setText(R.string.intro) })
        server = EditText(this).apply {
            setHint(R.string.server_hint)
            inputType = InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_URI
            isSingleLine = true
        }
        code = EditText(this).apply {
            setHint(R.string.code_hint)
            inputType = InputType.TYPE_CLASS_NUMBER
            isSingleLine = true
        }
        form.addView(server, LinearLayout.LayoutParams(MATCH_PARENT, WRAP_CONTENT))
        form.addView(code, LinearLayout.LayoutParams(MATCH_PARENT, WRAP_CONTENT))
        form.addView(Button(this).apply {
            setText(R.string.connect)
            setOnClickListener { connect() }
        })
        root.addView(form)

        sessionPanel = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            visibility = View.GONE
        }
        status = TextView(this).apply { setTypeface(typeface, Typeface.BOLD) }
        supporters = TextView(this)
        chatLog = TextView(this)
        chatInput = EditText(this).apply {
            setHint(R.string.chat_hint)
            isSingleLine = true
        }
        screenState = TextView(this)
        shareScreen = Button(this).apply {
            setText(R.string.share_screen)
            setOnClickListener { requestScreen() }
        }
        sessionPanel.addView(status)
        sessionPanel.addView(supporters)
        controlState = TextView(this)
        enableControl = Button(this).apply {
            setText(R.string.enable_control)
            // Android lets only the customer switch on an accessibility service, in its settings.
            setOnClickListener { startActivity(Intent(Settings.ACTION_ACCESSIBILITY_SETTINGS)) }
        }
        sessionPanel.addView(screenState)
        sessionPanel.addView(shareScreen)
        sessionPanel.addView(controlState)
        sessionPanel.addView(enableControl)
        transferButtons = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            addView(Button(this@MainActivity).apply {
                setText(R.string.send_file)
                setOnClickListener { pickFile() }
            })
            addView(Button(this@MainActivity).apply {
                setText(R.string.send_clipboard)
                setOnClickListener { sendClipboard() }
            })
        }
        sessionPanel.addView(transferButtons)
        sessionPanel.addView(Button(this).apply {
            setText(R.string.end_session)
            setOnClickListener { SupportService.end(this@MainActivity) }
        })
        sessionPanel.addView(ScrollView(this).apply { addView(chatLog) }, LinearLayout.LayoutParams(MATCH_PARENT, 0, 1f))
        sessionPanel.addView(chatInput, LinearLayout.LayoutParams(MATCH_PARENT, WRAP_CONTENT))
        sessionPanel.addView(Button(this).apply {
            setText(R.string.chat_send)
            setOnClickListener { sendChat() }
        })
        root.addView(sessionPanel, LinearLayout.LayoutParams(MATCH_PARENT, 0, 1f))
        return root
    }

    private fun preferences() = getSharedPreferences(PREFERENCES, Context.MODE_PRIVATE)

    private companion object {
        const val PREFERENCES = "agent"
        const val PREF_SERVER = "server"
        const val REQUEST_SCREEN = 2
        const val REQUEST_FILE = 3
    }
}
