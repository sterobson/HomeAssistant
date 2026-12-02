using HomeAssistant.Services.Energy.Auto;
using HomeAssistant.Services.Energy.Tariffs;
using HomeAssistant.Shared.Energy;
using HomeAssistant.Services;
using HomeAssistant.Services.Energy;
using HomeAssistant.Shared;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NetDaemon.HassModel;
using NetDaemon.HassModel.Entities;
using NSubstitute;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace HomeAssistant.Tests;

/// <summary>
/// Opt-in (owner, 2026-12-02): prices a saved month on every tariff, the way the app does, against Octopus's live public rates, and
/// prints the table. Set TARIFF_REPLAY_INPUT to the file <c>node tools/ha/energy-month.cjs --month 2026-11 --out file.json</c> writes
/// (a read-only copy of the stored history), TARIFF_REPLAY_REGION to the region letter, and optionally TARIFF_REPLAY_EXPORT (outgoing
/// or fixed) and TARIFF_REPLAY_OUTPUT for the result as JSON. Needs the network. The numbers it prints are what the page would show,
/// without the SignalR route; <c>TariffWhatIfService</c> is the same calculation behind it.
/// </summary>
[TestClass]
[TestCategory("Replay")]
public sealed class TariffReplayRun
{
    private static readonly TimeZoneInfo London = TimeZoneInfo.FindSystemTimeZoneById("Europe/London");

    /// <summary>The owner's battery as the Auto replay uses it: 20.4 kWh, 20% floor, 5 kW in, 8 kW out, 3.68 kW export limit.</summary>
    private static readonly AutoBattery Battery = new(20.4, 4.08, 5, 8, 3.68);

    private sealed class LondonClock : TimeProvider
    {
        public override TimeZoneInfo LocalTimeZone => London;
    }

    /// <summary>
    /// Opt-in: runs the real <c>TariffWhatIfService</c> (the code the NetDaemon app runs on a request) on a saved month against Octopus's live
    /// public rates, with the house's Octopus entities, history and battery stood in, and writes every message it would post (camelCase, as
    /// the Functions app relays them) to TARIFF_REPLAY_MESSAGES. A stand-in house app replays them to the page for the screenshots.
    /// </summary>
    [TestMethod]
    public async Task RecordTheServicesMessages()
    {
        string? input = Environment.GetEnvironmentVariable("TARIFF_REPLAY_INPUT");
        string? output = Environment.GetEnvironmentVariable("TARIFF_REPLAY_MESSAGES");
        if (string.IsNullOrEmpty(input) || string.IsNullOrEmpty(output) || !File.Exists(input))
        {
            Assert.Inconclusive("Set TARIFF_REPLAY_INPUT and TARIFF_REPLAY_MESSAGES to record the service's messages");
            return;
        }

        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(input));
        string month = doc.RootElement.GetProperty("month").GetString()!;
        IEnergyHistoryApiClient history = Substitute.For<IEnergyHistoryApiClient>();
        history.GetDayAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(call =>
        {
            JsonElement day = doc.RootElement.GetProperty("days").GetProperty((string)call[1]);
            List<EnergyBackfillPoint> points = [.. day.EnumerateArray().Select(p => new EnergyBackfillPoint
            {
                Hour = p.GetProperty("hour").GetInt32(), GridKwh = p.GetProperty("gridKwh").GetDouble(), BatteryKwh = p.GetProperty("batteryKwh").GetDouble(),
                SolarKwh = p.GetProperty("solarKwh").GetDouble(), HouseKwh = p.GetProperty("houseKwh").GetDouble(),
                ImportCostPence = p.GetProperty("importCostPence").GetDouble(), ExportCostPence = p.GetProperty("exportCostPence").GetDouble(),
            })];
            return Task.FromResult<List<EnergyBackfillPoint>?>(points);
        });

        IHaContext ha = Substitute.For<IHaContext>();
        ha.GetState(Arg.Any<string>()).Returns((EntityState?)null);
        string entityId = "sensor.octopus_energy_electricity_stub_stub_current_rate";
        ha.GetState(entityId).Returns(new EntityState { EntityId = entityId, AttributesJson = JsonDocument.Parse("{ \"tariff\": \"E-1R-IOG-SMB-FIX-12M-26-10-01-F\" }").RootElement });
        ha.GetAllEntities().Returns(new List<Entity> { new(ha, entityId) });

        IAutoPlanService plans = Substitute.For<IAutoPlanService>();
        plans.CurrentBattery.Returns(Battery);
        using HttpClient http = new();
        OctopusTariffClient octopus = new(http, NullLogger<OctopusTariffClient>.Instance, Path.Combine(Path.GetTempPath(), "tariff-replay-cache"), TimeProvider.System, London, TimeSpan.FromMilliseconds(700));
        TariffWhatIfService service = new(Substitute.For<ISignalRConnectionService>(), plans, octopus, history, ha, Substitute.For<ITariffWhatIfApiClient>(),
            new WebSynchronisationConfiguration { HouseId = "STAND-IN" }, new LondonClock(), Substitute.For<ILogger<TariffWhatIfService>>());

        List<JsonElement> messages = [];
        System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
        await service.AnswerAsync(new TariffWhatIfRequestDto { RequestId = "RECORDED", Month = month, Region = null, Export = Environment.GetEnvironmentVariable("TARIFF_REPLAY_EXPORT") ?? TariffWhatIfRequestDto.ExportOutgoing }, result =>
        {
            messages.Add(JsonSerializer.SerializeToElement(result, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
            Console.WriteLine($"message {messages.Count}: final {result.Final}, {result.Tariffs.Count(t => t.Planned != null)} planned, {watch.Elapsed.TotalSeconds:F1} s");
            return Task.CompletedTask;
        }, "STAND-IN");

        File.WriteAllText(output, JsonSerializer.Serialize(messages));
        TariffWhatIfResultDto last = JsonSerializer.Deserialize<TariffWhatIfResultDto>(messages[^1].GetRawText(), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        Console.WriteLine($"{month} region {last.Region} ({last.RegionSource}), own tariff {last.CurrentId}; actual £{last.Actual!.Cost.TotalPence / 100:F2}");
        foreach (TariffResultDto t in last.Tariffs)
        {
            Console.WriteLine(t.Available
                ? $"{t.Name,-12}{(t.Current ? "*" : " ")} repriced £{t.Repriced!.TotalPence / 100,7:F2}   planned £{t.Planned?.TotalPence / 100,7:F2}   car £{t.Planned?.CarPence / 100:F2}"
                : $"{t.Name,-12}  unavailable: {t.Reason}");
        }
    }

    [TestMethod]
    public async Task PriceASavedMonth()
    {
        string? input = Environment.GetEnvironmentVariable("TARIFF_REPLAY_INPUT");
        string region = Environment.GetEnvironmentVariable("TARIFF_REPLAY_REGION") ?? string.Empty;
        if (string.IsNullOrEmpty(input) || !File.Exists(input) || region.Length != 1)
        {
            Assert.Inconclusive("Set TARIFF_REPLAY_INPUT (from tools/ha/energy-month.cjs) and TARIFF_REPLAY_REGION to price a month");
            return;
        }

        string export = Environment.GetEnvironmentVariable("TARIFF_REPLAY_EXPORT") ?? TariffWhatIfRequestDto.ExportOutgoing;
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(input));
        string month = doc.RootElement.GetProperty("month").GetString()!;
        List<HistoryHour> hours = [];
        foreach (JsonProperty day in doc.RootElement.GetProperty("days").EnumerateObject())
        {
            DateOnly date = DateOnly.Parse(day.Name);
            foreach (JsonElement p in day.Value.EnumerateArray())
            {
                hours.Add(new HistoryHour(date, p.GetProperty("hour").GetInt32(), p.GetProperty("gridKwh").GetDouble(), p.GetProperty("batteryKwh").GetDouble(),
                    p.GetProperty("solarKwh").GetDouble(), p.GetProperty("houseKwh").GetDouble(), p.GetProperty("importCostPence").GetDouble(),
                    p.GetProperty("exportCostPence").GetDouble()));
            }
        }

        MonthInputs inputs = TariffMonth.Build(month, London, hours);
        string cache = Path.Combine(Path.GetTempPath(), "tariff-replay-cache");
        using HttpClient http = new();
        OctopusTariffClient octopus = new(http, NullLogger<OctopusTariffClient>.Instance, cache, TimeProvider.System, London, TimeSpan.FromMilliseconds(700));
        IReadOnlyList<OctopusProduct>? products = await octopus.GetProductsAsync(inputs.StartUtc, CancellationToken.None);
        Assert.IsNotNull(products, "Octopus's product list could not be read");

        Console.WriteLine($"{month}: {inputs.Quality.CoveredHours}/{inputs.Quality.ExpectedHours} hours, {inputs.Quality.CarHours} car hours ({inputs.Quality.CarKwh:F0} kWh), region {region}");
        double actualImport = inputs.Slots.Sum(s => s.ActualImportPence);
        double actualExport = inputs.Slots.Sum(s => s.ActualExportPence);
        Console.WriteLine($"Actual (history costs, no standing charge): import £{actualImport / 100:F2} - export £{actualExport / 100:F2} = £{(actualImport - actualExport) / 100:F2}");

        ReplaySettings settings = new(Battery, Battery.CapacityKwh * 0.5, London);
        List<object> rows = [];
        foreach (TariffOption option in TariffCatalog.Choose(products!, export))
        {
            if (option.Unavailable != null)
            {
                Console.WriteLine($"{option.Name,-12} unavailable: {option.Unavailable}");
                continue;
            }

            TariffRatesResult import = await octopus.GetRatesAsync(option.ImportProduct!, region, inputs.StartUtc, inputs.EndUtc, CancellationToken.None);
            TariffRatesResult exportRates = await octopus.GetRatesAsync(option.ExportProduct!, region, inputs.StartUtc, inputs.EndUtc, CancellationToken.None);
            if (import.Rates == null || exportRates.Rates == null)
            {
                Console.WriteLine($"{option.Name,-12} unavailable: {import.Error ?? exportRates.Error}");
                continue;
            }

            PricedTariff tariff = new(import.Rates, exportRates.Rates);
            string? problem = TariffPricing.CoverageProblem(tariff, inputs.StartUtc, inputs.EndUtc, London);
            if (problem != null)
            {
                Console.WriteLine($"{option.Name,-12} unavailable: {problem}");
                continue;
            }

            RepriceResult repriced = TariffPricing.Reprice(inputs, tariff, !option.CarAtNightRate ? DispatchBilling.None : Environment.GetEnvironmentVariable("TARIFF_REPLAY_ON_IOG") == "1" ? DispatchBilling.Observed : DispatchBilling.CarHours, London);
            System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
            RepriceResult planned = TariffReplay.Run(inputs, tariff, settings, TariffPricing.ImportRates(inputs.Slots, tariff, DispatchBilling.None, inputs.StartUtc, inputs.EndUtc));
            Console.WriteLine($"{option.Name,-12} {option.ImportProduct,-26} repriced £{repriced.Cost.TotalPence / 100,7:F2} (import £{repriced.Cost.ImportPence / 100:F2}, export £{repriced.Cost.ExportPence / 100:F2}, " +
                $"standing £{repriced.Cost.StandingPence / 100:F2}, car £{repriced.Cost.CarPence / 100:F2})   planned £{planned.Cost.TotalPence / 100,7:F2} (import £{planned.Cost.ImportPence / 100:F2}, " +
                $"export £{planned.Cost.ExportPence / 100:F2}, car £{planned.Cost.CarPence / 100:F2}, charge adj £{planned.Cost.ChargeAdjustmentPence / 100:F2}, end {planned.Cost.EndChargePercent:F0}%, clipped {planned.Cost.ClippedKwh:F1} kWh)   {watch.ElapsedMilliseconds} ms");
            rows.Add(new { option.Id, option.Name, option.ImportProduct, option.ExportProduct, repriced = repriced.Cost, planned = planned.Cost });
        }

        string? output = Environment.GetEnvironmentVariable("TARIFF_REPLAY_OUTPUT");
        if (!string.IsNullOrEmpty(output))
        {
            File.WriteAllText(output, JsonSerializer.Serialize(new { month, region, export, quality = inputs.Quality, rows }));
        }
    }
}
