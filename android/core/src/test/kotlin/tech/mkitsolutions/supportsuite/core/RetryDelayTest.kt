// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

package tech.mkitsolutions.supportsuite.core

import tech.mkitsolutions.supportsuite.core.session.RetryDelay
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertTrue

class RetryDelayTest {
    @Test
    fun jitter_staysWithinTheSecondHalf_andSpreads() {
        val samples = List(500) { RetryDelay.jitter(8_000) }

        assertTrue(samples.all { it in 4_000..8_000 })
        assertTrue(samples.distinct().size > 100)
        assertTrue(samples.any { it < 4_800 } && samples.any { it > 7_200 })
    }

    @Test
    fun jitter_ofNothing_isNothing() {
        assertEquals(0, RetryDelay.jitter(0))
        assertEquals(0, RetryDelay.jitter(-5))
        assertTrue(RetryDelay.jitter(Long.MAX_VALUE) >= Long.MAX_VALUE / 2)
    }
}
