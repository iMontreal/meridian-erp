using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MeridianERP.Core.Licensing;

public static class LicenseCryptoEngine
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = null
    };

    public static EncryptedLicenseEnvelope SealToTpm(
        LicensePayload payload,
        byte[] clientTpmPublicKeySpki,
        ECDsa authoritySigningKey)
    {
        byte[] dek = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var rsa = RSA.Create();
            rsa.ImportSubjectPublicKeyInfo(clientTpmPublicKeySpki, out _);
            byte[] wrappedDek = rsa.Encrypt(dek, RSAEncryptionPadding.OaepSHA256);

            return EncryptAndSignCore(payload, dek, WrapMode.TpmSealed, wrappedDek, authoritySigningKey);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dek);
        }
    }

    public static LicensePayload UnsealWithTpm(
        EncryptedLicenseEnvelope envelope,
        ITpmKeyProvider tpmProvider,
        string currentHwid,
        ECDsa authorityPublicKey,
        DateTime? nowUtc = null)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentNullException.ThrowIfNull(tpmProvider);

        VerifyEnvelopeSignature(envelope, authorityPublicKey);

        if (envelope.WrapMode != WrapMode.TpmSealed)
        {
            throw new InvalidOperationException($"Beklenen zarf tipi TpmSealed, gelen {envelope.WrapMode}.");
        }

        if (!string.Equals(envelope.BoundHwid, currentHwid, StringComparison.Ordinal))
        {
            throw new CryptographicException($"HWID uyuşmazlığı: lisans '{envelope.BoundHwid}' donanımına kilitli, mevcut '{currentHwid}'.");
        }

        TpmDeviceIdentity id = tpmProvider.GetIdentity();
        if (!string.IsNullOrWhiteSpace(envelope.BoundTpmThumbprint) &&
            !string.Equals(envelope.BoundTpmThumbprint, id.Thumbprint, StringComparison.OrdinalIgnoreCase))
        {
            throw new CryptographicException("TPM donanım anahtar parmak izi eşleşmiyor.");
        }

        byte[] wrappedDek = Convert.FromBase64String(envelope.WrappedDekBase64);
        byte[] dek = tpmProvider.UnwrapAesKey(wrappedDek);
        try
        {
            return DecryptAndValidatePayload(envelope, dek, nowUtc ?? DateTime.UtcNow);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dek);
        }
    }

    public static void VerifyEnvelopeSignature(EncryptedLicenseEnvelope envelope, ECDsa authorityPublicKey)
    {
        byte[] signedBytes = BuildCanonicalSignatureBytes(envelope);
        byte[] sig = Convert.FromBase64String(envelope.EcdsaSignatureBase64);
        if (!authorityPublicKey.VerifyData(signedBytes, sig, HashAlgorithmName.SHA256))
        {
            throw new CryptographicException("Lisans zarfının ECDSA P-256 otorite imzası geçersiz.");
        }
    }

    public static bool VerifyHeartbeatLeaseSignature(HeartbeatResponse hb, ECDsa authorityPublicKey)
    {
        if (string.IsNullOrWhiteSpace(hb.SignedLeaseSignatureBase64)) return false;
        byte[] payload = Encoding.UTF8.GetBytes($"{hb.Allowed}|{(int)hb.Status}|{hb.ServerUtc:O}|{hb.LeaseValidUntilUtc:O}|{hb.Message}");
        byte[] sig = Convert.FromBase64String(hb.SignedLeaseSignatureBase64);
        return authorityPublicKey.VerifyData(payload, sig, HashAlgorithmName.SHA256);
    }

    public static bool VerifyTpmChallengeSignature(
        byte[] clientPublicKeySpki,
        string challengeNonceBase64,
        string licenseKey,
        string hwid,
        string signatureBase64)
    {
        using var rsa = RSA.Create();
        rsa.ImportSubjectPublicKeyInfo(clientPublicKeySpki, out _);
        byte[] msg = BuildChallengeBytes(challengeNonceBase64, licenseKey, hwid);
        byte[] sig = Convert.FromBase64String(signatureBase64);
        return rsa.VerifyData(msg, sig, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
    }

    public static byte[] BuildChallengeBytes(string challengeNonceBase64, string licenseKey, string hwid) =>
        Encoding.UTF8.GetBytes($"meridian-auth-v1|{challengeNonceBase64}|{licenseKey.Trim().ToUpperInvariant()}|{hwid.Trim()}");

    private static EncryptedLicenseEnvelope EncryptAndSignCore(
        LicensePayload payload,
        byte[] dek,
        WrapMode wrapMode,
        byte[] wrappedDek,
        ECDsa authoritySigningKey)
    {
        byte[] plaintext = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, JsonOpts));
        byte[] nonce = RandomNumberGenerator.GetBytes(12);
        byte[] ciphertext = new byte[plaintext.Length];
        byte[] tag = new byte[16];
        byte[] aad = BuildAad(payload.LicenseId, payload.BoundHwid, payload.BoundTpmThumbprint);

        using (var aes = new AesGcm(dek, 16))
        {
            aes.Encrypt(nonce, plaintext, ciphertext, tag, aad);
        }

        var unsigned = new EncryptedLicenseEnvelope(
            Version: 1,
            LicenseId: payload.LicenseId,
            BoundHwid: payload.BoundHwid,
            BoundTpmThumbprint: payload.BoundTpmThumbprint,
            WrapMode: wrapMode,
            WrappedDekBase64: Convert.ToBase64String(wrappedDek),
            NonceBase64: Convert.ToBase64String(nonce),
            CiphertextBase64: Convert.ToBase64String(ciphertext),
            TagBase64: Convert.ToBase64String(tag),
            EcdsaSignatureBase64: string.Empty);

        byte[] sig = authoritySigningKey.SignData(BuildCanonicalSignatureBytes(unsigned), HashAlgorithmName.SHA256);
        return unsigned with { EcdsaSignatureBase64 = Convert.ToBase64String(sig) };
    }

    private static LicensePayload DecryptAndValidatePayload(EncryptedLicenseEnvelope envelope, byte[] dek, DateTime nowUtc)
    {
        byte[] nonce = Convert.FromBase64String(envelope.NonceBase64);
        byte[] ciphertext = Convert.FromBase64String(envelope.CiphertextBase64);
        byte[] tag = Convert.FromBase64String(envelope.TagBase64);
        byte[] plaintext = new byte[ciphertext.Length];
        byte[] aad = BuildAad(envelope.LicenseId, envelope.BoundHwid, envelope.BoundTpmThumbprint);

        using (var aes = new AesGcm(dek, 16))
        {
            aes.Decrypt(nonce, ciphertext, tag, plaintext, aad);
        }

        LicensePayload payload = JsonSerializer.Deserialize<LicensePayload>(plaintext, JsonOpts)
            ?? throw new CryptographicException("Lisans içeriği çözülemedi.");

        if (payload.ExpiresAtUtc <= nowUtc)
        {
            throw new CryptographicException($"Lisans süresi dolmuş (Bitiş: {payload.ExpiresAtUtc:yyyy-MM-dd HH:mm:ss} UTC).");
        }

        return payload;
    }

    private static byte[] BuildAad(string licenseId, string hwid, string? tpmThumbprint) =>
        Encoding.UTF8.GetBytes($"{licenseId}|{hwid}|{tpmThumbprint ?? string.Empty}");

    private static byte[] BuildCanonicalSignatureBytes(EncryptedLicenseEnvelope e) =>
        Encoding.UTF8.GetBytes(string.Join('|',
            e.Version,
            e.LicenseId,
            e.BoundHwid,
            e.BoundTpmThumbprint ?? string.Empty,
            (int)e.WrapMode,
            e.WrappedDekBase64,
            e.NonceBase64,
            e.CiphertextBase64,
            e.TagBase64));
}
