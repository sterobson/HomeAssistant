using HomeAssistant.Shared.Energy;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HomeAssistant.Services.Energy.Vpp;

public interface IAxleTokenProvider
{
    /// <summary>The token to send to Axle: the one set from the website if there is one, otherwise the config file's.</summary>
    string? Token { get; }

    /// <summary>"web", "settings" or "none".</summary>
    string Source { get; }

    /// <summary>The <see cref="AxleTokenDto.SetAt"/> of the last website token applied or removed.</summary>
    string? AppliedSetAt { get; }

    /// <summary>The app's public key, base64 SubjectPublicKeyInfo, which the website encrypts a token to.</summary>
    string PublicKey { get; }

    /// <summary>Applies a token from the website (an empty one removes it). False, with the reason, if it cannot be decrypted.</summary>
    bool Apply(AxleTokenDto token, out string? error);
}

/// <summary>
/// The Axle token entered on the website (owner, 2026-12-01: some owners cannot reach their Home Assistant to edit a
/// config file). The website encrypts it with this app's RSA public key, so only this app can read it; it is kept with
/// the private key in <c>axle.json</c> in the local cache folder (on the add-on, <c>/data/HomeAssistant</c>, which
/// survives restarts and updates) and in memory, and used in preference to <c>Axle.Token</c> in the config file. If the
/// cache folder is lost, a new key is made and the token must be entered again.
/// </summary>
public class AxleTokenStore : IAxleTokenProvider
{
    private const string FileName = "axle.json";

    private static readonly JsonSerializerOptions _jsonOptions = new() { WriteIndented = true };

    private readonly AxleConfiguration _configuration;
    private readonly ILogger<AxleTokenStore> _logger;
    private readonly string? _path;
    private readonly RSA _rsa;
    private readonly object _lock = new();
    private StoredAxle _stored;

    public AxleTokenStore(AxleConfiguration configuration, ILogger<AxleTokenStore> logger)
        : this(configuration, logger, Path.Combine(LocalStorageFolder.Resolve(), FileName))
    {
    }

    /// <summary>For tests: <paramref name="path"/> null keeps nothing on disk.</summary>
    internal AxleTokenStore(AxleConfiguration configuration, ILogger<AxleTokenStore> logger, string? path)
    {
        _configuration = configuration;
        _logger = logger;
        _path = path;
        _stored = Load();
        _rsa = RSA.Create();

        if (_stored.PrivateKey != null)
        {
            try
            {
                _rsa.ImportPkcs8PrivateKey(Convert.FromBase64String(_stored.PrivateKey), out _);
            }
            catch (CryptographicException ex)
            {
                _logger.LogWarning(ex, "The Axle key in {Path} could not be read; making a new one (a token set from the website must be entered again)", _path);
                _stored = new StoredAxle();
            }
        }

        if (_stored.PrivateKey == null)
        {
            _rsa.Dispose();
            // 4096 bits: RSA-OAEP with SHA-256 then carries up to 446 bytes, room for a long token (2048 bits takes only
            // 190, and Axle's token format is not documented).
            _rsa = RSA.Create(4096);
            _stored.PrivateKey = Convert.ToBase64String(_rsa.ExportPkcs8PrivateKey());
            Save();
        }

        PublicKey = Convert.ToBase64String(_rsa.ExportSubjectPublicKeyInfo());
    }

    public string PublicKey { get; }

    public string? Token
    {
        get
        {
            string? web = _stored.WebToken;
            return !string.IsNullOrWhiteSpace(web) ? web : (string.IsNullOrWhiteSpace(_configuration.Token) ? null : _configuration.Token);
        }
    }

    public string Source =>
        !string.IsNullOrWhiteSpace(_stored.WebToken) ? "web" : (string.IsNullOrWhiteSpace(_configuration.Token) ? "none" : "settings");

    public string? AppliedSetAt => _stored.WebTokenSetAt;

    public bool Apply(AxleTokenDto token, out string? error)
    {
        error = null;
        string? plain = null;
        if (!string.IsNullOrEmpty(token.EncryptedToken))
        {
            try
            {
                byte[] decrypted = _rsa.Decrypt(Convert.FromBase64String(token.EncryptedToken), RSAEncryptionPadding.OaepSHA256);
                plain = Encoding.UTF8.GetString(decrypted).Trim();
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException)
            {
                error = "The token entered on the website could not be decrypted (it may have been encrypted for an older key): enter it again";
            }
        }

        lock (_lock)
        {
            // Applied either way, so the website stops showing it as waiting; a failure is reported instead.
            _stored = new StoredAxle
            {
                PrivateKey = _stored.PrivateKey,
                WebToken = error == null ? plain : _stored.WebToken,
                WebTokenSetAt = token.SetAt
            };
            Save();
        }

        if (error == null)
        {
            _logger.LogInformation(plain == null ? "Axle token set from the website removed" : "Axle token set from the website");
        }

        return error == null;
    }

    private StoredAxle Load()
    {
        if (_path == null || !File.Exists(_path))
        {
            return new StoredAxle();
        }

        try
        {
            return JsonSerializer.Deserialize<StoredAxle>(File.ReadAllText(_path)) ?? new StoredAxle();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read {Path}", _path);
            return new StoredAxle();
        }
    }

    private void Save()
    {
        if (_path == null)
        {
            return;
        }

        try
        {
            File.WriteAllText(_path, JsonSerializer.Serialize(_stored, _jsonOptions));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not write {Path}", _path);
        }
    }

    private sealed class StoredAxle
    {
        public string? PrivateKey { get; set; }

        public string? WebToken { get; set; }

        public string? WebTokenSetAt { get; set; }
    }
}
