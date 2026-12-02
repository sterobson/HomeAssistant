using HomeAssistant.Shared;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace HomeAssistant.Services.Notifications;

/// <summary>
/// What each hour of Axle events exported and earned, by the hourly energy history (owner, 2026-12-02), so an event's result
/// can be told once the hours it touched are all in. Kept in <c>vpp-hours.json</c> in the local cache folder for a week.
/// </summary>
internal interface IVppHourLedger
{
    void Record(DateTimeOffset hourStartUtc, double exportKwh, double earningsPence);

    /// <summary>The totals over [from, to) if every hour it touches is recorded, else null.</summary>
    (double ExportKwh, double EarningsPence)? Total(DateTimeOffset from, DateTimeOffset to);
}

internal sealed class VppHourLedger : IVppHourLedger
{
    public const string FileName = "vpp-hours.json";

    public static readonly TimeSpan KeepFor = TimeSpan.FromDays(7);

    private static readonly JsonSerializerOptions _jsonOptions = new() { WriteIndented = true };

    private readonly string? _path;
    private readonly ILogger? _logger;
    private readonly object _gate = new();
    private Dictionary<string, double[]> _hours = new(StringComparer.Ordinal);

    public VppHourLedger(ILogger<VppHourLedger> logger) : this(logger, Path.Combine(LocalStorageFolder.Resolve(), FileName))
    {
    }

    /// <summary>For tests: <paramref name="path"/> null keeps nothing on disk.</summary>
    internal VppHourLedger(ILogger? logger, string? path)
    {
        _logger = logger;
        _path = path;
        if (path != null && File.Exists(path))
        {
            try
            {
                _hours = JsonSerializer.Deserialize<Dictionary<string, double[]>>(File.ReadAllText(path)) ?? [];
            }
            catch (Exception ex)
            {
                logger?.LogWarning(ex, "Could not read {Path}: starting with no VPP hours", path);
            }
        }
    }

    private static string Key(DateTimeOffset hour) => hour.UtcDateTime.ToString("yyyyMMddHH", System.Globalization.CultureInfo.InvariantCulture);

    public void Record(DateTimeOffset hourStartUtc, double exportKwh, double earningsPence)
    {
        string? json = null;
        lock (_gate)
        {
            _hours[Key(hourStartUtc)] = [exportKwh, earningsPence];
            string oldest = Key(hourStartUtc - KeepFor);
            foreach (string old in _hours.Keys.Where(k => string.CompareOrdinal(k, oldest) < 0).ToList())
            {
                _hours.Remove(old);
            }

            if (_path != null)
            {
                json = JsonSerializer.Serialize(_hours, _jsonOptions);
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
                _logger?.LogWarning(ex, "Could not save the VPP hours");
            }
        }
    }

    public (double ExportKwh, double EarningsPence)? Total(DateTimeOffset from, DateTimeOffset to)
    {
        DateTimeOffset hour = new(from.UtcDateTime.Year, from.UtcDateTime.Month, from.UtcDateTime.Day, from.UtcDateTime.Hour, 0, 0, TimeSpan.Zero);
        double kwh = 0;
        double pence = 0;
        lock (_gate)
        {
            for (; hour < to; hour = hour.AddHours(1))
            {
                if (!_hours.TryGetValue(Key(hour), out double[]? values))
                {
                    return null;
                }

                kwh += values[0];
                pence += values[1];
            }
        }

        return (kwh, pence);
    }
}

/// <summary>One cell's recent daily readings (percent, null when unavailable), oldest first.</summary>
public record DeviceLevelHistory(string EntityId, string Name, IReadOnlyList<double?> Days);

/// <summary>The replaceable cells' daily levels, kept for a few days so "low two days running" can be told (owner, 2026-12-02).</summary>
internal interface IDeviceBatteryLevels
{
    /// <summary>Called by the daily push with that day's readings. A second call for the same day replaces the first.</summary>
    void Record(DateOnly dayUtc, IReadOnlyList<DeviceBatteryReadingDto> readings);

    IReadOnlyList<DeviceLevelHistory> History();
}

internal sealed class DeviceBatteryLevelStore : IDeviceBatteryLevels
{
    public const string FileName = "device-battery-levels.json";

    private const int KeepDays = 4;

    private static readonly JsonSerializerOptions _jsonOptions = new() { WriteIndented = true };

    private readonly string? _path;
    private readonly ILogger? _logger;
    private readonly object _gate = new();

    // entity id -> (name, day -> percent)
    private Dictionary<string, StoredDevice> _devices = new(StringComparer.OrdinalIgnoreCase);

    public sealed class StoredDevice
    {
        public string Name { get; set; } = string.Empty;

        public SortedDictionary<string, double?> Days { get; set; } = [];
    }

    public DeviceBatteryLevelStore(ILogger<DeviceBatteryLevelStore> logger) : this(logger, Path.Combine(LocalStorageFolder.Resolve(), FileName))
    {
    }

    /// <summary>For tests: <paramref name="path"/> null keeps nothing on disk.</summary>
    internal DeviceBatteryLevelStore(ILogger? logger, string? path)
    {
        _logger = logger;
        _path = path;
        if (path != null && File.Exists(path))
        {
            try
            {
                _devices = new Dictionary<string, StoredDevice>(
                    JsonSerializer.Deserialize<Dictionary<string, StoredDevice>>(File.ReadAllText(path)) ?? [], StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception ex)
            {
                logger?.LogWarning(ex, "Could not read {Path}: starting with no device battery history", path);
            }
        }
    }

    public void Record(DateOnly dayUtc, IReadOnlyList<DeviceBatteryReadingDto> readings)
    {
        string day = dayUtc.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        string cutoff = dayUtc.AddDays(1 - KeepDays).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        string? json = null;
        lock (_gate)
        {
            foreach (DeviceBatteryReadingDto reading in readings)
            {
                if (!_devices.TryGetValue(reading.EntityId, out StoredDevice? device))
                {
                    device = new StoredDevice();
                    _devices[reading.EntityId] = device;
                }

                device.Name = string.IsNullOrWhiteSpace(reading.Name) ? reading.EntityId : reading.Name;
                device.Days[day] = reading.IsAvailable ? reading.Percent : null;
                foreach (string old in device.Days.Keys.Where(d => string.CompareOrdinal(d, cutoff) < 0).ToList())
                {
                    device.Days.Remove(old);
                }
            }

            if (_path != null)
            {
                json = JsonSerializer.Serialize(_devices, _jsonOptions);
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
                _logger?.LogWarning(ex, "Could not save the device battery history");
            }
        }
    }

    public IReadOnlyList<DeviceLevelHistory> History()
    {
        lock (_gate)
        {
            return [.. _devices.Select(kv => new DeviceLevelHistory(kv.Key, kv.Value.Name, [.. kv.Value.Days.Values]))];
        }
    }
}

/// <summary>Which cells to tell the owner about.</summary>
internal static class LowBatteryRule
{
    /// <summary>
    /// A cell is low when its last two daily readings are both at or under <see cref="NotificationDecider.LowBatteryPercent"/>
    /// (one low reading is often a glitch), and stays on the list, once alerted, until it is over
    /// <see cref="NotificationDecider.LowBatteryRecoveredPercent"/>, so a reading that wobbles does not alert again.
    /// <paramref name="wasListed"/> says whether the cell was on the list last time.
    /// </summary>
    public static List<LowBattery> Find(IReadOnlyList<DeviceLevelHistory> histories, Func<string, bool> wasListed)
    {
        List<LowBattery> low = [];
        foreach (DeviceLevelHistory history in histories)
        {
            if (history.Days.Count == 0 || history.Days[^1] is not double latest)
            {
                continue;
            }

            bool twoLow = history.Days.Count >= 2 && history.Days[^2] is double previous && previous <= NotificationDecider.LowBatteryPercent
                && latest <= NotificationDecider.LowBatteryPercent;
            bool stillLow = wasListed(history.EntityId) && latest <= NotificationDecider.LowBatteryRecoveredPercent;
            if (twoLow || stillLow)
            {
                low.Add(new LowBattery(history.EntityId, history.Name, latest));
            }
        }

        return [.. low.OrderBy(b => b.Name, StringComparer.OrdinalIgnoreCase)];
    }
}
