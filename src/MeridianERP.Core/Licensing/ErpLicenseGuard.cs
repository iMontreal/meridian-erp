using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MeridianERP.Core.Licensing;

public sealed class ErpLicenseGuard : IDisposable
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = null,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly object _sync = new();
    private readonly ITpmKeyProvider _tpm;
    private readonly bool _ownsTpm;
    private readonly HwidSnapshot _hwid;
    private readonly bool _requireLicense;
    private readonly string? _pinnedAuthorityPublicKey;
    private readonly HttpMessageHandler? _httpHandler;

    private string? _licenseFilePath;
    private string _authServerUrl;
    private bool _blockedByKillSwitch;
    private string? _killSwitchMessage;
    private DateTime? _lastVerifiedUtc;

    public ErpLicenseGuard(
        string? licenseFilePath = null,
        string? authServerUrl = null,
        bool requireLicense = false,
        string? pinnedAuthorityPublicKeySpkiBase64 = null,
        ITpmKeyProvider? customTpmProvider = null,
        HwidSnapshot? customHwid = null,
        bool allowSoftwareTpmFallback = true,
        HttpMessageHandler? httpHandler = null)
    {
        _licenseFilePath = string.IsNullOrWhiteSpace(licenseFilePath) ? null : Path.GetFullPath(licenseFilePath);
        _authServerUrl = string.IsNullOrWhiteSpace(authServerUrl) ? "http://127.0.0.1:5144" : authServerUrl.TrimEnd('/');
        _requireLicense = requireLicense;
        _pinnedAuthorityPublicKey = string.IsNullOrWhiteSpace(pinnedAuthorityPublicKeySpkiBase64) ? null : pinnedAuthorityPublicKeySpkiBase64.Trim();
        _httpHandler = httpHandler;

        _hwid = customHwid ?? HwidCollector.CaptureLocal();
        if (customTpmProvider is not null)
        {
            _tpm = customTpmProvider;
            _ownsTpm = false;
        }
        else
        {
            _tpm = TpmKeyProviderFactory.Create(TpmKeyProviderFactory.DefaultKeyName, allowSoftwareTpmFallback);
            _ownsTpm = true;
        }
    }

    public static string DefaultLicenseFile => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MeridianAuth",
        "sealed-license.json");

    public string AuthServerUrl => _authServerUrl;
    public string? LicenseFilePath => _licenseFilePath;
    public HwidSnapshot DeviceHwid => _hwid;
    public TpmDeviceIdentity DeviceTpm => _tpm.GetIdentity();

    public LicenseRuntimeState GetState()
    {
        lock (_sync)
        {
            return EvaluateLocked();
        }
    }

    public (bool Allowed, string Message) AuthorizeModule(string moduleName)
    {
        lock (_sync)
        {
            LicenseRuntimeState st = EvaluateLocked();
            if (!st.Enforced)
            {
                return (true, "Lisans zorunluluğu kapalı; deneme modu.");
            }
            if (!st.Allowed)
            {
                return (false, st.Message);
            }
            bool hasMod = st.AllowedModules.Any(m => string.Equals(m, moduleName, StringComparison.OrdinalIgnoreCase));
            return hasMod
                ? (true, "Modül yetkisi geçerli.")
                : (false, $"Lisans '{moduleName}' modülünü kapsamıyor (Yetkili modüller: {string.Join(", ", st.AllowedModules)}).");
        }
    }

    public (bool Allowed, string Message) CheckWarehouseQuota(int resultingWarehouseCount)
    {
        lock (_sync)
        {
            LicenseRuntimeState st = EvaluateLocked();
            if (!st.Enforced || st.MaxWarehouses is null)
            {
                return (true, "OK");
            }
            if (!st.Allowed)
            {
                return (false, st.Message);
            }
            return resultingWarehouseCount <= st.MaxWarehouses.Value
                ? (true, "OK")
                : (false, $"Lisanslı depo kotası aşıldı (Maksimum: {st.MaxWarehouses.Value}).");
        }
    }

    public async Task<LicenseRuntimeState> ActivateAsync(string? serverUrl, string licenseKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(licenseKey))
        {
            throw new ArgumentException("Lisans anahtarı boş olamaz.", nameof(licenseKey));
        }

        string effectiveUrl = string.IsNullOrWhiteSpace(serverUrl) ? _authServerUrl : serverUrl.TrimEnd('/');
        string normalizedKey = licenseKey.Trim().ToUpperInvariant();
        TpmDeviceIdentity tpmId = _tpm.GetIdentity();

        using HttpClient http = CreateHttpClient(effectiveUrl);

        JsonElement pubJson = await http.GetFromJsonAsync<JsonElement>("/api/authority/public-key", ct);
        string serverPubBase64 = pubJson.GetProperty("PublicKeySpkiBase64").GetString()
            ?? throw new InvalidOperationException("Otorite açık anahtarı alınamadı.");

        if (!string.IsNullOrWhiteSpace(_pinnedAuthorityPublicKey) &&
            !string.Equals(_pinnedAuthorityPublicKey, serverPubBase64, StringComparison.Ordinal))
        {
            throw new CryptographicException("Otorite açık anahtarı sabitlenen (pinned) anahtarla uyuşmuyor.");
        }

        JsonElement challengeJson = await http.GetFromJsonAsync<JsonElement>("/api/client/challenge", ct);
        string nonce = challengeJson.GetProperty("ChallengeNonceBase64").GetString()
            ?? throw new InvalidOperationException("Sunucu challenge nonce değeri boş.");

        byte[] sigBytes = _tpm.SignChallenge(LicenseCryptoEngine.BuildChallengeBytes(nonce, normalizedKey, _hwid.Hwid));
        var req = new ActivationRequest(
            normalizedKey,
            _hwid.Hwid,
            _hwid.MachineName,
            tpmId.Thumbprint,
            tpmId.PublicKeySpkiBase64,
            tpmId.BackingMode,
            nonce,
            Convert.ToBase64String(sigBytes));

        using HttpResponseMessage resp = await http.PostAsJsonAsync("/api/client/activate", req, JsonOpts, ct);
        string raw = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Lisans aktivasyonu reddedildi ({(int)resp.StatusCode}): {raw}");
        }

        ActivationResponse act = JsonSerializer.Deserialize<ActivationResponse>(raw, JsonOpts)
            ?? throw new InvalidOperationException("Aktivasyon yanıtı ayrıştırılamadı.");

        if (!string.IsNullOrWhiteSpace(_pinnedAuthorityPublicKey) &&
            !string.Equals(_pinnedAuthorityPublicKey, act.AuthorityPublicKeySpkiBase64, StringComparison.Ordinal))
        {
            throw new CryptographicException("Aktivasyon yanıtındaki otorite anahtarı uyuşmuyor.");
        }

        using var authPub = ECDsa.Create();
        authPub.ImportSubjectPublicKeyInfo(Convert.FromBase64String(act.AuthorityPublicKeySpkiBase64), out _);
        LicenseCryptoEngine.UnsealWithTpm(act.Envelope, _tpm, _hwid.Hwid, authPub);

        string targetPath = _licenseFilePath ?? DefaultLicenseFile;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(targetPath))!);
        var stored = new StoredLicenseFile(act.Envelope, act.AuthorityPublicKeySpkiBase64, normalizedKey);
        await File.WriteAllTextAsync(targetPath, JsonSerializer.Serialize(stored, JsonOpts), ct);

        lock (_sync)
        {
            _licenseFilePath = targetPath;
            _authServerUrl = effectiveUrl;
            _blockedByKillSwitch = false;
            _killSwitchMessage = null;
            _lastVerifiedUtc = DateTime.UtcNow;
            return EvaluateLocked();
        }
    }

    public async Task<LicenseRuntimeState> VerifyHeartbeatAsync(string? serverUrl = null, CancellationToken ct = default)
    {
        StoredLicenseFile stored;
        string targetPath;
        lock (_sync)
        {
            targetPath = _licenseFilePath ?? DefaultLicenseFile;
            if (!File.Exists(targetPath))
            {
                throw new InvalidOperationException("Doğrulama için aktif bir mühürlü lisans dosyası bulunamadı.");
            }
            stored = JsonSerializer.Deserialize<StoredLicenseFile>(File.ReadAllText(targetPath), JsonOpts)
                ?? throw new InvalidOperationException("Lisans dosyası okunamadı.");
        }

        string effectiveUrl = string.IsNullOrWhiteSpace(serverUrl) ? _authServerUrl : serverUrl.TrimEnd('/');
        TpmDeviceIdentity tpmId = _tpm.GetIdentity();

        using HttpClient http = CreateHttpClient(effectiveUrl);
        JsonElement challengeJson = await http.GetFromJsonAsync<JsonElement>("/api/client/challenge", ct);
        string nonce = challengeJson.GetProperty("ChallengeNonceBase64").GetString()
            ?? throw new InvalidOperationException("Challenge nonce alınamadı.");

        byte[] sigBytes = _tpm.SignChallenge(LicenseCryptoEngine.BuildChallengeBytes(nonce, stored.LicenseKey, _hwid.Hwid));
        var hbReq = new HeartbeatRequest(stored.LicenseKey, _hwid.Hwid, tpmId.Thumbprint, nonce, Convert.ToBase64String(sigBytes));

        using HttpResponseMessage resp = await http.PostAsJsonAsync("/api/client/heartbeat", hbReq, JsonOpts, ct);
        string raw = await resp.Content.ReadAsStringAsync(ct);
        HeartbeatResponse hb = JsonSerializer.Deserialize<HeartbeatResponse>(raw, JsonOpts)
            ?? throw new InvalidOperationException($"Heartbeat yanıtı ayrıştırılamadı: {raw}");

        string authKeyB64 = _pinnedAuthorityPublicKey ?? stored.AuthorityPublicKeySpkiBase64;
        using var authPub = ECDsa.Create();
        authPub.ImportSubjectPublicKeyInfo(Convert.FromBase64String(authKeyB64), out _);
        if (!LicenseCryptoEngine.VerifyHeartbeatLeaseSignature(hb, authPub))
        {
            throw new CryptographicException("Heartbeat yanıtının ECDSA P-256 otorite imzası geçersiz.");
        }

        lock (_sync)
        {
            _authServerUrl = effectiveUrl;
            _blockedByKillSwitch = !hb.Allowed;
            _killSwitchMessage = hb.Allowed ? null : hb.Message;
            _lastVerifiedUtc = hb.ServerUtc;
            return EvaluateLocked();
        }
    }

    private LicenseRuntimeState EvaluateLocked()
    {
        TpmDeviceIdentity tpmId = _tpm.GetIdentity();
        bool hasFile = _licenseFilePath is not null && File.Exists(_licenseFilePath);

        if (!hasFile)
        {
            return new LicenseRuntimeState(
                Enforced: _requireLicense,
                HasLicenseFile: false,
                Allowed: !_requireLicense,
                BlockedByKillSwitch: false,
                StatusText: _requireLicense ? "Lisans Gerekli" : "Deneme Modu",
                Message: _requireLicense
                    ? "Mühürlü TPM 2.0 lisansı bulunamadı. Kullanım için Meridian Auth üzerinden aktivasyon gereklidir."
                    : "Lisans dosyası yok; ERP yerel deneme modunda çalışıyor.",
                DeviceHwid: _hwid,
                DeviceTpm: tpmId,
                LicenseKey: null,
                CustomerName: null,
                TaxIdVkn: null,
                MaxUsers: null,
                MaxWarehouses: null,
                AllowedModules: [],
                ExpiresAtUtc: null,
                LastVerifiedUtc: _lastVerifiedUtc);
        }

        try
        {
            StoredLicenseFile stored = JsonSerializer.Deserialize<StoredLicenseFile>(File.ReadAllText(_licenseFilePath!), JsonOpts)
                ?? throw new CryptographicException("Mühürlü lisans dosyası geçersiz.");

            string authPubB64 = _pinnedAuthorityPublicKey ?? stored.AuthorityPublicKeySpkiBase64;
            using var authPub = ECDsa.Create();
            authPub.ImportSubjectPublicKeyInfo(Convert.FromBase64String(authPubB64), out _);

            LicensePayload payload = LicenseCryptoEngine.UnsealWithTpm(stored.Envelope, _tpm, _hwid.Hwid, authPub);

            if (_blockedByKillSwitch)
            {
                return new LicenseRuntimeState(
                    Enforced: true,
                    HasLicenseFile: true,
                    Allowed: false,
                    BlockedByKillSwitch: true,
                    StatusText: "Kill-Switch Engeli",
                    Message: _killSwitchMessage ?? "Lisans otorite tarafından askıya alındı veya iptal edildi.",
                    DeviceHwid: _hwid,
                    DeviceTpm: tpmId,
                    LicenseKey: payload.LicenseKey,
                    CustomerName: payload.CustomerName,
                    TaxIdVkn: payload.TaxIdVkn,
                    MaxUsers: payload.MaxUsers,
                    MaxWarehouses: payload.MaxWarehouses,
                    AllowedModules: payload.AllowedModules,
                    ExpiresAtUtc: payload.ExpiresAtUtc,
                    LastVerifiedUtc: _lastVerifiedUtc);
            }

            return new LicenseRuntimeState(
                Enforced: true,
                HasLicenseFile: true,
                Allowed: true,
                BlockedByKillSwitch: false,
                StatusText: $"Aktif ({tpmId.BackingMode})",
                Message: $"AES-256-GCM zarfı {tpmId.BackingMode} + HWID üzerinde doğrulandı.",
                DeviceHwid: _hwid,
                DeviceTpm: tpmId,
                LicenseKey: payload.LicenseKey,
                CustomerName: payload.CustomerName,
                TaxIdVkn: payload.TaxIdVkn,
                MaxUsers: payload.MaxUsers,
                MaxWarehouses: payload.MaxWarehouses,
                AllowedModules: payload.AllowedModules,
                ExpiresAtUtc: payload.ExpiresAtUtc,
                LastVerifiedUtc: _lastVerifiedUtc ?? payload.IssuedAtUtc);
        }
        catch (Exception ex)
        {
            return new LicenseRuntimeState(
                Enforced: true,
                HasLicenseFile: true,
                Allowed: false,
                BlockedByKillSwitch: false,
                StatusText: "Donanım/Zarf Hatası",
                Message: $"Lisans doğrulama hatası: {ex.Message}",
                DeviceHwid: _hwid,
                DeviceTpm: tpmId,
                LicenseKey: null,
                CustomerName: null,
                TaxIdVkn: null,
                MaxUsers: null,
                MaxWarehouses: null,
                AllowedModules: [],
                ExpiresAtUtc: null,
                LastVerifiedUtc: _lastVerifiedUtc);
        }
    }

    private HttpClient CreateHttpClient(string baseUrl)
    {
        HttpClient client = _httpHandler is not null
            ? new HttpClient(_httpHandler, disposeHandler: false)
            : new HttpClient();
        client.BaseAddress = new Uri(baseUrl);
        client.Timeout = TimeSpan.FromSeconds(10);
        return client;
    }

    public void Dispose()
    {
        if (_ownsTpm)
        {
            _tpm.Dispose();
        }
    }
}
