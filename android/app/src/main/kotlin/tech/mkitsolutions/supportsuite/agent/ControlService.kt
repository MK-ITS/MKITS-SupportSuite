// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

package tech.mkitsolutions.supportsuite.agent

import android.accessibilityservice.AccessibilityService
import android.accessibilityservice.GestureDescription
import android.content.Context
import android.content.Intent
import android.graphics.Path
import android.hardware.display.DisplayManager
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.view.Display
import android.view.Surface
import android.view.accessibility.AccessibilityEvent
import android.view.accessibility.AccessibilityNodeInfo
import tech.mkitsolutions.supportsuite.core.input.EditKey
import tech.mkitsolutions.supportsuite.core.input.GlobalAction
import tech.mkitsolutions.supportsuite.core.input.InputInjector
import tech.mkitsolutions.supportsuite.core.input.TouchPoint

/**
 * The accessibility service the customer enables once in Android's settings, so a supporter can control the phone
 * (ADR-0012: Android allows input from other apps only this way). It performs gestures, Back/Home/Recents and edits
 * the focused text field – and only on behalf of a running session ([SessionInjector] checks that). It reads no
 * screen content except the focused text field it types into, and it reacts to no accessibility events.
 */
class ControlService : AccessibilityService() {
    override fun onServiceConnected() {
        super.onServiceConnected()
        instance = this
        SessionController.controlAvailable(true)
    }

    override fun onUnbind(intent: Intent?): Boolean {
        clearInstance()
        return super.onUnbind(intent)
    }

    override fun onDestroy() {
        clearInstance()
        super.onDestroy()
    }

    override fun onAccessibilityEvent(event: AccessibilityEvent?) = Unit

    override fun onInterrupt() = Unit

    private fun clearInstance() {
        if (instance === this) {
            instance = null
            SessionController.controlAvailable(false)
        }
    }

    companion object {
        /** The running service; `null` while the customer has not enabled it. */
        @Volatile
        var instance: ControlService? = null
            private set
    }
}

/**
 * [InputInjector] for one session: forwards to [ControlService] while it runs, does nothing otherwise. Everything runs
 * on the main thread, one gesture at a time; scroll notches that arrive during a gesture are added up.
 */
class SessionInjector(context: Context) : InputInjector {
    private val main = Handler(Looper.getMainLooper())
    private val display: Display = context.getSystemService(DisplayManager::class.java).getDisplay(Display.DEFAULT_DISPLAY)
    private var gestureRunning = false
    private var pendingScroll: FloatArray? = null

    @Volatile
    var active = true

    override fun stroke(points: List<TouchPoint>) = onMain { service ->
        if (points.isEmpty()) {
            return@onMain
        }

        val (width, height) = screenSize()
        val path = Path()
        path.moveTo(points[0].x * width, points[0].y * height)
        for (point in points.drop(1)) {
            path.lineTo(point.x * width, point.y * height)
        }

        val duration = points.last().timeMillis.coerceIn(MIN_TAP_MILLIS, GestureDescription.getMaxGestureDuration())
        dispatch(service, GestureDescription.StrokeDescription(path, 0, duration))
    }

    override fun scroll(x: Float, y: Float, dx: Float, dy: Float) = onMain { service ->
        val pending = pendingScroll
        if (gestureRunning) {
            pendingScroll = if (pending == null) floatArrayOf(x, y, dx, dy) else floatArrayOf(x, y, pending[2] + dx, pending[3] + dy)
            return@onMain
        }

        swipe(service, x, y, dx, dy)
    }

    override fun globalAction(action: GlobalAction) = onMain { service ->
        service.performGlobalAction(
            when (action) {
                GlobalAction.BACK -> AccessibilityService.GLOBAL_ACTION_BACK
                GlobalAction.HOME -> AccessibilityService.GLOBAL_ACTION_HOME
                GlobalAction.RECENTS -> AccessibilityService.GLOBAL_ACTION_RECENTS
                GlobalAction.NOTIFICATIONS -> AccessibilityService.GLOBAL_ACTION_NOTIFICATIONS
                GlobalAction.SCREENSHOT -> AccessibilityService.GLOBAL_ACTION_TAKE_SCREENSHOT
            },
        )
    }

    override fun typeText(text: String) = onMain { service -> TextEditing.insert(service, text) }

    override fun editKey(key: EditKey) = onMain { service -> TextEditing.edit(service, key) }

    private fun onMain(action: (ControlService) -> Unit) {
        main.post {
            val service = ControlService.instance
            // While the customer decides something, the supporter must not be able to answer for them.
            if (active && service != null && !SessionController.customerDeciding()) {
                action(service)
            }
        }
    }

    private fun swipe(service: ControlService, x: Float, y: Float, dx: Float, dy: Float) {
        val (width, height) = screenSize()
        val fromX = x.coerceIn(0f, 1f)
        val fromY = y.coerceIn(0f, 1f)
        val toX = (fromX + dx).coerceIn(0f, 1f)
        val toY = (fromY + dy).coerceIn(0f, 1f)
        if (toX == fromX && toY == fromY) {
            return
        }

        val path = Path()
        path.moveTo(fromX * width, fromY * height)
        path.lineTo(toX * width, toY * height)
        dispatch(service, GestureDescription.StrokeDescription(path, 0, SCROLL_MILLIS))
    }

    private fun dispatch(service: ControlService, stroke: GestureDescription.StrokeDescription) {
        val gesture = GestureDescription.Builder().addStroke(stroke).build()
        gestureRunning = service.dispatchGesture(
            gesture,
            object : AccessibilityService.GestureResultCallback() {
                override fun onCompleted(gestureDescription: GestureDescription?) = next()

                override fun onCancelled(gestureDescription: GestureDescription?) = next()
            },
            main,
        )
    }

    private fun next() {
        gestureRunning = false
        val pending = pendingScroll ?: return
        pendingScroll = null
        val service = ControlService.instance ?: return
        if (active) {
            swipe(service, pending[0], pending[1], pending[2], pending[3])
        }
    }

    /** The real screen size in the current orientation (gestures use real pixels). */
    private fun screenSize(): Pair<Float, Float> {
        val mode = display.mode
        val turned = display.rotation == Surface.ROTATION_90 || display.rotation == Surface.ROTATION_270
        val width = if (turned) mode.physicalHeight else mode.physicalWidth
        val height = if (turned) mode.physicalWidth else mode.physicalHeight
        return width.toFloat() to height.toFloat()
    }

    private companion object {
        const val MIN_TAP_MILLIS = 50L
        const val SCROLL_MILLIS = 250L
    }
}

/** Typing into the focused text field through accessibility actions (there is no key injection for other apps). */
private object TextEditing {
    fun insert(service: AccessibilityService, text: String) = withFocused(service) { node ->
        val current = node.text?.toString().orEmpty()
        val (start, end) = selection(node, current)
        setText(node, current.substring(0, start) + text + current.substring(end), start + text.length)
    }

    fun edit(service: AccessibilityService, key: EditKey) = withFocused(service) { node ->
        val current = node.text?.toString().orEmpty()
        val (start, end) = selection(node, current)
        when (key) {
            EditKey.BACKSPACE -> when {
                start != end -> setText(node, current.removeRange(start, end), start)
                start > 0 -> {
                    val from = current.offsetByCodePoints(start, -1)
                    setText(node, current.removeRange(from, start), from)
                }
            }
            EditKey.DELETE -> when {
                start != end -> setText(node, current.removeRange(start, end), start)
                end < current.length -> setText(node, current.removeRange(start, current.offsetByCodePoints(end, 1)), start)
            }
            EditKey.ENTER -> if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                node.performAction(AccessibilityNodeInfo.AccessibilityAction.ACTION_IME_ENTER.id)
            }
            EditKey.LEFT -> select(node, if (start > 0) current.offsetByCodePoints(start, -1) else 0)
            EditKey.RIGHT -> select(node, if (end < current.length) current.offsetByCodePoints(end, 1) else end)
            EditKey.SELECT_ALL -> select(node, 0, current.length)
            EditKey.COPY -> node.performAction(AccessibilityNodeInfo.ACTION_COPY)
            EditKey.CUT -> node.performAction(AccessibilityNodeInfo.ACTION_CUT)
            EditKey.PASTE -> node.performAction(AccessibilityNodeInfo.ACTION_PASTE)
        }
    }

    /** Runs [action] on the focused editable field, if there is one, and returns the node afterwards. */
    private fun withFocused(service: AccessibilityService, action: (AccessibilityNodeInfo) -> Unit) {
        val node = service.findFocus(AccessibilityNodeInfo.FOCUS_INPUT) ?: return
        try {
            if (node.isEditable) {
                action(node)
            }
        } finally {
            if (Build.VERSION.SDK_INT < Build.VERSION_CODES.TIRAMISU) {
                @Suppress("DEPRECATION") // needed up to Android 12 (node pool); a deprecated no-op from Android 13 on
                node.recycle()
            }
        }
    }

    /** Cursor/selection, clamped to the text; without one, the end of the text (hint texts count as empty). */
    private fun selection(node: AccessibilityNodeInfo, text: String): Pair<Int, Int> {
        if (node.isShowingHintText) {
            return 0 to 0
        }

        val a = node.textSelectionStart
        val b = node.textSelectionEnd
        if (a < 0 || b < 0) {
            return text.length to text.length
        }

        return minOf(a, b).coerceIn(0, text.length) to maxOf(a, b).coerceIn(0, text.length)
    }

    private fun setText(node: AccessibilityNodeInfo, text: String, cursor: Int) {
        val arguments = Bundle().apply { putCharSequence(AccessibilityNodeInfo.ACTION_ARGUMENT_SET_TEXT_CHARSEQUENCE, text) }
        if (node.performAction(AccessibilityNodeInfo.ACTION_SET_TEXT, arguments)) {
            select(node, cursor)
        }
    }

    private fun select(node: AccessibilityNodeInfo, start: Int, end: Int = start) {
        val arguments = Bundle().apply {
            putInt(AccessibilityNodeInfo.ACTION_ARGUMENT_SELECTION_START_INT, start)
            putInt(AccessibilityNodeInfo.ACTION_ARGUMENT_SELECTION_END_INT, end)
        }
        node.performAction(AccessibilityNodeInfo.ACTION_SET_SELECTION, arguments)
    }
}
