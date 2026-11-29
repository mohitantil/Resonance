using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace E2EHarness.Crypto;

public static class SyncWireCrypto
{
    public const int GcmTagLengthBytes = 16;
    public const int GcmIvLengthBytes = 12;
    public const int StreamChunkSize = 64 * 1024;
    public const string ProtocolVersion = "3.0";

    public sealed class IdentityKeyPair : IDisposable
    {
        private readonly ECDsa _ecdsa;
        private bool _disposed;

        public IdentityKeyPair()
        {
            _ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            PublicKeySpkiBase64 = Convert.ToBase64String(_ecdsa.ExportSubjectPublicKeyInfo());
        }

        public string PublicKeySpkiBase64 { get; }

        public string SignData(string message)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var bytes = Encoding.UTF8.GetBytes(message);
            var sig = _ecdsa.SignData(bytes, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
            return Convert.ToBase64String(sig);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _ecdsa.Dispose();
        }
    }

    public static string GenerateNonceBase64(int byteLength = 16)
    {
        return Convert.ToBase64String(RandomNumberGenerator.GetBytes(byteLength));
    }

    public static string BuildC2STranscript(
        string deviceId,
        string pubKey,
        string identityPubKey,
        string clientNonce)
    {
        return $"SYNC_KEY_EXCHANGE_C2S|v3|{deviceId}|{pubKey}|{identityPubKey}|{clientNonce}";
    }

    public static string BuildS2CTranscript(
        string deviceId,
        string pubKey,
        string clientPubKey,
        string identityPubKey,
        string clientNonce,
        string serverNonce,
        string networkMode)
    {
        return $"SYNC_KEY_EXCHANGE_S2C|v3|{deviceId}|{pubKey}|{clientPubKey}|{identityPubKey}|{clientNonce}|{serverNonce}|{networkMode}";
    }

    public static bool VerifySignature(string identityPubKeySpkiBase64, string message, string signatureBase64)
    {
        if (string.IsNullOrWhiteSpace(identityPubKeySpkiBase64) ||
            string.IsNullOrEmpty(message) ||
            string.IsNullOrWhiteSpace(signatureBase64))
        {
            return false;
        }

        try
        {
            var pubBytes = Convert.FromBase64String(identityPubKeySpkiBase64);
            var sigBytes = Convert.FromBase64String(signatureBase64);
            var msgBytes = Encoding.UTF8.GetBytes(message);

            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(pubBytes, out _);

            if (ecdsa.VerifyData(msgBytes, sigBytes, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence))
                return true;

            if (sigBytes.Length == 64 &&
                ecdsa.VerifyData(msgBytes, sigBytes, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
                return true;

            return false;
        }
        catch (FormatException)
        {
            return false;
        }
        catch (CryptographicException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public static string ComputeSasCode(
        string clientEphemeralPub,
        string serverEphemeralPub,
        string clientIdentityPub,
        string serverIdentityPub)
    {
        var input = $"SYNC_SAS_V3|{clientEphemeralPub}|{serverEphemeralPub}|{clientIdentityPub}|{serverIdentityPub}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        uint raw = BinaryPrimitives.ReadUInt32BigEndian(hash.AsSpan(0, 4));
        return (raw % 1_000_000U).ToString("D6");
    }

    public sealed class SyncWireSessionCrypto : IDisposable
    {
        private ECDiffieHellman? _localKeyPair;
        private volatile byte[]? _sharedSecret;

        public bool IsEstablished => _sharedSecret != null;

        public void GenerateKeyPair()
        {
            _localKeyPair?.Dispose();
            _localKeyPair = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            _sharedSecret = null;
        }

        public string GetPublicKeyBase64()
        {
            if (_localKeyPair == null)
                throw new InvalidOperationException("Key pair not generated. Call GenerateKeyPair() first.");
            return Convert.ToBase64String(_localKeyPair.PublicKey.ExportSubjectPublicKeyInfo());
        }

        public byte[] DeriveSharedSecret(string remotePublicKeyBase64)
        {
            if (_localKeyPair == null)
                throw new InvalidOperationException("Key pair not generated.");

            var remoteBytes = Convert.FromBase64String(remotePublicKeyBase64);
            using var remoteKey = ECDiffieHellman.Create();
            remoteKey.ImportSubjectPublicKeyInfo(remoteBytes, out _);

            var rawSecret = _localKeyPair.DeriveRawSecretAgreement(remoteKey.PublicKey);
            var derived = SHA256.HashData(rawSecret);
            _sharedSecret = derived;
            return derived;
        }

        public string EncryptString(string plaintext)
        {
            var key = _sharedSecret ?? throw new InvalidOperationException("Shared secret not established.");
            var plainBytes = Encoding.UTF8.GetBytes(plaintext);
            var iv = RandomNumberGenerator.GetBytes(GcmIvLengthBytes);
            var cipher = new byte[plainBytes.Length];
            var tag = new byte[GcmTagLengthBytes];

            using var aes = new AesGcm(key, GcmTagLengthBytes);
            aes.Encrypt(iv, plainBytes, cipher, tag);

            var combined = new byte[cipher.Length + tag.Length];
            Buffer.BlockCopy(cipher, 0, combined, 0, cipher.Length);
            Buffer.BlockCopy(tag, 0, combined, cipher.Length, tag.Length);

            return $"{Convert.ToBase64String(iv)}:{Convert.ToBase64String(combined)}";
        }

        public string DecryptString(string encryptedPayload)
        {
            var key = _sharedSecret ?? throw new InvalidOperationException("Shared secret not established.");
            var parts = encryptedPayload.Split(':', 2);
            if (parts.Length != 2)
                throw new ArgumentException("Invalid encrypted payload format.");

            var iv = Convert.FromBase64String(parts[0]);
            var combined = Convert.FromBase64String(parts[1]);
            if (combined.Length < GcmTagLengthBytes)
                throw new CryptographicException("Encrypted payload too short for GCM tag.");

            var cipherLen = combined.Length - GcmTagLengthBytes;
            var cipher = combined.AsSpan(0, cipherLen);
            var tag = combined.AsSpan(cipherLen, GcmTagLengthBytes);
            var plain = new byte[cipherLen];

            using var aes = new AesGcm(key, GcmTagLengthBytes);
            aes.Decrypt(iv, cipher, tag, plain);

            return Encoding.UTF8.GetString(plain);
        }

        public async Task EncryptStreamChunkedAsync(
            Stream input,
            Stream output,
            Action<long>? onBytesProcessed = null,
            CancellationToken ct = default)
        {
            var key = _sharedSecret ?? throw new InvalidOperationException("Shared secret not established.");
            var baseIv = RandomNumberGenerator.GetBytes(GcmIvLengthBytes);
            await output.WriteAsync(baseIv, ct);

            var plainBuf = new byte[StreamChunkSize];
            var cipherBuf = new byte[StreamChunkSize + GcmTagLengthBytes];
            var lenBytes = new byte[4];
            ulong chunkIndex = 0;
            long totalPlain = 0;

            using var aes = new AesGcm(key, GcmTagLengthBytes);

            while (true)
            {
                int readTotal = 0;
                while (readTotal < plainBuf.Length)
                {
                    int r = await input.ReadAsync(plainBuf.AsMemory(readTotal, plainBuf.Length - readTotal), ct);
                    if (r == 0) break;
                    readTotal += r;
                }
                if (readTotal == 0) break;

                var chunkIv = DeriveChunkIv(baseIv, chunkIndex++);
                aes.Encrypt(
                    chunkIv,
                    plainBuf.AsSpan(0, readTotal),
                    cipherBuf.AsSpan(0, readTotal),
                    cipherBuf.AsSpan(readTotal, GcmTagLengthBytes));

                BinaryPrimitives.WriteInt32BigEndian(lenBytes, readTotal);
                await output.WriteAsync(lenBytes, ct);
                await output.WriteAsync(cipherBuf.AsMemory(0, readTotal + GcmTagLengthBytes), ct);

                totalPlain += readTotal;
                onBytesProcessed?.Invoke(totalPlain);
            }

            var eofIv = DeriveChunkIv(baseIv, chunkIndex);
            var eofTag = new byte[GcmTagLengthBytes];
            aes.Encrypt(eofIv, ReadOnlySpan<byte>.Empty, Span<byte>.Empty, eofTag);
            BinaryPrimitives.WriteInt32BigEndian(lenBytes, 0);
            await output.WriteAsync(lenBytes, ct);
            await output.WriteAsync(eofTag, ct);
            await output.FlushAsync(ct);
        }

        public async Task<long> DecryptStreamChunkedAsync(
            Stream input,
            Stream output,
            Action<long>? onBytesProcessed = null,
            CancellationToken ct = default)
        {
            var key = _sharedSecret ?? throw new InvalidOperationException("Shared secret not established.");
            var baseIv = new byte[GcmIvLengthBytes];
            await input.ReadExactlyAsync(baseIv, ct);

            var lenBytes = new byte[4];
            var encryptedBuf = new byte[StreamChunkSize + GcmTagLengthBytes];
            var plainBuf = new byte[StreamChunkSize];
            ulong chunkIndex = 0;
            long totalPlain = 0;

            using var aes = new AesGcm(key, GcmTagLengthBytes);

            while (true)
            {
                await input.ReadExactlyAsync(lenBytes, ct);
                int plainLen = BinaryPrimitives.ReadInt32BigEndian(lenBytes);
                if (plainLen < 0 || plainLen > StreamChunkSize)
                    throw new CryptographicException($"Invalid encrypted chunk length: {plainLen}");

                int totalChunkLen = plainLen + GcmTagLengthBytes;
                await input.ReadExactlyAsync(encryptedBuf.AsMemory(0, totalChunkLen), ct);

                var chunkIv = DeriveChunkIv(baseIv, chunkIndex++);
                aes.Decrypt(
                    chunkIv,
                    encryptedBuf.AsSpan(0, plainLen),
                    encryptedBuf.AsSpan(plainLen, GcmTagLengthBytes),
                    plainBuf.AsSpan(0, plainLen));

                if (plainLen == 0) break;

                await output.WriteAsync(plainBuf.AsMemory(0, plainLen), ct);
                totalPlain += plainLen;
                onBytesProcessed?.Invoke(totalPlain);
            }

            await output.FlushAsync(ct);
            return totalPlain;
        }

        private static byte[] DeriveChunkIv(byte[] baseIv, ulong chunkIndex)
        {
            var iv = (byte[])baseIv.Clone();
            Span<byte> counter = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64BigEndian(counter, chunkIndex);
            for (int i = 0; i < 8; i++)
                iv[4 + i] ^= counter[i];
            return iv;
        }

        public void Dispose()
        {
            _localKeyPair?.Dispose();
            _localKeyPair = null;
            _sharedSecret = null;
        }
    }
}
