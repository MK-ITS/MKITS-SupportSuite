// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

package tech.mkitsolutions.supportsuite.core.input

import tech.mkitsolutions.supportsuite.core.session.ChannelHandler
import tech.mkitsolutions.supportsuite.core.session.SessionContext
import tech.mkitsolutions.supportsuite.core.time.SteadyClock
import tech.mkitsolutions.supportsuite.protocol.v0.KeyEvent
import tech.mkitsolutions.supportsuite.protocol.v0.PointerEvent
import tech.mkitsolutions.supportsuite.protocol.v0.SessionPayload
import tech.mkitsolutions.supportsuite.protocol.v0.SpecialKeyKind
import java.util.concurrent.ConcurrentHashMap

/**
 * Turns the viewers' mouse and keyboard into touch input (`InputHandler` in the C# agent core does the same for a
 * desktop). A phone has no mouse cursor, so the left button is a finger: everything between pressing and releasing it
 * becomes one stroke, handed to the [injector] on release (taps, long presses and swipes keep their real timing; a
 * swipe shows up once the button is released). Because nothing touches the screen before the release, a supporter who
 * leaves mid-stroke leaves nothing pressed. Right/back button = Back, middle = Home, wheel = swipe; typed characters go
 * into the focused text field. The session already checked the *control* permission.
 */
class TouchInputHandler(
    private val injector: InputInjector,
    private val clock: () -> Long = SteadyClock::millis,
) : ChannelHandler {
    private val strokes = ConcurrentHashMap<String, StrokeState>()

    override suspend fun handle(context: SessionContext, viewerId: String, payload: SessionPayload) {
        when (payload.bodyCase) {
            SessionPayload.BodyCase.POINTER_EVENT -> pointer(viewerId, payload.pointerEvent)
            SessionPayload.BodyCase.KEY_EVENT -> key(payload.keyEvent)
            SessionPayload.BodyCase.SPECIAL_KEY -> when (payload.specialKey.kind) {
                SpecialKeyKind.SPECIAL_KEY_KIND_WIN -> injector.globalAction(GlobalAction.HOME)
                SpecialKeyKind.SPECIAL_KEY_KIND_ALT_TAB -> injector.globalAction(GlobalAction.RECENTS)
                SpecialKeyKind.SPECIAL_KEY_KIND_PRINT_SCREEN -> injector.globalAction(GlobalAction.SCREENSHOT)
                else -> Unit // Ctrl+Alt+Del has no counterpart on a phone
            }
            else -> Unit
        }
    }

    override fun onViewerGone(viewerId: String) {
        strokes.remove(viewerId) // the stroke was never injected: nothing stays pressed
    }

    private fun pointer(viewerId: String, event: PointerEvent) {
        val x = fraction(event.x)
        val y = fraction(event.y)
        val state = strokes.getOrPut(viewerId) { StrokeState() }
        val now = clock()
        val pressed = event.buttons
        val newlyPressed = pressed and state.buttons.inv()
        state.buttons = pressed

        if (event.wheelX != 0 || event.wheelY != 0) {
            // Wheel up (positive) shows what is above: the finger moves down. Wheel right: the finger moves left.
            val notchesX = event.wheelX.coerceIn(-MAX_NOTCHES, MAX_NOTCHES)
            val notchesY = event.wheelY.coerceIn(-MAX_NOTCHES, MAX_NOTCHES)
            injector.scroll(x, y, -notchesX * SCROLL_PER_NOTCH, notchesY * SCROLL_PER_NOTCH)
        }

        if (newlyPressed and (BUTTON_RIGHT or BUTTON_BACK) != 0) {
            injector.globalAction(GlobalAction.BACK)
        }

        if (newlyPressed and BUTTON_MIDDLE != 0) {
            injector.globalAction(GlobalAction.HOME)
        }

        val points = state.points
        if (pressed and BUTTON_LEFT != 0) {
            if (state.ignoreUntilRelease) {
                return
            }

            if (points == null) {
                state.points = mutableListOf(TouchPoint(x, y, 0))
                state.start = now
                return
            }

            val elapsed = now - state.start
            if (elapsed >= MAX_STROKE_MILLIS) {
                points += TouchPoint(x, y, elapsed)
                finish(state) // a finger cannot rest forever; the rest of the drag is ignored until released
                state.ignoreUntilRelease = true
            } else if (points.last().let { it.x != x || it.y != y }) {
                if (points.size >= MAX_POINTS) {
                    points.removeAt(points.size - 1) // keep the start and the newest position
                }

                points += TouchPoint(x, y, elapsed)
            }
        } else {
            if (points != null) {
                points += TouchPoint(x, y, maxOf(now - state.start, points.last().timeMillis))
                finish(state)
            }

            state.ignoreUntilRelease = false
        }
    }

    private fun finish(state: StrokeState) {
        val points = state.points ?: return
        state.points = null
        injector.stroke(points)
    }

    private fun key(event: KeyEvent) {
        if (!event.down) {
            return
        }

        val modifiers = event.modifiers
        // AltGr arrives as Ctrl+Alt (Windows browsers): then the key is a character, not a shortcut.
        val altGr = modifiers and (MODIFIER_CTRL or MODIFIER_ALT) == MODIFIER_CTRL or MODIFIER_ALT
        if (!altGr && modifiers and (MODIFIER_CTRL or MODIFIER_META) != 0) {
            when (event.code) {
                "KeyA" -> injector.editKey(EditKey.SELECT_ALL)
                "KeyC" -> injector.editKey(EditKey.COPY)
                "KeyX" -> injector.editKey(EditKey.CUT)
                "KeyV" -> injector.editKey(EditKey.PASTE)
            }

            return
        }

        when (event.code) {
            "Backspace" -> injector.editKey(EditKey.BACKSPACE)
            "Delete" -> injector.editKey(EditKey.DELETE)
            "Enter", "NumpadEnter" -> injector.editKey(EditKey.ENTER)
            "ArrowLeft" -> injector.editKey(EditKey.LEFT)
            "ArrowRight" -> injector.editKey(EditKey.RIGHT)
            "Escape", "BrowserBack" -> injector.globalAction(GlobalAction.BACK)
            "BrowserHome" -> injector.globalAction(GlobalAction.HOME)
            else -> if ((altGr || modifiers and MODIFIER_ALT == 0) && isText(event.key)) {
                injector.typeText(event.key)
            }
        }
    }

    private class StrokeState {
        var buttons = 0
        var points: MutableList<TouchPoint>? = null
        var start = 0L
        var ignoreUntilRelease = false
    }

    companion object {
        const val BUTTON_LEFT = 1
        const val BUTTON_RIGHT = 2
        const val BUTTON_MIDDLE = 4
        const val BUTTON_BACK = 8
        const val MODIFIER_CTRL = 2
        const val MODIFIER_ALT = 4
        const val MODIFIER_META = 8

        /** Longer strokes are cut (Android limits gesture length; a stuck button must not hold the screen). */
        const val MAX_STROKE_MILLIS = 10_000L
        const val MAX_POINTS = 500
        const val SCROLL_PER_NOTCH = 0.1f
        private const val MAX_NOTCHES = 5
        private const val NORMALIZED_MAX = 65535f

        private fun fraction(value: Int): Float = (value.toLong() and 0xFFFF_FFFFL).coerceAtMost(65535L) / NORMALIZED_MAX

        /** One printable character (a surrogate pair counts as one), as `KeyboardEvent.key` reports it. */
        private fun isText(key: String): Boolean =
            key.isNotEmpty() && key.codePointCount(0, key.length) == 1 && !Character.isISOControl(key.codePointAt(0))
    }
}
