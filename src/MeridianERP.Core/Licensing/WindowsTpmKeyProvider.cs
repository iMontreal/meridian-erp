using System.Security.Cryptography;

namespace MeridianERP.Core.Licensing;

public interface ITpmKeyProvider : IDisposable
{
    TpmDeviceIdentity GetIdentity();
    byte[] UnwrapAesKey(byte[] wrappedDek);
    byte[] SignChallenge(byte[] challengeData);
}

public static class TpmKeyProviderFactory
{
    public const string DefaultKeyName = "MeridianErpAuth_DeviceKey_v1";

    public static ITpmKeyProvider Create(string keyName = DefaultKeyName, bool allowSoftwareFallback = false)
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                return new WindowsTpmKeyProvider(keyName);
            }
            catch when (allowSoftwareFallback)
            {
                return new EphemeralSoftwareKeyProvider(keyName);
            }
        }

        if (allowSoftwareFallback)
        {
            return new EphemeralSoftwareKeyProvider(keyName);
        }

        throw new PlatformNotSupportedException("Donanım TPM 2.0 sağlayıcısı yalnızca Windows CNG üzerinde kullanılabilir.");
    }
}

public sealed class WindowsTpmKeyProvider : ITpmKeyProvider
{
    private const string PlatformCryptoProviderName = "Microsoft Platform Crypto Provider";
    private readonly CngKey _key;
    private readonly RSACng _rsa;
    private readonly TpmDeviceIdentity _identity;

    public WindowsTpmKeyProvider(string keyName = TpmKeyProviderFactory.DefaultKeyName)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Windows Platform Crypto Provider yalnızca Windows üzerinde desteklenir.");
        }

        var provider = new CngProvider(PlatformCryptoProviderName);
        if (CngKey.Exists(keyName, provider))
        {
            _key = CngKey.Open(keyName, provider);
        }
        else
        {
            var creation = new CngKeyCreationParameters
            {
                Provider = provider,
                ExportPolicy = CngExportPolicies.None,
                KeyUsage = CngKeyUsages.AllUsages
            };
            creation.Parameters.Add(new CngProperty("Length", BitConverter.GetBytes(2048), CngPropertyOptions.None));
            _key = CngKey.Create(CngAlgorithm.Rsa, keyName, creation);
        }

        _rsa = new RSACng(_key);
        byte[] spki = _rsa.ExportSubjectPublicKeyInfo();
        string thumb = Convert.ToHexString(SHA256.HashData(spki));

        _identity = new TpmDeviceIdentity(
            BackingMode: "HardwareTpm20",
            IsHardwareTpm: true,
            KeyName: keyName,
            Thumbprint: thumb,
            PublicKeySpkiBase64: Convert.ToBase64String(spki));
    }

    public TpmDeviceIdentity GetIdentity() => _identity;

    public byte[] UnwrapAesKey(byte[] wrappedDek) =>
        _rsa.Decrypt(wrappedDek, RSAEncryptionPadding.OaepSHA256);

    public byte[] SignChallenge(byte[] challengeData) =>
        _rsa.SignData(challengeData, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);

    public void Dispose()
    {
        _rsa.Dispose();
        _key.Dispose();
    }
}

public sealed class EphemeralSoftwareKeyProvider : ITpmKeyProvider
{
    private readonly RSA _rsa;
    private readonly TpmDeviceIdentity _identity;

    public EphemeralSoftwareKeyProvider(string keyName = "MeridianErpAuth_SoftwareFallback")
    {
        _rsa = RSA.Create(2048);
        byte[] spki = _rsa.ExportSubjectPublicKeyInfo();
        string thumb = Convert.ToHexString(SHA256.HashData(spki));

        _identity = new TpmDeviceIdentity(
            BackingMode: "SoftwareFallback",
            IsHardwareTpm: false,
            KeyName: keyName,
            Thumbprint: thumb,
            PublicKeySpkiBase64: Convert.ToBase64String(spki));
    }

    public TpmDeviceIdentity GetIdentity() => _identity;

    public byte[] UnwrapAesKey(byte[] wrappedDek) =>
        _rsa.Decrypt(wrappedDek, RSAEncryptionPadding.OaepSHA256);

    public byte[] SignChallenge(byte[] challengeData) =>
        _rsa.SignData(challengeData, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);

    public void Dispose() => _rsa.Dispose();
}
