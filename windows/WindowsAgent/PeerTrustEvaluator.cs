using System;

namespace WindowsAgent
{
    public enum PeerTrustStatus
    {
        Trusted,
        NeedsApproval,
        Rejected
    }

    public sealed record PeerTrustResult(
        PeerTrustStatus Status,
        string Fingerprint,
        string NormalizedPlatform,
        string RejectReason = "",
        bool IsLegacyKeyUpgrade = false);

    /// <summary>
    /// Shared cryptographic key_exchange trust evaluator used by both PeerServer (inbound)
    /// and ClipboardSyncEngine (outbound). Runs signature and pin checks BEFORE split-brain resets.
    /// </summary>
    public static class PeerTrustEvaluator
    {
        public static PeerTrustResult EvaluateKeyExchange(
            string? deviceId,
            string? platform,
            string? ephPubKey,
            string? identityPubKey,
            string? keySig,
            string? networkMode,
            TrustedDeviceEntry? pinnedRecord)
        {
            var cleanId = (deviceId ?? "").Trim();
            var cleanPlat = (platform ?? "").Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(cleanId) ||
                string.IsNullOrWhiteSpace(ephPubKey) ||
                string.IsNullOrWhiteSpace(identityPubKey) ||
                string.IsNullOrWhiteSpace(keySig))
            {
                return new PeerTrustResult(PeerTrustStatus.Rejected, "", cleanPlat, "Missing required identity signature fields");
            }

            if (cleanPlat != "android" && cleanPlat != "windows")
            {
                return new PeerTrustResult(PeerTrustStatus.Rejected, "", cleanPlat, $"Unsupported peer platform '{platform}'");
            }

            var transcript = SessionCrypto.BuildKeyExchangeTranscript(
                cleanId,
                cleanPlat,
                identityPubKey,
                ephPubKey,
                networkMode);

            if (!SessionCrypto.VerifyTranscript(identityPubKey, transcript, keySig))
            {
                return new PeerTrustResult(PeerTrustStatus.Rejected, "", cleanPlat, "Invalid ECDSA identity signature");
            }

            var fingerprint = SessionCrypto.ComputeIdentityFingerprint(identityPubKey);

            if (pinnedRecord != null)
            {
                var pinnedPlat = (pinnedRecord.Platform ?? "unknown").Trim().ToLowerInvariant();
                if (!string.IsNullOrEmpty(pinnedPlat) && pinnedPlat != "unknown" && pinnedPlat != cleanPlat)
                {
                    return new PeerTrustResult(
                        PeerTrustStatus.Rejected,
                        fingerprint,
                        cleanPlat,
                        $"Peer platform mismatch for paired device ({fingerprint})");
                }

                if (!string.IsNullOrEmpty(pinnedRecord.IdentityKey))
                {
                    if (string.Equals(pinnedRecord.IdentityKey, identityPubKey, StringComparison.Ordinal))
                    {
                        return new PeerTrustResult(PeerTrustStatus.Trusted, fingerprint, cleanPlat);
                    }

                    return new PeerTrustResult(
                        PeerTrustStatus.Rejected,
                        fingerprint,
                        cleanPlat,
                        $"Identity key changed for paired device ({fingerprint})");
                }

                return new PeerTrustResult(
                    PeerTrustStatus.NeedsApproval,
                    fingerprint,
                    cleanPlat,
                    IsLegacyKeyUpgrade: true);
            }

            return new PeerTrustResult(PeerTrustStatus.NeedsApproval, fingerprint, cleanPlat);
        }
    }
}
