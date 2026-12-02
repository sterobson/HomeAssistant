using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace HomeAssistant.Services.Notifications;

/// <summary>Which notifications have been sent, by key and when, so none is ever sent twice, restarts included, and the hourly cap can count.</summary>
public interface INotificationSentStore
{
    /// <summary>Every key sent in the last <see cref="NotificationSentStore.KeepFor"/>, with when. A snapshot: never changes under the reader.</summary>
    IReadOnlyDictionary<string, DateTimeOffset> Sent { get; }

    Task MarkSentAsync(string key, DateTimeOffset at, IReadOnlyList<string>? alsoKeys = null);
}

/// <summary>
/// Keeps the sent keys in <c>notifications-sent.json</c> in the local cache folder, which the Supervisor keeps across
/// the frequent over-the-air restarts, and in memory while running. A lost file (a new cache folder) means the next
/// check sends again what is still true, once: the events still ahead and today's predictions, never the past, because
/// every decision is about the future. Keys older than <see cref="KeepFor"/> are dropped when it is written.
/// </summary>
internal class NotificationSentStore : INotificationSentStore
{
    public const string FileName = "notifications-sent.json";

    public static readonly TimeSpan KeepFor = TimeSpan.FromDays(30);

    private static readonly JsonSerializerOptions _jsonOptions = new() { WriteIndented = true };

    private readonly string? _path;
    private readonly ILogger<NotificationSentStore> _logger;
    private readonly object _gate = new();
    private Dictionary<string, DateTimeOffset> _sent = new(StringComparer.Ordinal);

    public NotificationSentStore(ILogger<NotificationSentStore> logger)
        : this(logger, Path.Combine(LocalStorageFolder.Resolve(), FileName))
    {
    }

    /// <summary>For tests: <paramref name="path"/> null keeps nothing on disk.</summary>
    internal NotificationSentStore(ILogger<NotificationSentStore> logger, string? path)
    {
        _logger = logger;
        _path = path;
        Load();
    }

    public IReadOnlyDictionary<string, DateTimeOffset> Sent
    {
        get
        {
            lock (_gate)
            {
                return _sent;
            }
        }
    }

    public async Task MarkSentAsync(string key, DateTimeOffset at, IReadOnlyList<string>? alsoKeys = null)
    {
        string? json;
        lock (_gate)
        {
            // Replaced, never changed in place: a reader holding the old snapshot is not disturbed.
            Dictionary<string, DateTimeOffset> next = new(_sent, StringComparer.Ordinal) { [key] = at };
            foreach (string also in alsoKeys ?? [])
            {
                next[also] = at;
            }

            foreach (string old in next.Where(kv => at - kv.Value > KeepFor).Select(kv => kv.Key).ToList())
            {
                next.Remove(old);
            }

            _sent = next;
            json = _path == null ? null : JsonSerializer.Serialize(_sent, _jsonOptions);
        }

        if (json != null)
        {
            try
            {
                await File.WriteAllTextAsync(_path!, json);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not save which notifications have been sent; a restart may send one again");
            }
        }
    }

    private void Load()
    {
        if (_path == null || !File.Exists(_path))
        {
            return;
        }

        try
        {
            Dictionary<string, DateTimeOffset>? loaded = JsonSerializer.Deserialize<Dictionary<string, DateTimeOffset>>(File.ReadAllText(_path));
            if (loaded != null)
            {
                _sent = new Dictionary<string, DateTimeOffset>(loaded, StringComparer.Ordinal);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read {Path}: treating no notification as sent", _path);
        }
    }
}
