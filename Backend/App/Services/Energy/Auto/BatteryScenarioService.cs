using HomeAssistant.Devices.Batteries;
using HomeAssistant.Shared;
using HomeAssistant.Shared.Energy;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace HomeAssistant.Services.Energy.Auto;

public interface IBatteryScenarioApiClient
{
    /// <summary>Sends a scenario's answer to the Functions app, which relays it to the page.</summary>
    Task<bool> PostResultAsync(string houseId, BatteryScenarioResultDto result);
}

/// <summary>The Functions app's <c>battery-scenario/result</c> endpoint.</summary>
public class BatteryScenarioApiClient : IBatteryScenarioApiClient
{
    private static readonly JsonSerializerOptions _jsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly HttpClient _httpClient;
    private readonly ILogger<BatteryScenarioApiClient> _logger;

    public BatteryScenarioApiClient(HttpClient httpClient, ILogger<BatteryScenarioApiClient> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    public async Task<bool> PostResultAsync(string houseId, BatteryScenarioResultDto result)
    {
        try
        {
            StringContent content = new(JsonSerializer.Serialize(result, _jsonOptions), Encoding.UTF8, "application/json");
            HttpResponseMessage response = await _httpClient.PostAsync($"/api/battery-scenario/result?houseId={Uri.EscapeDataString(houseId)}", content);
            response.EnsureSuccessStatusCode();
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not send a what-if result to the Functions app");
            return false;
        }
    }
}

/// <summary>
/// Answers the battery page's "What if?" panel (owner, 2026-12-02). The Functions app relays the request over SignalR
/// (<c>battery-scenario-request</c>); this re-plans the 7 days with the scenario's inputs through
/// <see cref="IAutoPlanService.GetScenarioProjectionAsync"/> (which never touches the live projection or the controller)
/// and posts the hourly points back. It always answers, with a reason when it cannot, so the page's timeout means only
/// that the app is not there. Never sends anything to Home Assistant.
/// </summary>
internal class BatteryScenarioService
{
    private readonly ISignalRConnectionService _signalR;
    private readonly IAutoPlanService _autoPlans;
    private readonly IHomeBattery _homeBattery;
    private readonly IBatteryScenarioApiClient _api;
    private readonly WebSynchronisationConfiguration _configuration;
    private readonly ILogger<BatteryScenarioService> _logger;
    private bool _initialised;

    private static readonly JsonSerializerOptions _readOptions = new() { PropertyNameCaseInsensitive = true };

    public BatteryScenarioService(ISignalRConnectionService signalR, IAutoPlanService autoPlans, IHomeBattery homeBattery,
        IBatteryScenarioApiClient api, WebSynchronisationConfiguration configuration, ILogger<BatteryScenarioService> logger)
    {
        _signalR = signalR;
        _autoPlans = autoPlans;
        _homeBattery = homeBattery;
        _api = api;
        _configuration = configuration;
        _logger = logger;
    }

    public void Initialize()
    {
        if (_initialised)
        {
            return;
        }

        _initialised = true;
        _signalR.On<JsonElement>("battery-scenario-request", async data =>
        {
            try
            {
                await HandleAsync(data);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not answer a what-if request");
            }
        });
    }

    internal async Task HandleAsync(JsonElement data)
    {
        BatteryScenarioRequestDto? request = null;
        try
        {
            request = data.Deserialize<BatteryScenarioRequestDto>(_readOptions);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Ignoring a what-if request that could not be read");
        }

        if (request == null || string.IsNullOrEmpty(request.RequestId) || string.IsNullOrEmpty(_configuration.HouseId))
        {
            return;
        }

        _logger.LogInformation("What-if {RequestId} asked for by the page: use x{Load}, solar x{Solar}, export {Export}",
            request.RequestId, request.LoadFactor, request.SolarFactor, request.ExportAllowed);
        BatteryScenarioResultDto result = await AnswerAsync(request);
        bool sent = await _api.PostResultAsync(_configuration.HouseId, result);
        _logger.LogInformation("What-if {RequestId} answered ({Outcome}); result {Sent}", request.RequestId, result.Ok ? "ok" : "not ok", sent ? "posted" : "NOT posted");
    }

    internal async Task<BatteryScenarioResultDto> AnswerAsync(BatteryScenarioRequestDto request)
    {
        BatteryScenarioResultDto result = new() { RequestId = request.RequestId };
        double capacity = _homeBattery.BatteryCapacitykWh;
        if (!BatteryScenarioRequestDto.IsInRange(request.LoadFactor, request.SolarFactor))
        {
            result.Error = "That what-if is outside what the app will plan";
            return result;
        }

        if (capacity <= 0)
        {
            result.Error = "The app does not know the battery's size yet";
            return result;
        }

        System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
        ScenarioOutcome outcome = await _autoPlans.GetScenarioProjectionAsync(
            new ProjectionScenario(request.LoadFactor, request.SolarFactor, request.ExportAllowed));
        if (outcome.Projection == null)
        {
            result.Error = outcome.Error ?? "The app could not work that out";
            result.Retry = outcome.Retry;
            _logger.LogInformation("What-if {RequestId} (use x{Load}, solar x{Solar}, export {Export}) refused: {Error}",
                request.RequestId, request.LoadFactor, request.SolarFactor, request.ExportAllowed, result.Error);
            return result;
        }

        result.Ok = true;
        result.GeneratedAt = outcome.Projection.MadeAt.UtcDateTime.ToString("O");
        result.Projection = ProjectionPoints.Hourly(outcome.Projection, capacity);
        _logger.LogInformation("What-if {RequestId} (use x{Load}, solar x{Solar}, export {Export}) planned {Slots} slots as {Points} hourly points in {Elapsed} ms; plan cost {Cost:F0}p",
            request.RequestId, request.LoadFactor, request.SolarFactor, request.ExportAllowed, outcome.Projection.Slots.Count, result.Projection.Count,
            watch.ElapsedMilliseconds, outcome.Projection.Plan.CostPence);
        return result;
    }
}
