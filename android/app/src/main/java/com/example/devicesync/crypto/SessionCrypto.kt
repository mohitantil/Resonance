package com.example.devicesync.crypto



import java.util.Base64

import android.util.Log

import java.io.DataInputStream

import java.io.DataOutputStream

import java.io.EOFException

import java.io.InputStream

import java.io.OutputStream

import java.security.KeyFactory

import java.security.KeyPairGenerator

import java.security.MessageDigest

import java.security.SecureRandom

import java.security.interfaces.ECPublicKey

import java.security.spec.ECGenParameterSpec

import java.security.spec.X509EncodedKeySpec

import javax.crypto.Cipher

import javax.crypto.KeyAgreement

import javax.crypto.SecretKey

import javax.crypto.spec.GCMParameterSpec

import javax.crypto.spec.SecretKeySpec



class SessionCrypto {



    companion object {

        private const val TAG = "SessionCrypto"
        private const val ECDSA_ALGORITHM = "SHA256withECDSA"

        /**
         * Generates a persistent NIST P-256 ECDSA identity keypair.
         * Returns Pair(spkiPublicBase64, pkcs8PrivateBase64).
         */
        fun generateIdentityKeyPair(): Pair<String, String> {
            val kpg = KeyPairGenerator.getInstance(EC_ALGORITHM)
            kpg.initialize(ECGenParameterSpec(EC_CURVE))
            val kp = kpg.generateKeyPair()
            val pubB64 = Base64.getEncoder().encodeToString(kp.public.encoded)
            val privB64 = Base64.getEncoder().encodeToString(kp.private.encoded)
            return pubB64 to privB64
        }

        /**
         * Signs UTF-8 transcript bytes using PKCS#8 P-256 ECDSA private key and emits RFC 3279 ASN.1 DER Base64.
         */
        fun signTranscript(privateKeyB64: String, transcript: String): String {
            val privBytes = Base64.getDecoder().decode(privateKeyB64.trim())
            val kf = KeyFactory.getInstance(EC_ALGORITHM)
            val privKey = kf.generatePrivate(java.security.spec.PKCS8EncodedKeySpec(privBytes))
            val sig = java.security.Signature.getInstance(ECDSA_ALGORITHM)
            sig.initSign(privKey)
            sig.update(transcript.toByteArray(Charsets.UTF_8))
            return Base64.getEncoder().encodeToString(sig.sign())
        }

        /**
         * Verifies an RFC 3279 ASN.1 DER ECDSA signature against a Base64 X.509 SPKI P-256 public key.
         * Fails closed (returns false) on invalid Base64, wrong curve, or signature mismatch.
         */
        fun verifyTranscript(spkiPubB64: String, transcript: String, sigB64: String): Boolean {
            if (spkiPubB64.isBlank() || sigB64.isBlank()) return false
            return try {
                val pubBytes = Base64.getDecoder().decode(spkiPubB64.trim())
                val sigBytes = Base64.getDecoder().decode(sigB64.trim())
                val kf = KeyFactory.getInstance(EC_ALGORITHM)
                val pubKey = kf.generatePublic(X509EncodedKeySpec(pubBytes))
                val ecKey = pubKey as? ECPublicKey ?: return false
                val primeHex = (ecKey.params.curve.field as? java.security.spec.ECFieldFp)?.p?.toString(16)
                if (ecKey.params.curve.field.fieldSize != 256 ||
                    primeHex != "ffffffff00000001000000000000000000000000ffffffffffffffffffffffff"
                ) {
                    return false
                }
                val verifier = java.security.Signature.getInstance(ECDSA_ALGORITHM)
                verifier.initVerify(ecKey)
                verifier.update(transcript.toByteArray(Charsets.UTF_8))
                verifier.verify(sigBytes)
            } catch (_: Exception) {
                false
            }
        }

        /**
         * Computes the human-verifiable 12-char uppercase SHA-256 fingerprint ("XXXX-XXXX-XXXX")
         * over the raw decoded X.509 SPKI DER bytes.
         */
        fun computeIdentityFingerprint(spkiPubB64: String): String {
            if (spkiPubB64.isBlank()) return "0000-0000-0000"
            return try {
                val pubBytes = Base64.getDecoder().decode(spkiPubB64.trim())
                val digest = MessageDigest.getInstance("SHA-256").digest(pubBytes)
                val hex = digest.take(6).joinToString("") { "%02X".format(it) }
                "${hex.substring(0, 4)}-${hex.substring(4, 8)}-${hex.substring(8, 12)}"
            } catch (_: Exception) {
                "0000-0000-0000"
            }
        }

        /**
         * Canonical transcript string bound into key_exchange identity signatures.
         */
        fun buildKeyExchangeTranscript(
            deviceId: String,
            platform: String,
            identityPubKey: String,
            ephPubKey: String,
            networkMode: String? = null
        ): String {
            val base = "devicesync-kx:v1:$deviceId:$platform:$identityPubKey:$ephPubKey"
            return if (networkMode.isNullOrBlank()) base else "$base:$networkMode"
        }

        /**
         * Computes lowercase hex SHA-256 digest of a UTF-8 string.
         */
        fun sha256Hex(input: String): String {
            val bytes = MessageDigest.getInstance("SHA-256")
                .digest(input.toByteArray(Charsets.UTF_8))
            return bytes.joinToString("") { "%02x".format(it) }
        }

        private const val EC_ALGORITHM = "EC"

        private const val EC_CURVE = "secp256r1"

        private const val KEY_AGREEMENT_ALGORITHM = "ECDH"

        private const val AES_ALGORITHM = "AES"

        private const val AES_GCM_TRANSFORMATION = "AES/GCM/NoPadding"

        private const val GCM_TAG_LENGTH_BITS = 128

        private const val GCM_TAG_LENGTH_BYTES = 16

        private const val GCM_IV_LENGTH_BYTES = 12

        const val STREAM_CHUNK_SIZE = 64 * 1024 // 64 KB

    }



    @Volatile

    private var localKeyPair: java.security.KeyPair? = null



    @Volatile

    private var sharedSecret: SecretKey? = null



    private val secureRandom = SecureRandom()



    val isEstablished: Boolean

        get() = sharedSecret != null



    fun generateKeyPair() {

        val kpg = KeyPairGenerator.getInstance(EC_ALGORITHM)

        kpg.initialize(ECGenParameterSpec(EC_CURVE))

        localKeyPair = kpg.generateKeyPair()

        sharedSecret = null

        runCatching { Log.d(TAG, "Generated ECDHE P-256 key pair") }

    }



    fun getPublicKeyBase64(): String {

        val pub = localKeyPair?.public

            ?: throw IllegalStateException("Key pair not generated. Call generateKeyPair() first.")

        return Base64.getEncoder().encodeToString(pub.encoded)

    }



    fun deriveSharedSecret(remotePublicKeyBase64: String) {

        val priv = localKeyPair?.private

            ?: throw IllegalStateException("Key pair not generated.")

        val remoteKeyBytes = Base64.getDecoder().decode(remotePublicKeyBase64)

        val keySpec = X509EncodedKeySpec(remoteKeyBytes)

        val keyFactory = KeyFactory.getInstance(EC_ALGORITHM)

        val remotePublicKey = keyFactory.generatePublic(keySpec) as ECPublicKey



        val keyAgreement = KeyAgreement.getInstance(KEY_AGREEMENT_ALGORITHM)

        keyAgreement.init(priv)

        keyAgreement.doPhase(remotePublicKey, true)



        val rawSecret = keyAgreement.generateSecret()

        val derivedKey = MessageDigest.getInstance("SHA-256").digest(rawSecret)

        sharedSecret = SecretKeySpec(derivedKey, AES_ALGORITHM)

        runCatching { Log.d(TAG, "ECDHE shared secret derived successfully") }

    }



    fun encrypt(plaintext: String): String {

        val key = sharedSecret ?: throw IllegalStateException("Shared secret not established.")

        val cipher = Cipher.getInstance(AES_GCM_TRANSFORMATION)

        cipher.init(Cipher.ENCRYPT_MODE, key)

        val iv = cipher.iv

        val ciphertext = cipher.doFinal(plaintext.toByteArray(Charsets.UTF_8))

        return "${Base64.getEncoder().encodeToString(iv)}:${Base64.getEncoder().encodeToString(ciphertext)}"

    }



    fun decrypt(encryptedPayload: String): String {

        val key = sharedSecret ?: throw IllegalStateException("Shared secret not established.")

        val parts = encryptedPayload.split(":", limit = 2)

        if (parts.size != 2) throw IllegalArgumentException("Invalid encrypted payload format")

        val iv = Base64.getDecoder().decode(parts[0])

        val ciphertext = Base64.getDecoder().decode(parts[1])

        val cipher = Cipher.getInstance(AES_GCM_TRANSFORMATION)

        cipher.init(Cipher.DECRYPT_MODE, key, GCMParameterSpec(GCM_TAG_LENGTH_BITS, iv))

        return String(cipher.doFinal(ciphertext), Charsets.UTF_8)

    }



    /**

     * Zero-allocation 64 KB chunked AES-256-GCM stream encryption (supports 5 GB+ files).

     */

    fun encryptStreamChunked(

        input: InputStream,

        output: OutputStream,

        onBytesProcessed: (Long) -> Unit

    ) {

        val key = sharedSecret ?: throw IllegalStateException("Shared secret not established.")

        val dataOut = DataOutputStream(output)

        val baseIv = ByteArray(GCM_IV_LENGTH_BYTES).also { secureRandom.nextBytes(it) }

        dataOut.write(baseIv)



        val plainBuffer = ByteArray(STREAM_CHUNK_SIZE)

        val cipherBuffer = ByteArray(STREAM_CHUNK_SIZE + GCM_TAG_LENGTH_BYTES)

        val chunkIv = ByteArray(GCM_IV_LENGTH_BYTES)

        var chunkIndex = 0L

        var totalPlainBytes = 0L

        val cipher = Cipher.getInstance(AES_GCM_TRANSFORMATION)



        while (true) {

            var readTotal = 0

            while (readTotal < plainBuffer.size) {

                val r = input.read(plainBuffer, readTotal, plainBuffer.size - readTotal)

                if (r == -1) break

                readTotal += r

            }

            if (readTotal == 0) break



            fillChunkIv(baseIv, chunkIndex++, chunkIv)

            cipher.init(Cipher.ENCRYPT_MODE, key, GCMParameterSpec(GCM_TAG_LENGTH_BITS, chunkIv))

            val outLen = cipher.doFinal(plainBuffer, 0, readTotal, cipherBuffer, 0)



            dataOut.writeInt(readTotal)

            dataOut.write(cipherBuffer, 0, outLen)

            totalPlainBytes += readTotal

            onBytesProcessed(totalPlainBytes)

        }



        // Write authenticated 0-length EOF chunk

        fillChunkIv(baseIv, chunkIndex, chunkIv)

        cipher.init(Cipher.ENCRYPT_MODE, key, GCMParameterSpec(GCM_TAG_LENGTH_BITS, chunkIv))

        val eofLen = cipher.doFinal(plainBuffer, 0, 0, cipherBuffer, 0)

        dataOut.writeInt(0)

        dataOut.write(cipherBuffer, 0, eofLen)

        dataOut.flush()

    }



    /**

     * Zero-allocation 64 KB chunked AES-256-GCM stream decryption (supports 5 GB+ files).

     */

    fun decryptStreamChunked(

        input: InputStream,

        output: OutputStream,

        maxPlainBytes: Long = Long.MAX_VALUE,

        onBytesProcessed: (Long) -> Unit

    ): Long {

        val key = sharedSecret ?: throw IllegalStateException("Shared secret not established.")

        val dataIn = DataInputStream(input)

        val baseIv = ByteArray(GCM_IV_LENGTH_BYTES)

        dataIn.readFully(baseIv)



        val encryptedBuf = ByteArray(STREAM_CHUNK_SIZE + GCM_TAG_LENGTH_BYTES)

        val plainBuf = ByteArray(STREAM_CHUNK_SIZE)

        val chunkIv = ByteArray(GCM_IV_LENGTH_BYTES)

        var chunkIndex = 0L

        var totalPlainBytes = 0L

        val cipher = Cipher.getInstance(AES_GCM_TRANSFORMATION)



        while (true) {

            val plainLen = try {

                dataIn.readInt()

            } catch (e: EOFException) {

                throw SecurityException("Unexpected EOF before authenticated termination tag", e)

            }

            if (plainLen < 0 || plainLen > STREAM_CHUNK_SIZE) {

                throw SecurityException("Invalid chunk length: $plainLen")

            }

            if (plainLen > 0 && plainLen.toLong() > maxPlainBytes - totalPlainBytes) {

                throw SecurityException("Decrypted stream exceeds maximum allowed size ($maxPlainBytes bytes)")

            }



            val encryptedLen = plainLen + GCM_TAG_LENGTH_BYTES

            dataIn.readFully(encryptedBuf, 0, encryptedLen)



            fillChunkIv(baseIv, chunkIndex++, chunkIv)

            cipher.init(Cipher.DECRYPT_MODE, key, GCMParameterSpec(GCM_TAG_LENGTH_BITS, chunkIv))

            val decodedLen = cipher.doFinal(encryptedBuf, 0, encryptedLen, plainBuf, 0)



            if (plainLen == 0) break // Verified EOF tag

            if (decodedLen.toLong() > maxPlainBytes - totalPlainBytes) {

                throw SecurityException("Decrypted stream exceeds maximum allowed size ($maxPlainBytes bytes)")

            }



            output.write(plainBuf, 0, decodedLen)

            totalPlainBytes += decodedLen

            onBytesProcessed(totalPlainBytes)

        }

        output.flush()

        return totalPlainBytes

    }



    private fun fillChunkIv(baseIv: ByteArray, chunkIndex: Long, destIv: ByteArray) {

        System.arraycopy(baseIv, 0, destIv, 0, GCM_IV_LENGTH_BYTES)

        for (i in 0 until 8) {

            val shift = (7 - i) * 8

            val counterByte = ((chunkIndex ushr shift) and 0xFFL).toInt()

            destIv[4 + i] = (destIv[4 + i].toInt() xor counterByte).toByte()

        }

    }



    fun reset() {

        localKeyPair = null

        sharedSecret = null

    }

}

