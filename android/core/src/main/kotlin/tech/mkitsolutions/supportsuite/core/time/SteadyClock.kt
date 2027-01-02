// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

package tech.mkitsolutions.supportsuite.core.time

/**
 * The clock for "how long ago" within this process: the phone's own clock may be corrected at any moment. Counts from the
 * first use, because [System.nanoTime] has any origin and may even be negative.
 */
object SteadyClock {
    private val origin = System.nanoTime()

    fun millis(): Long = (System.nanoTime() - origin) / 1_000_000
}
