// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

package tech.mkitsolutions.supportsuite.core.crypto

import java.io.Closeable
import java.nio.ByteBuffer
import java.security.AlgorithmParameters
import java.security.GeneralSecurityException
import java.security.KeyFactory
import java.security.KeyPair
import java.security.KeyPairGenerator
import java.security.MessageDigest
import java.security.interfaces.ECPublicKey
import java.security.spec.ECGenParameterSpec
import java.security.spec.ECParameterSpec
import java.security.spec.PKCS8EncodedKeySpec
import java.security.spec.X509EncodedKeySpec
import javax.crypto.AEADBadTagException
import javax.crypto.Cipher
import javax.crypto.KeyAgreement
import javax.crypto.Mac
import javax.crypto.spec.GCMParameterSpec
import javax.crypto.spec.SecretKeySpec

/** Which end of the session plane this process is (decides send and receive keys). */
enum class E2ERole { AGENT, VIEWER }

/** The peer's key or a ciphertext was unusable. */
class SessionCryptoException(message: String, cause: Throwable? = null) : GeneralSecurityException(message, cause)

/**
 * An ephemeral ECDH P-256 key pair for one key exchange (docs/protocol.md §6). The private key never leaves this
 * process; drop the pair after [SessionCrypto.establish].
 */
class E2EKeyPair internal constructor(private val keyPair: KeyPair) {
    constructor() : this(KeyPairGenerator.getInstance("EC").apply { initialize(ECGenParameterSpec("secp256r1")) }.generateKeyPair())

    /** SubjectPublicKeyInfo (DER) – the value sent in `KeyExchange.ephemeral_public_key`. */
    val publicKey: ByteArray get() = keyPair.public.encoded

    /** The raw ECDH x-coordinate (32 bytes) – identical to .NET `DeriveRawSecretAgreement` and WebCrypto `deriveBits`. */
    internal fun deriveSharedSecret(peerPublicKey: ByteArray): ByteArray {
        val peer = SessionCrypto.parseP256PublicKey(peerPublicKey)
        val agreement = KeyAgreement.getInstance("ECDH")
        agreement.init(keyPair.private)
        agreement.doPhase(peer, true)
        return agreement.generateSecret()
    }

    companion object {
        /** Test vectors only: a key pair from fixed PKCS#8 and SPKI encodings. */
        internal fun fromEncoded(privatePkcs8: ByteArray, publicSpki: ByteArray): E2EKeyPair {
            val factory = KeyFactory.getInstance("EC")
            return E2EKeyPair(KeyPair(factory.generatePublic(X509EncodedKeySpec(publicSpki)), factory.generatePrivate(PKCS8EncodedKeySpec(privatePkcs8))))
        }
    }
}

/**
 * Key agreement, payload encryption and the security code of the session plane (docs/protocol.md §6) – the same
 * construction as `Common/Crypto/SessionCrypto.cs` and the browser's WebCrypto code, checked against the shared test
 * vector `proto/testvectors/e2e-v0.json`.
 */
object SessionCrypto {
    internal const val KEY_SIZE = 32
    internal const val TAG_BITS = 128
    internal const val NONCE_SIZE = 12

    private val kdfLabel = "mkits/v0/e2e".toByteArray(Charsets.US_ASCII)
    private val sasLabel = "mkits/v0/sas".toByteArray(Charsets.US_ASCII)

    private val p256: ECParameterSpec by lazy {
        AlgorithmParameters.getInstance("EC").apply { init(ECGenParameterSpec("secp256r1")) }.getParameterSpec(ECParameterSpec::class.java)
    }

    /**
     * Derives the two direction keys and returns a ready [SessionCipher]. [agentPublicKey] and [viewerPublicKey] are
     * the SPKI values as exchanged. Throws [SessionCryptoException] for a peer key that is not a P-256 key.
     */
    fun establish(role: E2ERole, own: E2EKeyPair, sessionId: String, agentPublicKey: ByteArray, viewerPublicKey: ByteArray): SessionCipher {
        require(sessionId.isNotEmpty()) { "sessionId is empty" }
        val shared = own.deriveSharedSecret(if (role == E2ERole.AGENT) viewerPublicKey else agentPublicKey)
        try {
            val keys = Hkdf.sha256(shared, salt = sessionId.toByteArray(Charsets.UTF_8), info = concat(kdfLabel, agentPublicKey, viewerPublicKey), length = 2 * KEY_SIZE)
            val agentToViewer = keys.copyOfRange(0, KEY_SIZE)
            val viewerToAgent = keys.copyOfRange(KEY_SIZE, 2 * KEY_SIZE)
            keys.fill(0)
            return if (role == E2ERole.AGENT) {
                SessionCipher(sessionId, sendKey = agentToViewer, receiveKey = viewerToAgent)
            } else {
                SessionCipher(sessionId, sendKey = viewerToAgent, receiveKey = agentToViewer)
            }
        } finally {
            shared.fill(0)
        }
    }

    /** The 6-digit code both sides display, e.g. `042 917`; equal codes rule out a man in the middle. */
    fun computeSecurityCode(sessionId: String, agentPublicKey: ByteArray, viewerPublicKey: ByteArray): String {
        val digest = MessageDigest.getInstance("SHA-256").digest(concat(sasLabel, sessionId.toByteArray(Charsets.UTF_8), agentPublicKey, viewerPublicKey))
        val value = (ByteBuffer.wrap(digest, 0, 4).int.toLong() and 0xFFFF_FFFFL) % 1_000_000L
        val digits = value.toString().padStart(6, '0')
        return "${digits.substring(0, 3)} ${digits.substring(3)}"
    }

    /** Length-prefixed concatenation (4-byte big-endian length before each part) – unambiguous. */
    internal fun concat(vararg parts: ByteArray): ByteArray {
        val buffer = ByteBuffer.allocate(parts.sumOf { 4 + it.size })
        for (part in parts) {
            buffer.putInt(part.size).put(part)
        }

        return buffer.array()
    }

    /** A P-256 SubjectPublicKeyInfo; anything else (other curves, garbage) is refused. */
    internal fun parseP256PublicKey(spki: ByteArray): ECPublicKey {
        val key = try {
            KeyFactory.getInstance("EC").generatePublic(X509EncodedKeySpec(spki)) as? ECPublicKey
        } catch (e: GeneralSecurityException) {
            throw SessionCryptoException("Peer key is not an EC SubjectPublicKeyInfo.", e)
        } catch (e: IllegalArgumentException) {
            throw SessionCryptoException("Peer key is not an EC SubjectPublicKeyInfo.", e)
        }

        val params = key?.params ?: throw SessionCryptoException("Peer key is not an EC key.")
        if (params.order != p256.order || params.curve != p256.curve || params.generator != p256.generator) {
            throw SessionCryptoException("Peer key is not a P-256 key.")
        }

        return key
    }
}

/** HKDF-SHA256 (RFC 5869). */
internal object Hkdf {
    fun sha256(ikm: ByteArray, salt: ByteArray, info: ByteArray, length: Int): ByteArray {
        val extract = Mac.getInstance("HmacSHA256")
        extract.init(SecretKeySpec(if (salt.isEmpty()) ByteArray(32) else salt, "HmacSHA256"))
        val prk = extract.doFinal(ikm)
        try {
            val expand = Mac.getInstance("HmacSHA256")
            expand.init(SecretKeySpec(prk, "HmacSHA256"))
            val output = ByteArray(length)
            var previous = ByteArray(0)
            var offset = 0
            var counter = 1
            while (offset < length) {
                expand.update(previous)
                expand.update(info)
                expand.update(counter.toByte())
                previous = expand.doFinal()
                val count = minOf(previous.size, length - offset)
                previous.copyInto(output, offset, 0, count)
                offset += count
                counter++
            }

            return output
        } finally {
            prk.fill(0)
        }
    }
}

/**
 * Encrypts outgoing and decrypts incoming `SessionData` payloads with AES-256-GCM. Nonce = channel (32 bit) ‖
 * sequence (64 bit); associated data = session id ‖ channel ‖ sequence. Sequence numbers are per direction and channel
 * and must strictly increase (replay protection). Synchronized, so [close] never wipes the keys in the middle of an
 * operation; once closed, [encrypt] throws and [decrypt] returns `null`.
 */
class SessionCipher internal constructor(sessionId: String, sendKey: ByteArray, receiveKey: ByteArray) : Closeable {
    private val sessionIdBytes = sessionId.toByteArray(Charsets.UTF_8)
    // Own copies; the caller's arrays are wiped below (distinct names avoid any doubt which array is meant).
    private val sendKeyBytes = sendKey.copyOf()
    private val receiveKeyBytes = receiveKey.copyOf()
    private val lastSent = HashMap<Int, Long>()
    private val lastReceived = HashMap<Int, Long>()
    private var closed = false

    init {
        sendKey.fill(0)
        receiveKey.fill(0)
    }

    /** Encrypts [plaintext] for [channel]; returns the sequence number and ciphertext ‖ tag. */
    @Synchronized
    fun encrypt(channel: Int, plaintext: ByteArray): Pair<Long, ByteArray> {
        if (closed) {
            throw SessionCryptoException("The keys of this cipher are gone.")
        }

        val last = lastSent[channel] ?: 0L
        if (last == -1L) { // all 64 bits used (unsigned maximum)
            throw SessionCryptoException("Sequence space exhausted; a new key exchange is required.")
        }

        val sequence = last + 1
        lastSent[channel] = sequence
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.ENCRYPT_MODE, SecretKeySpec(sendKeyBytes, "AES"), GCMParameterSpec(SessionCrypto.TAG_BITS, nonce(channel, sequence)))
        cipher.updateAAD(associatedData(channel, sequence))
        return sequence to cipher.doFinal(plaintext)
    }

    /**
     * Decrypts a payload. Returns `null` if authentication fails or the sequence number is not greater than the last
     * accepted one on this channel (replayed, reordered or forged). Never throws for hostile input.
     */
    @Synchronized
    fun decrypt(channel: Int, sequence: Long, ciphertext: ByteArray): ByteArray? {
        if (closed || ciphertext.size < SessionCrypto.TAG_BITS / 8 || sequence == 0L) {
            return null
        }

        val last = lastReceived[channel]
        if (last != null && java.lang.Long.compareUnsigned(sequence, last) <= 0) {
            return null
        }

        val plaintext = try {
            val cipher = Cipher.getInstance("AES/GCM/NoPadding")
            cipher.init(Cipher.DECRYPT_MODE, SecretKeySpec(receiveKeyBytes, "AES"), GCMParameterSpec(SessionCrypto.TAG_BITS, nonce(channel, sequence)))
            cipher.updateAAD(associatedData(channel, sequence))
            cipher.doFinal(ciphertext)
        } catch (e: AEADBadTagException) {
            return null
        }

        lastReceived[channel] = sequence
        return plaintext
    }

    @Synchronized
    override fun close() {
        closed = true
        sendKeyBytes.fill(0)
        receiveKeyBytes.fill(0)
    }

    private fun nonce(channel: Int, sequence: Long): ByteArray =
        ByteBuffer.allocate(SessionCrypto.NONCE_SIZE).putInt(channel).putLong(sequence).array()

    private fun associatedData(channel: Int, sequence: Long): ByteArray =
        ByteBuffer.allocate(sessionIdBytes.size + 12).put(sessionIdBytes).putInt(channel).putLong(sequence).array()
}
