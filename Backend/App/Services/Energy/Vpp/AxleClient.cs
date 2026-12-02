using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace HomeAssistant.Services.Energy.Vpp;

/// <summary>
/// The Axle Energy token from the config file, <c>appsettings.secrets.*.json</c> → <c>Axle.Token</c>, generated in the
/// Axle account under Account settings → Home Assistant. It only reads events. One entered on the website
/// (<see cref="AxleTokenStore"/>) takes its place. Never put it in device settings or any Functions blob in the clear:
/// those are readable by anyone with the house ID.
/// </summary>
public class AxleConfiguration
{
    public string Token { get; set; } = string.Empty;

    public string EventUrl { get; set; } = AxleClient.DefaultEventUrl;
}

/// <summary>One poll of Axle: <see cref="Succeeded"/> false means nothing is known (keep what you had).</summary>
public record AxlePollResult(bool Succeeded, VppEvent? Event, DateTimeOffset? UpdatedAt, string? Error)
{
    public static AxlePollResult Failed(string error) => new(false, null, null, error);
}

public interface IAxleClient
{
    bool IsConfigured { get; }

    Task<AxlePollResult> GetEventAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Reads Axle's current or next grid event: <c>GET https://api.axle.energy/vpp/home-assistant/event</c> with
/// <c>Authorization: Bearer &lt;token&gt;</c>, the endpoint Home Assistant's own Axle integration polls every 10 minutes
/// (its client library <c>aioaxlevpp</c> 0.2.0, read 2026-12-01). Axle's public API document does not describe it.
/// The body holds <c>start_time</c>, <c>end_time</c>, <c>import_export</c> ("import"/"export"), <c>updated_at</c>
/// and an optional <c>opted_out</c>; no event is <c>null</c>, <c>{}</c>, or the three event fields null.
/// </summary>
public class AxleClient : IAxleClient
{
    public const string DefaultEventUrl = "https://api.axle.energy/vpp/home-assistant/event";

    private readonly HttpClient _httpClient;
    private readonly AxleConfiguration _configuration;
    private readonly IAxleTokenProvider _tokens;

    public AxleClient(HttpClient httpClient, AxleConfiguration configuration, IAxleTokenProvider tokens)
    {
        _httpClient = httpClient;
        _configuration = configuration;
        _tokens = tokens;
    }

    public bool IsConfigured => _tokens.Token != null;

    public async Task<AxlePollResult> GetEventAsync(CancellationToken cancellationToken)
    {
        string? token = _tokens.Token;
        if (token == null)
        {
            return AxlePollResult.Failed("no Axle token configured");
        }

        try
        {
            using HttpRequestMessage request = new(HttpMethod.Get, _configuration.EventUrl);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            using HttpResponseMessage response = await _httpClient.SendAsync(request, timeout.Token);

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return AxlePollResult.Failed($"Axle refused the token ({(int)response.StatusCode})");
            }

            // Anything but a 200 is a failure, as in Axle's own client library: a 404 or 204 for "no event" has not been
            // seen, and taking one as "no event" would cancel a known upcoming event.
            if (response.StatusCode != HttpStatusCode.OK)
            {
                return AxlePollResult.Failed($"Axle answered {(int)response.StatusCode}");
            }

            string body = await response.Content.ReadAsStringAsync(cancellationToken);
            return Parse(body);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return AxlePollResult.Failed("Axle did not answer within 10 seconds");
        }
        catch (HttpRequestException ex)
        {
            return AxlePollResult.Failed($"could not reach Axle: {ex.Message}");
        }
    }

    /// <summary>Reads Axle's event body. Pure, for tests.</summary>
    internal static AxlePollResult Parse(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return new AxlePollResult(true, null, null, null);
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            return AxlePollResult.Failed("Axle's answer was not JSON");
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Null)
            {
                return new AxlePollResult(true, null, null, null);
            }

            if (root.ValueKind != JsonValueKind.Object)
            {
                return AxlePollResult.Failed("Axle's answer was not an object");
            }

            bool optedOut = false;
            if (root.TryGetProperty("opted_out", out JsonElement optedOutElement) && optedOutElement.ValueKind != JsonValueKind.Null)
            {
                if (optedOutElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    return AxlePollResult.Failed("Axle's opted_out was not true or false");
                }

                optedOut = optedOutElement.GetBoolean();
            }

            string? start = ReadString(root, "start_time");
            string? end = ReadString(root, "end_time");
            string? direction = ReadString(root, "import_export");
            DateTimeOffset? updatedAt = TryParseInstant(ReadString(root, "updated_at"), out DateTimeOffset updated) ? updated : null;

            if (start == null && end == null && direction == null)
            {
                return new AxlePollResult(true, null, updatedAt, null);
            }

            if (!TryParseInstant(start, out DateTimeOffset startAt) || !TryParseInstant(end, out DateTimeOffset endAt) || endAt <= startAt)
            {
                return AxlePollResult.Failed($"Axle's event times could not be read: {start} to {end}");
            }

            VppEventDirection? parsedDirection = direction?.ToLowerInvariant() switch
            {
                "export" => VppEventDirection.Export,
                "import" => VppEventDirection.Import,
                _ => null
            };

            if (parsedDirection == null)
            {
                return AxlePollResult.Failed($"Axle's event direction was '{direction}', not import or export");
            }

            return new AxlePollResult(true, new VppEvent(startAt, endAt, parsedDirection.Value, optedOut), updatedAt, null);
        }
    }

    private static string? ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement element) && element.ValueKind == JsonValueKind.String ? element.GetString() : null;

    private static bool TryParseInstant(string? value, out DateTimeOffset instant)
    {
        instant = default;
        // Axle's times carry an offset; one without is not trusted to be UTC.
        return !string.IsNullOrWhiteSpace(value)
            && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out instant)
            && HasOffset(value);
    }

    private static bool HasOffset(string value)
    {
        int timeStart = value.IndexOf('T');
        if (timeStart < 0)
        {
            return false;
        }

        string time = value[timeStart..];
        return time.EndsWith('Z') || time.EndsWith('z') || time.Contains('+') || time.LastIndexOf('-') > 0;
    }
}
