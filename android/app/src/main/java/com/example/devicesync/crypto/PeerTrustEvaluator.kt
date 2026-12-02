package com.example.devicesync.crypto

import com.example.devicesync.data.TrustedDevice

/**
 * Outcome of cryptographic and pinned-identity validation on an incoming key_exchange frame.
 * Cryptographic checks always execute BEFORE split-brain tie-breaking or approval prompts.
 */
sealed class PeerTrustOutcome {
    data class Trusted(
        val fingerprint: String,
        val normalizedPlatform: String
    ) : PeerTrustOutcome()

    data class NeedsApproval(
        val fingerprint: String,
        val normalizedPlatform: String,
        val isLegacyKeyUpgrade: Boolean
    ) : PeerTrustOutcome()

    data class Rejected(
        val reason: String,
        val fingerprint: String = ""
    ) : PeerTrustOutcome()
}

object PeerTrustEvaluator {

    /**
     * Validates key_exchange identity fields, signature encoding (RFC 3279 DER),
     * transcript binding, and any pinned trusted_devices record.
     */
    fun evaluateKeyExchange(
        deviceId: String,
        platform: String,
        ephPubKey: String,
        identityPubKey: String,
        keySig: String,
        networkMode: String?,
        pinnedRecord: TrustedDevice?
    ): PeerTrustOutcome {
        val cleanId = deviceId.trim()
        val cleanPlat = platform.trim().lowercase()
        if (cleanId.isBlank() || ephPubKey.isBlank() || identityPubKey.isBlank() || keySig.isBlank()) {
            return PeerTrustOutcome.Rejected("Missing required identity signature fields")
        }
        if (cleanPlat != "android" && cleanPlat != "windows") {
            return PeerTrustOutcome.Rejected("Unsupported peer platform '$platform'")
        }

        val transcript = SessionCrypto.buildKeyExchangeTranscript(
            deviceId = cleanId,
            platform = cleanPlat,
            identityPubKey = identityPubKey,
            ephPubKey = ephPubKey,
            networkMode = networkMode
        )
        if (!SessionCrypto.verifyTranscript(identityPubKey, transcript, keySig)) {
            return PeerTrustOutcome.Rejected("Invalid ECDSA identity signature")
        }

        val fingerprint = SessionCrypto.computeIdentityFingerprint(identityPubKey)

        if (pinnedRecord != null) {
            val pinnedPlat = pinnedRecord.platform.trim().lowercase()
            if (pinnedPlat.isNotBlank() && pinnedPlat != "unknown" && pinnedPlat != cleanPlat) {
                return PeerTrustOutcome.Rejected(
                    reason = "Peer platform mismatch for paired device ($fingerprint)",
                    fingerprint = fingerprint
                )
            }
            if (pinnedRecord.identityKey.isNotEmpty()) {
                return if (pinnedRecord.identityKey == identityPubKey) {
                    PeerTrustOutcome.Trusted(fingerprint, cleanPlat)
                } else {
                    PeerTrustOutcome.Rejected(
                        reason = "Identity key changed for paired device ($fingerprint)",
                        fingerprint = fingerprint
                    )
                }
            }
            // Legacy v3 DB record with empty identityKey requires explicit confirmation to pin
            return PeerTrustOutcome.NeedsApproval(
                fingerprint = fingerprint,
                normalizedPlatform = cleanPlat,
                isLegacyKeyUpgrade = true
            )
        }

        return PeerTrustOutcome.NeedsApproval(
            fingerprint = fingerprint,
            normalizedPlatform = cleanPlat,
            isLegacyKeyUpgrade = false
        )
    }
}
