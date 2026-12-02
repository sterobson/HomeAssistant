using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace HomeAssistant.Services.Notifications;

/// <summary>
/// When each ongoing condition began (owner, 2026-12-02). A notification that lasts (the inverter ignoring commands, a silent
/// thermometer) must be one alert for the whole outage and a new one for the next, so each outage gets an identity: the time
/// it was first seen. A condition is seen continuously while it is reported on every check; one not reported for longer than
/// <see cref="Grace"/> has ended, and the next sighting is a new outage. The grace is longer than an over-the-air restart,
/// and the ledger is saved to <c>notification-episodes.json</c>, so a restart in the middle of an outage keeps its identity.
/// Keys are <c>type|entity</c>.
/// </summary>
internal sealed class EpisodeLedger
{
    public const string FileName = "notification-episodes.json";

    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(15);

    /// <summary>A condition not seen for this long is forgotten altogether.</summary>
    public static readonly TimeSpan ForgetAfter = TimeSpan.FromDays(7);

    private static readonly JsonSerializerOptions _jsonOptions = new() { WriteIndented = true };

    private readonly string? _path;
    private readonly ILogger? _logger;
    private readonly object _gate = new();
    private Dictionary<string, Streak> _streaks = new(StringComparer.Ordinal);

    private sealed record Streak(DateTimeOffset Start, DateTimeOffset LastSeen);

    public EpisodeLedger(ILogger<EpisodeLedger> logger)
        : this(logger, Path.Combine(LocalStorageFolder.Resolve(), FileName))
    {
    }

    /// <summary>For tests: <paramref name="path"/> null keeps nothing on disk.</summary>
    internal EpisodeLedger(ILogger? logger, string? path)
    {
        _logger = logger;
        _path = path;
        Load();
    }

    /// <summary>
    /// Records that exactly <paramref name="activeKeys"/> are happening at <paramref name="now"/> and returns when each
    /// current outage began.
    /// </summary>
    public IReadOnlyDictionary<string, DateTimeOffset> Update(IReadOnlyCollection<string> activeKeys, DateTimeOffset now)
    {
        Dictionary<string, DateTimeOffset> starts = new(StringComparer.Ordinal);
        string? json = null;
        lock (_gate)
        {
            bool changed = false;
            foreach (string key in activeKeys)
            {
                if (!_streaks.TryGetValue(key, out Streak? streak) || now - streak.LastSeen > Grace)
                {
                    streak = new Streak(now, now);
                    changed = true;
                }

                _streaks[key] = streak with { LastSeen = now };
                starts[key] = streak.Start;
                changed = true;
            }

            foreach (string old in _streaks.Where(kv => now - kv.Value.LastSeen > ForgetAfter).Select(kv => kv.Key).ToList())
            {
                _streaks.Remove(old);
                changed = true;
            }

            if (changed && _path != null)
            {
                json = JsonSerializer.Serialize(_streaks.ToDictionary(kv => kv.Key, kv => new[] { kv.Value.Start, kv.Value.LastSeen }), _jsonOptions);
            }
        }

        if (json != null)
        {
            try
            {
                File.WriteAllText(_path!, json);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Could not save when notification conditions began; a restart in the middle of one may repeat its alert");
            }
        }

        return starts;
    }

    /// <summary>Whether the condition was being reported within the grace period before <paramref name="now"/>.</summary>
    public bool WasActive(string key, DateTimeOffset now)
    {
        lock (_gate)
        {
            return _streaks.TryGetValue(key, out Streak? streak) && now - streak.LastSeen <= Grace;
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
            Dictionary<string, DateTimeOffset[]>? loaded = JsonSerializer.Deserialize<Dictionary<string, DateTimeOffset[]>>(File.ReadAllText(_path));
            if (loaded != null)
            {
                _streaks = loaded.Where(kv => kv.Value.Length == 2)
                    .ToDictionary(kv => kv.Key, kv => new Streak(kv.Value[0], kv.Value[1]), StringComparer.Ordinal);
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Could not read {Path}: treating no notification condition as ongoing", _path);
        }
    }
}
