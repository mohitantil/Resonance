package com.example.devicesync.crypto

import com.example.devicesync.data.TrustedDevice
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class SessionCryptoIdentityAndPinningTest {

    companion object {
        // Real .NET 9 NIST P-256 X.509 SPKI DER key, fingerprint, and RFC 3279 ASN.1 DER signature
        const val FIXED_SPKI_B64 =
            "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEgOxDQqGgcWoUocZLhqXvkP1i57JM7yjpC45hbLEz6O4q6NQhZLC08XQfCJsBif5lUGSM+HVltA3wOzwiv7mhaA=="
        const val FIXED_FP = "D797-464C-A382"
        const val DOTNET_DER_SIG_B64 =
            "MEYCIQDiYD7JpRLBS1QyeoCSqZJDTn8NdS7LWWoFG2oFywSEQgIhANo0YA8Bn8VhSnOXTQU3517x9jyFwcIZZxCD1TNFb9zs"
    }

    @Test
    fun `ECDSA DER sign and verify roundtrip succeeds and rejects tampered transcript`() {
        val (pub, priv) = SessionCrypto.generateIdentityKeyPair()
        val transcript = SessionCrypto.buildKeyExchangeTranscript(
            deviceId = "dev-123",
            platform = "android",
            identityPubKey = pub,
            ephPubKey = "ephPubDummy==",
            networkMode = "SHARED_WIFI_LAN"
        )
        val sig = SessionCrypto.signTranscript(priv, transcript)

        assertTrue(SessionCrypto.verifyTranscript(pub, transcript, sig))
        assertFalse(SessionCrypto.verifyTranscript(pub, transcript.replace("android", "windows"), sig))
        assertFalse(SessionCrypto.verifyTranscript(pub, transcript, "AAAA"))
        assertFalse(SessionCrypto.verifyTranscript("invalid-b64", transcript, sig))

        // Cross-platform vector: .NET 9 Rfc3279DerSequence signature verified by Android JCA
        val crossTx = SessionCrypto.buildKeyExchangeTranscript(
            deviceId = "cross-dev",
            platform = "windows",
            identityPubKey = FIXED_SPKI_B64,
            ephPubKey = "eph123==",
            networkMode = "SHARED_WIFI_LAN"
        )
        assertTrue(SessionCrypto.verifyTranscript(FIXED_SPKI_B64, crossTx, DOTNET_DER_SIG_B64))
    }

    @Test
    fun `identity fingerprint produces deterministic 12-char grouped uppercase SHA-256 hex`() {
        val (pub, _) = SessionCrypto.generateIdentityKeyPair()
        val fp1 = SessionCrypto.computeIdentityFingerprint(pub)
        val fp2 = SessionCrypto.computeIdentityFingerprint(pub)
        assertEquals(fp1, fp2)
        assertTrue("Expected XXXX-XXXX-XXXX, got $fp1", Regex("^[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{4}$").matches(fp1))

        val expectedFixedFp = SessionCrypto.computeIdentityFingerprint(FIXED_SPKI_B64)
        assertEquals(FIXED_FP, expectedFixedFp)
    }

    @Test
    fun `PeerTrustEvaluator enforces signatures, pins identity keys, handles legacy v3 rows, and blocks platform flips`() {
        val (pub, priv) = SessionCrypto.generateIdentityKeyPair()
        val (otherPub, _) = SessionCrypto.generateIdentityKeyPair()
        val eph = "ephPub123=="
        val transcript = SessionCrypto.buildKeyExchangeTranscript("win-1", "windows", pub, eph, null)
        val sig = SessionCrypto.signTranscript(priv, transcript)

        // 1. Missing signature rejected (fail closed)
        val missing = PeerTrustEvaluator.evaluateKeyExchange("win-1", "windows", eph, pub, "", null, null)
        assertTrue(missing is PeerTrustOutcome.Rejected)

        // 2. Unpinned valid peer -> NeedsApproval (fresh)
        val unpinned = PeerTrustEvaluator.evaluateKeyExchange("win-1", "windows", eph, pub, sig, null, null)
        assertTrue(unpinned is PeerTrustOutcome.NeedsApproval)
        assertFalse((unpinned as PeerTrustOutcome.NeedsApproval).isLegacyKeyUpgrade)

        // 3. Legacy v3 row (identityKey == "") -> NeedsApproval (upgrade confirmation required, never silent!)
        val legacyRow = TrustedDevice(deviceId = "win-1", deviceName = "MyPC", approvedAt = 1L, platform = "unknown", identityKey = "")
        val legacyRes = PeerTrustEvaluator.evaluateKeyExchange("win-1", "windows", eph, pub, sig, null, legacyRow)
        assertTrue(legacyRes is PeerTrustOutcome.NeedsApproval)
        assertTrue((legacyRes as PeerTrustOutcome.NeedsApproval).isLegacyKeyUpgrade)

        // 4. Pinned matching key + platform -> Trusted
        val pinnedRow = TrustedDevice(deviceId = "win-1", deviceName = "MyPC", approvedAt = 1L, platform = "windows", identityKey = pub)
        val trustedRes = PeerTrustEvaluator.evaluateKeyExchange("win-1", "windows", eph, pub, sig, null, pinnedRow)
        assertTrue(trustedRes is PeerTrustOutcome.Trusted)

        // 5. Key mismatch -> Rejected
        val wrongKeySig = SessionCrypto.signTranscript(
            SessionCrypto.generateIdentityKeyPair().second,
            SessionCrypto.buildKeyExchangeTranscript("win-1", "windows", otherPub, eph, null)
        )
        val swapped = PeerTrustEvaluator.evaluateKeyExchange("win-1", "windows", eph, otherPub, wrongKeySig, null, pinnedRow)
        assertTrue(swapped is PeerTrustOutcome.Rejected)

        // 6. Platform flip ("windows" -> "android") -> Rejected even with valid sig!
        val flippedTranscript = SessionCrypto.buildKeyExchangeTranscript("win-1", "android", pub, eph, null)
        val flippedSig = SessionCrypto.signTranscript(priv, flippedTranscript)
        val flipped = PeerTrustEvaluator.evaluateKeyExchange("win-1", "android", eph, pub, flippedSig, null, pinnedRow)
        assertTrue(flipped is PeerTrustOutcome.Rejected)
    }
}
