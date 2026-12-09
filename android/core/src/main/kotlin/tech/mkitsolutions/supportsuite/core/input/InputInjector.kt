// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

package tech.mkitsolutions.supportsuite.core.input

/** System actions a phone has instead of keys. */
enum class GlobalAction { BACK, HOME, RECENTS, NOTIFICATIONS, SCREENSHOT }

/** Editing commands for the focused text field. */
enum class EditKey { BACKSPACE, DELETE, ENTER, LEFT, RIGHT, SELECT_ALL, COPY, CUT, PASTE }

/** A point of a touch stroke: position as a fraction of the screen (0–1), time since the stroke began. */
data class TouchPoint(val x: Float, val y: Float, val timeMillis: Long)

/** Platform input (on Android: an AccessibilityService). Does nothing while the customer has not enabled it. */
interface InputInjector {
    /** One finger: down at the first point, along the others, up at the last (a tap if they are all the same). */
    fun stroke(points: List<TouchPoint>)

    /** Swipes from ([x], [y]) by ([dx], [dy]) (fractions of the screen) to scroll what is under the pointer. */
    fun scroll(x: Float, y: Float, dx: Float, dy: Float)

    fun globalAction(action: GlobalAction)

    /** Inserts [text] at the cursor of the focused text field. */
    fun typeText(text: String)

    fun editKey(key: EditKey)
}
