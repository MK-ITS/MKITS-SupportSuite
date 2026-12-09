// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

package tech.mkitsolutions.supportsuite.core

import kotlinx.coroutines.runBlocking
import tech.mkitsolutions.supportsuite.core.input.EditKey
import tech.mkitsolutions.supportsuite.core.input.GlobalAction
import tech.mkitsolutions.supportsuite.core.input.InputInjector
import tech.mkitsolutions.supportsuite.core.input.TouchInputHandler
import tech.mkitsolutions.supportsuite.core.input.TouchPoint
import tech.mkitsolutions.supportsuite.core.session.SessionContext
import tech.mkitsolutions.supportsuite.protocol.v0.KeyEvent
import tech.mkitsolutions.supportsuite.protocol.v0.PointerEvent
import tech.mkitsolutions.supportsuite.protocol.v0.SessionPayload
import tech.mkitsolutions.supportsuite.protocol.v0.SpecialKey
import tech.mkitsolutions.supportsuite.protocol.v0.SpecialKeyKind
import kotlin.test.BeforeTest
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertTrue

class TouchInputHandlerTest {
    private val viewer = "viewer-1"
    private var now = 0L
    private lateinit var injector: RecordingInjector
    private lateinit var handler: TouchInputHandler

    // TestNG shares one instance between the tests: fresh state for each.
    @BeforeTest
    fun setUp() {
        now = 5_000L
        injector = RecordingInjector()
        handler = TouchInputHandler(injector) { now }
    }

    @Test
    fun leftClick_becomesATapWithItsRealDuration() = runBlocking {
        pointer(32768, 16384, buttons = 1)
        now += 80
        pointer(32768, 16384, buttons = 0)

        val stroke = injector.strokes.single()
        assertEquals(2, stroke.size)
        assertEquals(0.5f, stroke[0].x, 0.001f)
        assertEquals(0.25f, stroke[0].y, 0.001f)
        assertEquals(80L, stroke.last().timeMillis)
    }

    @Test
    fun drag_isOneStrokeHandedOverOnRelease() = runBlocking {
        pointer(0, 0, buttons = 1)
        now += 16
        pointer(6553, 0, buttons = 1)
        now += 16
        pointer(13107, 0, buttons = 1)
        assertTrue(injector.strokes.isEmpty()) // nothing touches the screen before the release

        now += 16
        pointer(13107, 0, buttons = 0)

        assertEquals(listOf(0L, 16L, 32L, 48L), injector.strokes.single().map { it.timeMillis })
        assertEquals(0.2f, injector.strokes.single().last().x, 0.001f)
    }

    @Test
    fun movesWithoutAButton_doNothing() = runBlocking {
        pointer(100, 100, buttons = 0)
        pointer(200, 200, buttons = 0)

        assertTrue(injector.strokes.isEmpty())
        assertTrue(injector.actions.isEmpty())
    }

    @Test
    fun supporterLeavingMidStroke_injectsNothing() = runBlocking {
        pointer(100, 100, buttons = 1)
        handler.onViewerGone(viewer)
        pointer(100, 100, buttons = 0)

        assertTrue(injector.strokes.isEmpty())
    }

    @Test
    fun overlongStroke_isCut_andTheRestIgnoredUntilRelease() = runBlocking {
        pointer(100, 100, buttons = 1)
        now += TouchInputHandler.MAX_STROKE_MILLIS
        pointer(200, 200, buttons = 1)
        now += 100
        pointer(300, 300, buttons = 1)
        pointer(300, 300, buttons = 0)

        assertEquals(1, injector.strokes.size)
        assertEquals(TouchInputHandler.MAX_STROKE_MILLIS, injector.strokes.single().last().timeMillis)

        pointer(300, 300, buttons = 1) // a new press works again
        pointer(300, 300, buttons = 0)
        assertEquals(2, injector.strokes.size)
    }

    @Test
    fun rightAndBackButton_areBack_middleIsHome_onlyWhenPressed() = runBlocking {
        pointer(0, 0, buttons = 2)
        pointer(10, 10, buttons = 2) // still held: no second action
        pointer(10, 10, buttons = 0)
        pointer(10, 10, buttons = 8)
        pointer(10, 10, buttons = 4)

        assertEquals(listOf<Any>(GlobalAction.BACK, GlobalAction.BACK, GlobalAction.HOME), injector.actions)
    }

    @Test
    fun wheel_swipesTheContent() = runBlocking {
        handler.handle(Context, viewer, SessionPayload.newBuilder().setPointerEvent(PointerEvent.newBuilder().setX(32768).setY(32768).setWheelY(2).setWheelX(-30)).build())

        val (x, y, dx, dy) = injector.scrolls.single()
        assertEquals(0.5f, x, 0.001f)
        assertEquals(0.5f, y, 0.001f)
        assertEquals(0.5f, dx, 0.001f) // wheel left, clamped to 5 notches: the finger moves right
        assertEquals(0.2f, dy, 0.001f) // wheel up: the finger moves down
    }

    @Test
    fun printableKeys_areTyped_editingKeysEdit_releasesAreIgnored() = runBlocking {
        key("KeyA", "a")
        key("KeyA", "a", down = false)
        key("Digit2", "\"", modifiers = 1) // shift is part of the character
        key("Space", " ")
        key("Backspace", "Backspace")
        key("Enter", "Enter")
        key("ArrowLeft", "ArrowLeft")
        key("KeyE", "€", modifiers = 2 or 4) // AltGr arrives as Ctrl+Alt: a character, not a shortcut
        key("Escape", "Escape")

        assertEquals(listOf("a", "\"", " ", "€"), injector.texts)
        assertEquals(listOf<Any>(EditKey.BACKSPACE, EditKey.ENTER, EditKey.LEFT, GlobalAction.BACK), injector.actions)
    }

    @Test
    fun ctrlShortcuts_becomeClipboardEditing() = runBlocking {
        key("KeyC", "c", modifiers = 2)
        key("KeyV", "v", modifiers = 2)
        key("KeyA", "a", modifiers = 8)
        key("KeyZ", "z", modifiers = 2) // no counterpart

        assertEquals(listOf<Any>(EditKey.COPY, EditKey.PASTE, EditKey.SELECT_ALL), injector.actions)
        assertTrue(injector.texts.isEmpty())
    }

    @Test
    fun specialKeys_mapToPhoneActions() = runBlocking {
        for (kind in listOf(SpecialKeyKind.SPECIAL_KEY_KIND_WIN, SpecialKeyKind.SPECIAL_KEY_KIND_ALT_TAB, SpecialKeyKind.SPECIAL_KEY_KIND_PRINT_SCREEN, SpecialKeyKind.SPECIAL_KEY_KIND_CTRL_ALT_DEL)) {
            handler.handle(Context, viewer, SessionPayload.newBuilder().setSpecialKey(SpecialKey.newBuilder().setKind(kind)).build())
        }

        assertEquals(listOf<Any>(GlobalAction.HOME, GlobalAction.RECENTS, GlobalAction.SCREENSHOT), injector.actions)
    }

    private suspend fun pointer(x: Int, y: Int, buttons: Int) =
        handler.handle(Context, viewer, SessionPayload.newBuilder().setPointerEvent(PointerEvent.newBuilder().setX(x).setY(y).setButtons(buttons)).build())

    private suspend fun key(code: String, key: String, down: Boolean = true, modifiers: Int = 0) =
        handler.handle(Context, viewer, SessionPayload.newBuilder().setKeyEvent(KeyEvent.newBuilder().setCode(code).setKey(key).setDown(down).setModifiers(modifiers)).build())

    private object Context : SessionContext {
        override suspend fun send(viewerId: String?, payload: SessionPayload) = Unit
    }

    private class RecordingInjector : InputInjector {
        val strokes = mutableListOf<List<TouchPoint>>()
        val scrolls = mutableListOf<List<Float>>()
        val actions = mutableListOf<Any>()
        val texts = mutableListOf<String>()

        override fun stroke(points: List<TouchPoint>) {
            strokes += points.toList()
        }

        override fun scroll(x: Float, y: Float, dx: Float, dy: Float) {
            scrolls += listOf(x, y, dx, dy)
        }

        override fun globalAction(action: GlobalAction) {
            actions += action
        }

        override fun typeText(text: String) {
            texts += text
        }

        override fun editKey(key: EditKey) {
            actions += key
        }
    }
}
