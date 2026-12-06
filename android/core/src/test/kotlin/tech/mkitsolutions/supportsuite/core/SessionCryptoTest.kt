// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

package tech.mkitsolutions.supportsuite.core

import tech.mkitsolutions.supportsuite.core.crypto.E2EKeyPair
import tech.mkitsolutions.supportsuite.core.crypto.E2ERole
import tech.mkitsolutions.supportsuite.core.crypto.SessionCrypto
import tech.mkitsolutions.supportsuite.core.crypto.SessionCryptoException
import java.io.File
import java.security.KeyPairGenerator
import java.security.spec.ECGenParameterSpec
import kotlin.test.Test
import kotlin.test.assertContentEquals
import kotlin.test.assertEquals
import kotlin.test.assertFailsWith
import kotlin.test.assertNull

class SessionCryptoTest {
    /** The shared vector in proto/testvectors – C# and TypeScript reproduce the same values. */
    private val vector: Map<String, String> by lazy {
        val directory = System.getProperty("mkits.testVectors") ?: "../../proto/testvectors"
        val json = File(directory, "e2e-v0.json").readText()
        Regex("\"(\\w+)\"\\s*:\\s*(?:\"([^\"]*)\"|(\\d+))").findAll(json).associate { match ->
            match.groupValues[1] to match.groupValues[2].ifEmpty { match.groupValues[3] }
        }
    }

    private fun hex(name: String): ByteArray = vector.getValue(name).chunked(2).map { it.toInt(16).toByte() }.toByteArray()

    @Test
    fun establish_reproducesTheSharedTestVector() {
        val sessionId = vector.getValue("sessionId")
        val channel = vector.getValue("channel").toInt()
        val agentPublic = hex("agentPublicKeySpki")
        val viewerPublic = hex("viewerPublicKeySpki")
        val agent = E2EKeyPair.fromEncoded(hex("agentPrivateKeyPkcs8"), agentPublic)
        val viewer = E2EKeyPair.fromEncoded(hex("viewerPrivateKeyPkcs8"), viewerPublic)

        val agentCipher = SessionCrypto.establish(E2ERole.AGENT, agent, sessionId, agentPublic, viewerPublic)
        val viewerCipher = SessionCrypto.establish(E2ERole.VIEWER, viewer, sessionId, agentPublic, viewerPublic)

        val (sequence, toViewer) = agentCipher.encrypt(channel, hex("plaintext"))
        assertEquals(vector.getValue("sequence").toLong(), sequence)
        assertContentEquals(hex("ciphertextAgentToViewer"), toViewer)
        assertContentEquals(hex("ciphertextViewerToAgent"), viewerCipher.encrypt(channel, hex("plaintext")).second)
        assertContentEquals(hex("plaintext"), viewerCipher.decrypt(channel, sequence, toViewer))
        assertEquals(vector.getValue("securityCode"), SessionCrypto.computeSecurityCode(sessionId, agentPublic, viewerPublic))
    }

    @Test
    fun decrypt_rejectsReplayTamperingAndWrongChannel() {
        val agent = E2EKeyPair()
        val viewer = E2EKeyPair()
        val sending = SessionCrypto.establish(E2ERole.AGENT, agent, "s", agent.publicKey, viewer.publicKey)
        val receiving = SessionCrypto.establish(E2ERole.VIEWER, viewer, "s", agent.publicKey, viewer.publicKey)
        val (first, firstCiphertext) = sending.encrypt(6, "one".toByteArray())
        val (second, secondCiphertext) = sending.encrypt(6, "two".toByteArray())

        assertNull(receiving.decrypt(1, second, secondCiphertext)) // other channel: other nonce
        val tampered = secondCiphertext.copyOf().also { it[0] = (it[0].toInt() xor 1).toByte() }
        assertNull(receiving.decrypt(6, second, tampered))
        assertContentEquals("two".toByteArray(), receiving.decrypt(6, second, secondCiphertext))
        assertNull(receiving.decrypt(6, first, firstCiphertext)) // older than the last accepted one
        assertNull(receiving.decrypt(6, second, secondCiphertext)) // replayed
        assertNull(receiving.decrypt(6, 0, ByteArray(3)))
    }

    @Test
    fun closedCipher_neitherEncryptsNorDecrypts() {
        val agent = E2EKeyPair()
        val viewer = E2EKeyPair()
        val cipher = SessionCrypto.establish(E2ERole.AGENT, agent, "s", agent.publicKey, viewer.publicKey)
        val (sequence, ciphertext) = cipher.encrypt(6, "x".toByteArray())

        cipher.close()

        assertFailsWith<SessionCryptoException> { cipher.encrypt(6, "y".toByteArray()) }
        assertNull(cipher.decrypt(6, sequence + 1, ciphertext))
    }

    @Test
    fun establish_refusesKeysThatAreNotP256() {
        val own = E2EKeyPair()
        val p384 = KeyPairGenerator.getInstance("EC").apply { initialize(ECGenParameterSpec("secp384r1")) }.generateKeyPair().public.encoded

        assertFailsWith<SessionCryptoException> { SessionCrypto.establish(E2ERole.AGENT, own, "s", own.publicKey, p384) }
        assertFailsWith<SessionCryptoException> { SessionCrypto.establish(E2ERole.AGENT, own, "s", own.publicKey, byteArrayOf(1, 2, 3)) }
    }

    @Test
    fun concat_isLengthPrefixed() {
        assertContentEquals(byteArrayOf(0, 0, 0, 1, 7, 0, 0, 0, 0, 0, 0, 0, 2, 8, 9), SessionCrypto.concat(byteArrayOf(7), byteArrayOf(), byteArrayOf(8, 9)))
    }
}
