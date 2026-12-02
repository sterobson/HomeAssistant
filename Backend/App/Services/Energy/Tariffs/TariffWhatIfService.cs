using HomeAssistant.Services.Energy.Auto;
using HomeAssistant.Shared;
using HomeAssistant.Shared.Energy;
using NetDaemon.HassModel.Entities;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace HomeAssistant.Services.Energy.Tariffs;

public interface ITariffWhatIfApiClient
{
    /// <summary>Sends an answer to the Functions app, which relays it to the page.</summary>
    Task<bool> PostResultAsync(string houseId, TariffWhatIfResultDto result);
}

/// <summary>The Functions app's <c>tariff-whatif/result</c> endpoint.</summary>
public class TariffWhatIfApiClient : ITariffWhatIfApiClient
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly HttpClient _httpClient;
    private readonly ILogger<TariffWhatIfApiClient> _logger;

    public TariffWhatIfApiClient(HttpClient httpClient, ILogger<TariffWhatIfApiClient> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    public async Task<bool> PostResultAsync(string houseId, TariffWhatIfResultDto result)
    {
        try
        {
            StringContent content = new(JsonSerializer.Serialize(result, JsonOptions), Encoding.UTF8, "application/json");
            HttpResponseMessage response = await _httpClient.PostAsync($"/api/tariff-whatif/result?houseId={Uri.EscapeDataString(houseId)}", content);
            response.EnsureSuccessStatusCode();
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not send a tariff what-if result to the Functions app");
            return false;
        }
    }
}

/// <summary>
/// Answers the battery page's "Tariff what-if" (owner, 2026-12-02): what a past month would have cost on another Octopus tariff with
/// the same use. The Functions app relays the request over SignalR (<c>tariff-whatif-request</c>); this reads the month's stored
/// energy history, fetches each tariff's public rates (Octopus's product endpoints; the owner's account API is never called), prices
/// the month two ways (<see cref="TariffPricing.Reprice"/>, <see cref="TariffReplay.Run"/>) and posts what it has after each step. It
/// always answers, with a reason when it cannot. It sends nothing to Home Assistant or the inverter: it only reads, and plans in memory.
/// </summary>
internal class TariffWhatIfService
{
    /// <summary>The battery's charge when the replay starts, as a share of its capacity (or the floor, if higher). The same for every tariff.</summary>
    internal const double StartChargeShare = 0.5;

    private static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(5);
    private static readonly JsonSerializerOptions ReadOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly ISignalRConnectionService _signalR;
    private readonly IAutoPlanService _autoPlans;
    private readonly IOctopusTariffSource _octopus;
    private readonly IEnergyHistoryApiClient _history;
    private readonly IHaContext _ha;
    private readonly ITariffWhatIfApiClient _api;
    private readonly WebSynchronisationConfiguration _configuration;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<TariffWhatIfService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTimeOffset _lastAt = DateTimeOffset.MinValue;
    private bool _initialised;

    public TariffWhatIfService(ISignalRConnectionService signalR, IAutoPlanService autoPlans, IOctopusTariffSource octopus,
        IEnergyHistoryApiClient history, IHaContext ha, ITariffWhatIfApiClient api, WebSynchronisationConfiguration configuration,
        TimeProvider timeProvider, ILogger<TariffWhatIfService> logger)
    {
        _signalR = signalR;
        _autoPlans = autoPlans;
        _octopus = octopus;
        _history = history;
        _ha = ha;
        _api = api;
        _configuration = configuration;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public void Initialize()
    {
        if (_initialised)
        {
            return;
        }

        _initialised = true;
        _signalR.On<JsonElement>("tariff-whatif-request", async data =>
        {
            try
            {
                await HandleAsync(data);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not answer a tariff what-if request");
            }
        });
    }

    internal async Task HandleAsync(JsonElement data)
    {
        TariffWhatIfRequestDto? request = null;
        try
        {
            request = data.Deserialize<TariffWhatIfRequestDto>(ReadOptions);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Ignoring a tariff what-if request that could not be read");
        }

        if (request == null || string.IsNullOrEmpty(request.RequestId) || string.IsNullOrEmpty(_configuration.HouseId))
        {
            return;
        }

        string houseId = _configuration.HouseId;
        async Task Publish(TariffWhatIfResultDto result)
        {
            bool sent = await _api.PostResultAsync(houseId, result);
            _logger.LogInformation("Tariff what-if {RequestId}: {Rows} rows, {Planned} planned, final {Final}; result {Sent}", result.RequestId, result.Tariffs.Count,
                result.Tariffs.Count(t => t.Planned != null), result.Final, sent ? "posted" : "NOT posted");
        }

        _logger.LogInformation("Tariff what-if {RequestId} asked for by the page: {Month}, region {Region}, export {Export}, tariffs {Tariffs}", request.RequestId, request.Month,
            string.IsNullOrEmpty(request.Region) ? "from the house's tariff" : request.Region, request.Export,
            request.Tariffs is { Count: > 0 } ? string.Join(",", request.Tariffs) : "all");
        if (!request.IsValid())
        {
            await Publish(new TariffWhatIfResultDto { RequestId = request.RequestId, Final = true, Error = "That request is outside what the app will price" });
            return;
        }

        if (!await _gate.WaitAsync(0))
        {
            await Publish(new TariffWhatIfResultDto { RequestId = request.RequestId, Final = true, Retry = true, Error = "Another tariff what-if is still being worked out" });
            return;
        }

        try
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            if (now - _lastAt < MinInterval)
            {
                await Publish(new TariffWhatIfResultDto { RequestId = request.RequestId, Final = true, Retry = true, Error = "Too soon after the last tariff what-if" });
                return;
            }

            _lastAt = now;
            await AnswerAsync(request, Publish, houseId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not price the tariff what-if");
            await Publish(new TariffWhatIfResultDto { RequestId = request.RequestId, Final = true, Error = "The app could not work that out" });
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Prices the month; <paramref name="publish"/> is called with everything known after each step, the last with <c>Final</c> set.</summary>
    internal async Task AnswerAsync(TariffWhatIfRequestDto request, Func<TariffWhatIfResultDto, Task> publish, string houseId)
    {
        System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
        TariffWhatIfResultDto result = new() { RequestId = request.RequestId, Month = request.Month, GeneratedAt = _timeProvider.GetUtcNow().UtcDateTime.ToString("O") };

        // Where the house is: the request's, or the house's own import tariff code (read from Home Assistant, never the account API).
        (string? importCode, string? _) = DetectTariffCodes();
        result.CurrentTariffCode = importCode;
        string? region = string.IsNullOrEmpty(request.Region) ? TariffRegion.FromTariffCode(importCode) : request.Region;
        if (region == null)
        {
            result.Final = true;
            result.Error = "The app cannot tell which region the house is in; choose it";
            await publish(result);
            return;
        }

        result.Region = region;
        result.RegionName = TariffRegion.NameOf(region);
        result.RegionSource = string.IsNullOrEmpty(request.Region) ? "tariff code" : "request";

        TimeZoneInfo zone = _timeProvider.LocalTimeZone;
        (List<HistoryHour> hours, int unreadable) = await ReadHistoryAsync(houseId, request.Month);
        MonthInputs month = TariffMonth.Build(request.Month, zone, hours);
        result.Data = month.Quality;
        if (month.Slots.Count == 0)
        {
            result.Final = true;
            result.Error = "There is no stored energy history for that month";
            await publish(result);
            return;
        }

        IReadOnlyList<OctopusProduct>? products = await _octopus.GetProductsAsync(month.StartUtc, CancellationToken.None);
        if (products == null)
        {
            result.Final = true;
            result.Retry = true;
            result.Error = "Octopus's tariff list could not be read";
            await publish(result);
            return;
        }

        string? currentId = TariffCatalog.FamilyOf(importCode);
        result.CurrentId = currentId;

        // The tariffs the page chose (none: all seven), plus the house's own whether or not it was chosen: every saving, the standing
        // charge added to what was paid and the repricing check are measured on that row. A chosen tariff Octopus cannot supply stays in
        // as an unavailable row with its reason, so it is filtered after Choose, not before.
        HashSet<string> wanted = request.Tariffs is { Count: > 0 } ? [.. request.Tariffs] : [.. TariffWhatIfRequestDto.KnownTariffIds];
        bool ownTariffAdded = currentId != null && wanted.Add(currentId);
        List<TariffOption> options = [.. TariffCatalog.Choose(products, request.Export).Where(o => wanted.Contains(o.Id))];

        Dictionary<string, PricedTariff> priced = [];
        foreach (TariffOption option in options)
        {
            TariffResultDto row = new()
            {
                Id = option.Id, Name = option.Name, ImportProduct = option.ImportProduct, ExportProduct = option.ExportProduct, ExportName = option.ExportName,
                Rules = [.. option.Rules], Current = option.Id == currentId,
            };
            result.Tariffs.Add(row);
            if (option.Unavailable != null)
            {
                row.Reason = option.Unavailable;
                continue;
            }

            TariffRatesResult import = await _octopus.GetRatesAsync(option.ImportProduct!, region, month.StartUtc, month.EndUtc, CancellationToken.None);
            TariffRatesResult export = await _octopus.GetRatesAsync(option.ExportProduct!, region, month.StartUtc, month.EndUtc, CancellationToken.None);
            if (import.Rates == null || export.Rates == null)
            {
                row.Reason = import.Rates == null ? $"{option.Name}: {import.Error}" : $"{option.ExportName}: {export.Error}";
                continue;
            }

            PricedTariff tariff = new(import.Rates, export.Rates);
            string? problem = TariffPricing.CoverageProblem(tariff, month.StartUtc, month.EndUtc, zone);
            if (problem != null)
            {
                row.Reason = problem;
                continue;
            }

            priced[option.Id] = tariff;
            RepriceResult repriced = TariffPricing.Reprice(month, tariff, !option.CarAtNightRate ? DispatchBilling.None : currentId == "iog" ? DispatchBilling.Observed : DispatchBilling.CarHours, zone);
            row.Available = true;
            row.Repriced = repriced.Cost;
            row.Days = TariffPricing.DayRows(month, repriced.DailyPence, null);
            (double Min, double Max)? range = tariff.Import.Unit.Range(month.StartUtc, month.EndUtc);
            row.CheapestImportPence = range?.Min;
            row.DearestImportPence = range?.Max;
            row.StandingPencePerDay = TariffPricing.StandingForDay(tariff.Import.Standing, month.Days[0], zone);
        }

        result.Actual = BuildActual(month, currentId != null && priced.TryGetValue(currentId, out PricedTariff? own) ? own : null, currentId, options, zone);
        result.Notes = BuildNotes(request, month, unreadable, result.Actual, currentId, options, ownTariffAdded);
        result.Ok = true;
        AutoBattery? battery = _autoPlans.CurrentBattery;
        bool anyToPlan = priced.Count > 0 && battery != null;
        foreach (TariffResultDto row in result.Tariffs.Where(r => r.Available && battery == null))
        {
            row.PlannedReason = "The battery's size is not known to the app yet, so the battery could not be planned";
        }

        result.Final = !anyToPlan;
        result.PlanningSeconds = Math.Round(watch.Elapsed.TotalSeconds, 1);
        await publish(result);
        if (!anyToPlan)
        {
            return;
        }

        double start = Math.Max(battery!.FloorKwh, battery.CapacityKwh * StartChargeShare);
        ReplaySettings settings = new(battery, start, zone);
        List<TariffOption> toPlan = [.. options.Where(o => priced.ContainsKey(o.Id))];
        for (int i = 0; i < toPlan.Count; i++)
        {
            TariffOption option = toPlan[i];
            TariffResultDto row = result.Tariffs.First(r => r.Id == option.Id);
            PricedTariff tariff = priced[option.Id];
            try
            {
                System.Diagnostics.Stopwatch one = System.Diagnostics.Stopwatch.StartNew();
                RepriceResult planned = await RunAtLowPriorityAsync(() => TariffReplay.Run(month, tariff, settings, TariffPricing.ImportRates(month.Slots, tariff, DispatchBilling.None, month.StartUtc, month.EndUtc)));
                row.Planned = planned.Cost;
                row.Days = TariffPricing.DayRows(month, RepricedDays(row, month), planned.DailyPence);
                _logger.LogInformation("Tariff what-if {RequestId}: planned {Tariff} over {Slots} slots in {Elapsed} ms; plan total {Total:F0}p", request.RequestId, option.Name,
                    month.Slots.Count, one.ElapsedMilliseconds, planned.Cost.TotalPence);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not plan the battery for {Tariff}", option.Name);
                row.PlannedReason = "The battery could not be planned for this tariff";
            }

            result.Final = i == toPlan.Count - 1;
            result.PlanningSeconds = Math.Round(watch.Elapsed.TotalSeconds, 1);
            await publish(result);
        }
    }

    /// <summary>
    /// Planning a month takes seconds of one core per tariff. It runs on a thread of its own, one tariff at a time, so it uses at most one core, and
    /// asks for the lowest priority (which Linux, where the add-on runs, may ignore: .NET cannot lower a thread's priority there without privileges).
    /// It is not shown to hold up the battery controller or the heating on a small machine: that has not been measured on the house's host.
    /// </summary>
    internal static Task<T> RunAtLowPriorityAsync<T>(Func<T> work)
    {
        TaskCompletionSource<T> done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Thread thread = new(() =>
        {
            try
            {
                done.SetResult(work());
            }
            catch (Exception ex)
            {
                done.SetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "Tariff what-if planner",
            Priority = ThreadPriority.Lowest,
        };
        thread.Start();
        return done.Task;
    }

    private static IReadOnlyDictionary<DateOnly, double> RepricedDays(TariffResultDto row, MonthInputs month) =>
        row.Days.Where(d => d.RepricedPence != null).ToDictionary(d => DateOnly.ParseExact(d.Date, "yyyy-MM-dd"), d => d.RepricedPence!.Value);

    /// <summary>What the house actually paid, from the stored hourly costs, with the standing charge of the tariff it is on added when that is one of the rows.</summary>
    private static TariffActualDto BuildActual(MonthInputs month, PricedTariff? own, string? currentId, List<TariffOption> options, TimeZoneInfo zone)
    {
        TariffCostDto cost = new();
        Dictionary<DateOnly, double> daily = [];
        foreach (MonthSlot s in month.Slots)
        {
            cost.ImportPence += s.ActualImportPence;
            cost.ExportPence += s.ActualExportPence;
            cost.ImportKwh += Math.Max(s.NetGridKwh, 0);
            cost.ExportKwh += Math.Max(-s.NetGridKwh, 0);
            daily[s.LocalDate] = daily.GetValueOrDefault(s.LocalDate) + s.ActualImportPence - s.ActualExportPence;
        }

        TariffActualDto actual = new();
        if (own != null)
        {
            cost.StandingPence = TariffPricing.AddStanding(month, own.Import.Standing, zone, daily);
            actual.StandingFrom = options.First(o => o.Id == currentId).Name;
        }

        cost.TotalPence = cost.ImportPence - cost.ExportPence + cost.StandingPence;
        actual.Cost = TariffPricing.Round(cost);
        actual.Days = TariffPricing.DayRows(month, daily, null);
        return actual;
    }

    private static List<string> BuildNotes(TariffWhatIfRequestDto request, MonthInputs month, int unreadable, TariffActualDto actual, string? currentId, List<TariffOption> options,
        bool ownTariffAdded)
    {
        TariffDataQualityDto q = month.Quality;
        List<string> notes =
        [
            "The stored history is hourly and net: import and export are netted inside each hour, and each hour is shared evenly between its two half hours. Repriced figures are close, not exact.",
            "Repriced keeps the energy exactly as it happened, car included. Rates are Octopus's published direct debit rates including VAT, from the products on offer at the start of the month.",
            "Planned runs the real solar and house use of the month through the Auto planner for each tariff, planning every 6 hours with perfect knowledge of the next 48 hours, so it flatters the battery by a few percent. Every tariff starts the month at the same charge, and the charge left at the end is valued at the cheapest import price. The last day or so is planned with a shorter look-ahead.",
            $"The car's energy is estimated: an hour with more than 3 kWh counts as car charging (the history keeps no car figure). Planned charges it in each tariff's cheapest half hours between noon and noon, at up to 7 kW, with the battery held meanwhile; {q.CarHours} hours and {q.CarKwh:F0} kWh this month.",
            currentId == "iog"
                ? "Intelligent Go is repriced assuming the house was on it all month: the hours billed at its night rate during smart charging are read from what each hour really cost, so that row is partly derived from the bill it is compared with."
                : "Intelligent Go is repriced with the hours the car charged in at its night rate; the published rates do not contain smart-charging dispatches.",
            "Standing charges are included for every day of the month, including days with no data.",
            "Tariff rules that are listed under each tariff are not modelled.",
            request.Export == TariffWhatIfRequestDto.ExportFixed
                ? "Export is paid at Outgoing Fixed (the current 12-month Smart Export Guarantee product), except Flux and Agile, which use their own export."
                : "Export is paid at Outgoing Octopus (the flat variable rate), except Flux and Agile, which use their own export.",
        ];

        if (ownTariffAdded)
        {
            string own = options.First(o => o.Id == currentId).Name;
            notes.Add($"{own}, the house's own tariff, is in the table although it was not chosen: every saving is measured against it.");
        }

        if (q.MissingHours > 0)
        {
            notes.Add($"{q.MissingHours} of {q.ExpectedHours} hours have no stored history and are left out of every figure, planned and repriced alike. The battery keeps its charge across a gap.");
        }

        if (unreadable > 0)
        {
            notes.Add($"{unreadable} days could not be read from the server and count as missing.");
        }

        notes.Add(actual.StandingFrom != null
            ? $"The actual figure adds the standing charge of {actual.StandingFrom}, the house's own tariff, at its published rate."
            : "The actual figure has no standing charge: the house's own tariff is not one of the rows.");
        return notes;
    }

    /// <summary>The house's import and export tariff codes from the Octopus integration's entities (attributes <c>tariff_code</c> and <c>tariff</c>).</summary>
    private (string? Import, string? Export) DetectTariffCodes()
    {
        string? import = null;
        string? export = null;
        try
        {
            foreach (Entity entity in _ha.GetAllEntities())
            {
                if (!entity.EntityId.Contains("octopus_energy_electricity_", StringComparison.Ordinal))
                {
                    continue;
                }

                JsonElement? attributes = entity.EntityState?.AttributesJson;
                if (attributes is not { ValueKind: JsonValueKind.Object } a)
                {
                    continue;
                }

                List<string> codes = TariffRegion.FindTariffCodes(a.EnumerateObject().Select(p => p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : null));
                if (codes.Count == 0)
                {
                    continue;
                }

                if (entity.EntityId.Contains("_export_", StringComparison.Ordinal))
                {
                    export ??= codes[0];
                }
                else
                {
                    import ??= codes[0];
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not read the house's tariff code from Home Assistant");
        }

        return (import, export);
    }

    private async Task<(List<HistoryHour> Hours, int Unreadable)> ReadHistoryAsync(string houseId, string month)
    {
        DateOnly first = new(int.Parse(month[..4]), int.Parse(month[5..]), 1);
        List<HistoryHour> hours = [];
        int unreadable = 0;
        for (DateOnly d = first; d < first.AddMonths(1); d = d.AddDays(1))
        {
            List<EnergyBackfillPoint>? points = await _history.GetDayAsync(houseId, d.ToString("yyyy-MM-dd"));
            if (points == null)
            {
                unreadable++;
                continue;
            }

            hours.AddRange(points.Select(p => new HistoryHour(d, p.Hour, p.GridKwh, p.BatteryKwh, p.SolarKwh, p.HouseKwh, p.ImportCostPence, p.ExportCostPence)));
        }

        return (hours, unreadable);
    }
}
