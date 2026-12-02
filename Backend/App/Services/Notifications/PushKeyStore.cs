using System.IO;
using System.Text.Json;
using System.Threading.Tasks;

namespace HomeAssistant.Services.Notifications;

public interface IPushSendKeyProvider
{
    /// <summary>The key to send in <c>X-Push-Send-Key</c>: <c>Push:SendKey</c> from the config file if there is one, otherwise the one the Functions app delivered, otherwise null.</summary>
    string? Key { get; }

    /// <summary>"settings" (the config file's override), "web" (delivered by the Functions app) or "none".</summary>
    string Source { get; }

    /// <summary>Raised after the key or its source changed, so the status the app reports can say so.</summary>
    event Func<Task>? Changed;
}

/// <summary>
/// This house's push send key (owner, 2026-12-02: some owners cannot reach their Home Assistant to edit a config file, and a
/// key shared by every house would let any one host push to all of them). The Functions app derives it from its master
/// secret and the house ID and hands it over encrypted to this app's public key (<see cref="PushKeyService"/> fetches and
/// decrypts it); it is kept in memory and in <c>push-key.json</c> in the local cache folder (on the add-on,
/// <c>/data/HomeAssistant</c>), never in a log. <c>Push:SendKey</c> in <c>appsettings.secrets.*</c> still wins when set: it is
/// an override, and must then be this house's key, not the master.
/// </summary>
public class PushKeyStore : IPushSendKeyProvider
{
    private const string FileName = "push-key.json";

    private static readonly JsonSerializerOptions _jsonOptions = new() { WriteIndented = true };

    private readonly PushConfiguration _configuration;
    private readonly ILogger<PushKeyStore> _logger;
    private readonly string? _path;
    private string? _webKey;

    public PushKeyStore(PushConfiguration configuration, ILogger<PushKeyStore> logger)
        : this(configuration, logger, Path.Combine(LocalStorageFolder.Resolve(), FileName))
    {
    }

    /// <summary>For tests: <paramref name="path"/> null keeps nothing on disk.</summary>
    internal PushKeyStore(PushConfiguration configuration, ILogger<PushKeyStore> logger, string? path)
    {
        _configuration = configuration;
        _logger = logger;
        _path = path;
        _webKey = Load();
    }

    public event Func<Task>? Changed;

    public string? Key =>
        !string.IsNullOrWhiteSpace(_configuration.SendKey) ? _configuration.SendKey.Trim() : (string.IsNullOrWhiteSpace(_webKey) ? null : _webKey);

    public string Source =>
        !string.IsNullOrWhiteSpace(_configuration.SendKey) ? "settings" : (string.IsNullOrWhiteSpace(_webKey) ? "none" : "web");

    /// <summary>Keeps the key the Functions app delivered. Returns whether it differs from the one held.</summary>
    public async Task<bool> SetWebKeyAsync(string key)
    {
        key = key.Trim();
        if (key.Length == 0 || key == _webKey)
        {
            return false;
        }

        string previousSource = Source;
        _webKey = key;
        Save();
        _logger.LogInformation("Push send key received from the Functions app");
        if (Source != previousSource && Changed != null)
        {
            await Changed.Invoke();
        }

        return true;
    }

    private string? Load()
    {
        if (_path == null || !File.Exists(_path))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<StoredKey>(File.ReadAllText(_path))?.Key;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read {Path}; the push send key is fetched again", _path);
            return null;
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
            File.WriteAllText(_path, JsonSerializer.Serialize(new StoredKey { Key = _webKey }, _jsonOptions));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not write {Path}", _path);
        }
    }

    private sealed class StoredKey
    {
        public string? Key { get; set; }
    }
}
