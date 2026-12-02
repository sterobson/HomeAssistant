using Azure;
using Azure.Data.Tables;
using HomeAssistant.Shared.Energy;
using System.Globalization;
using System.Text.Json;

namespace HomeAssistant.Functions.Services;

/// <summary>
/// The daily battery health rows (table <c>batteryhealthdays</c>: partition = house, row = the local date
/// 'yyyy-MM-dd', so rows sort by day), kept indefinitely (owner, 2026-12-02: the point is the long trend). A row is
/// replaced whenever the NetDaemon app works its day out again (the recorder's exact figures replace the ones made from
/// stored history). The day's capacity samples are one JSON column: a day has a handful.
/// </summary>
public class BatteryHealthStorageService
{
    private const string TableName = "batteryhealthdays";

    private readonly TableClient _tableClient;

    public BatteryHealthStorageService(string connectionString)
    {
        TableServiceClient serviceClient = new(connectionString);
        _tableClient = serviceClient.GetTableClient(TableName);
        _tableClient.CreateIfNotExists();
    }

    /// <summary>Stores the day, replacing any row already held for that house and date.</summary>
    public Task UpsertAsync(string houseId, BatteryHealthDayDto day) =>
        _tableClient.UpsertEntityAsync(ToRecord(houseId, day), TableUpdateMode.Replace);

    /// <summary>Every stored day of the house, oldest first. With <paramref name="indexOnly"/> the samples are left out.</summary>
    public async Task<List<BatteryHealthDayDto>> GetAllAsync(string houseId, bool indexOnly)
    {
        string escaped = houseId.Replace("'", "''");
        List<BatteryHealthDayDto> days = [];
        await foreach (BatteryHealthDayRecord record in _tableClient.QueryAsync<BatteryHealthDayRecord>(filter: $"PartitionKey eq '{escaped}'"))
        {
            days.Add(ToDto(record, indexOnly));
        }

        return [.. days.OrderBy(d => d.Date, StringComparer.Ordinal)];
    }

    internal static BatteryHealthDayRecord ToRecord(string houseId, BatteryHealthDayDto day) => new()
    {
        PartitionKey = houseId,
        RowKey = day.Date,
        ChargedKwh = day.ChargedKwh,
        DischargedKwh = day.DischargedKwh,
        FullCycles = day.FullCycles,
        CapacityKwh = day.CapacityKwh,
        SocStartPercent = day.SocStartPercent,
        SocEndPercent = day.SocEndPercent,
        Source = day.Source,
        LifetimeChargedKwh = day.LifetimeChargedKwh,
        LifetimeDischargedKwh = day.LifetimeDischargedKwh,
        InverterStateOfHealthPercent = day.InverterStateOfHealthPercent,
        SamplesJson = JsonSerializer.Serialize(day.Samples, JsonConfiguration.CreateOptions()),
        MadeAt = day.MadeAt
    };

    internal static BatteryHealthDayDto ToDto(BatteryHealthDayRecord record, bool indexOnly) => new()
    {
        Date = record.RowKey,
        ChargedKwh = record.ChargedKwh,
        DischargedKwh = record.DischargedKwh,
        FullCycles = record.FullCycles,
        CapacityKwh = record.CapacityKwh,
        SocStartPercent = record.SocStartPercent,
        SocEndPercent = record.SocEndPercent,
        Source = record.Source,
        LifetimeChargedKwh = record.LifetimeChargedKwh,
        LifetimeDischargedKwh = record.LifetimeDischargedKwh,
        InverterStateOfHealthPercent = record.InverterStateOfHealthPercent,
        Samples = indexOnly ? [] : JsonSerializer.Deserialize<List<CapacitySampleDto>>(record.SamplesJson, JsonConfiguration.CreateOptions()) ?? [],
        MadeAt = record.MadeAt
    };

    internal static bool IsDate(string? value) =>
        value != null && DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
}

public class BatteryHealthDayRecord : ITableEntity
{
    public string PartitionKey { get; set; } = string.Empty;
    public string RowKey { get; set; } = string.Empty;
    public DateTimeOffset? Timestamp { get; set; }
    public ETag ETag { get; set; }

    public double ChargedKwh { get; set; }
    public double DischargedKwh { get; set; }
    public double FullCycles { get; set; }
    public double CapacityKwh { get; set; }
    public double? SocStartPercent { get; set; }
    public double? SocEndPercent { get; set; }
    public string Source { get; set; } = "recorder";
    public double? LifetimeChargedKwh { get; set; }
    public double? LifetimeDischargedKwh { get; set; }
    public double? InverterStateOfHealthPercent { get; set; }

    /// <summary>The day's capacity samples as JSON (<see cref="CapacitySampleDto"/> list).</summary>
    public string SamplesJson { get; set; } = "[]";

    /// <summary>ISO 8601 UTC, when the NetDaemon app worked the row out.</summary>
    public string MadeAt { get; set; } = string.Empty;
}
