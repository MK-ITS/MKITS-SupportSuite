// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

package tech.mkitsolutions.supportsuite.core.session

import java.security.SecureRandom

/**
 * Spreads retries ("equal jitter") like `RetryDelay` in the C# agent core: a wait of `d` becomes a random time between
 * `d/2` and `d`, so agents that lost the server together (a restart or update) do not all come back in the same second.
 * Never longer than the nominal wait.
 */
object RetryDelay {
    private val random = SecureRandom()

    fun jitter(nominalMillis: Long): Long {
        if (nominalMillis <= 0) {
            return 0
        }

        val half = nominalMillis / 2
        return nominalMillis - (random.nextLong() and Long.MAX_VALUE) % (half + 1)
    }
}
