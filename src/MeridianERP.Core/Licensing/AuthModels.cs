namespace MeridianERP.Core.Licensing;

public enum LicenseStatus
{
    Active = 0,
    Suspended = 1,
    Revoked = 2
}

public enum WrapMode
{
    TpmSealed = 0,
    HwidWrapped = 1
}

public sealed record HwidSnapshot(
    string Hwid,
    string Platform,
    string MachineName,
    string MachineGuidHash,
    string FirmwareUuidHash,
    string VolumeSerialHash);

public sealed record TpmDeviceIdentity(
    string BackingMode,
    bool IsHardwareTpm,
    string KeyName,
    string Thumbprint,
    string PublicKeySpkiBase64);

public sealed record LicensePayload(
    string LicenseId,
    string LicenseKey,
    string CustomerName,
    string TaxIdVkn,
    int MaxUsers,
    int MaxWarehouses,
    IReadOnlyList<string> AllowedModules,
    string BoundHwid,
    string? BoundTpmThumbprint,
    DateTime IssuedAtUtc,
    DateTime ExpiresAtUtc,
    DateTime LeaseValidUntilUtc);

public sealed record EncryptedLicenseEnvelope(
    int Version,
    string LicenseId,
    string BoundHwid,
    string? BoundTpmThumbprint,
    WrapMode WrapMode,
    string WrappedDekBase64,
    string NonceBase64,
    string CiphertextBase64,
    string TagBase64,
    string EcdsaSignatureBase64);

public sealed record ActivationRequest(
    string LicenseKey,
    string Hwid,
    string MachineName,
    string TpmThumbprint,
    string TpmPublicKeySpkiBase64,
    string TpmBackingMode,
    string ChallengeNonceBase64,
    string ChallengeSignatureBase64);

public sealed record ActivationResponse(
    EncryptedLicenseEnvelope Envelope,
    string AuthorityPublicKeySpkiBase64,
    DateTime ServerUtc);

public sealed record HeartbeatRequest(
    string LicenseKey,
    string Hwid,
    string TpmThumbprint,
    string ChallengeNonceBase64,
    string ChallengeSignatureBase64);

public sealed record HeartbeatResponse(
    bool Allowed,
    LicenseStatus Status,
    string Message,
    DateTime ServerUtc,
    DateTime LeaseValidUntilUtc,
    string SignedLeaseSignatureBase64);

public sealed record StoredLicenseFile(
    EncryptedLicenseEnvelope Envelope,
    string AuthorityPublicKeySpkiBase64,
    string LicenseKey);

public sealed record LicenseRuntimeState(
    bool Enforced,
    bool HasLicenseFile,
    bool Allowed,
    bool BlockedByKillSwitch,
    string StatusText,
    string Message,
    HwidSnapshot DeviceHwid,
    TpmDeviceIdentity DeviceTpm,
    string? LicenseKey,
    string? CustomerName,
    string? TaxIdVkn,
    int? MaxUsers,
    int? MaxWarehouses,
    IReadOnlyList<string> AllowedModules,
    DateTime? ExpiresAtUtc,
    DateTime? LastVerifiedUtc);
