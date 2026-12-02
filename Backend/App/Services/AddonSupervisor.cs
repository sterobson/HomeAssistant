using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace HomeAssistant.Services;

/// <summary>What the Supervisor says about this app's own add-on. Each field is null when it did not say.</summary>
/// <param name="Slug">The add-on's slug, for the log.</param>
/// <param name="Watchdog">Whether the Supervisor restarts the add-on when it fails.</param>
/// <param name="Boot">"auto" if the add-on starts with Home Assistant, "manual" if it does not.</param>
public sealed record AddonInfo(string? Slug, bool? Watchdog, string? Boot);

/// <summary>The Home Assistant Supervisor, as seen from inside the add-on this app runs in.</summary>
internal interface IAddonSupervisor
{
    /// <summary>
    /// True only inside an add-on container, where the Supervisor has put its token in the environment. A copy run on
    /// a developer's machine, or by LocalEnv, never is, and must never be able to restart the house's add-on.
    /// </summary>
    bool IsAddOn { get; }

    /// <summary>This add-on's own info, or null when not in an add-on or the Supervisor could not be asked.</summary>
    Task<AddonInfo?> GetInfoAsync(CancellationToken cancellationToken);

    /// <summary>Asks the Supervisor to restart this add-on. Throws if it refuses or does not answer.</summary>
    Task RestartAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Talks to the Supervisor directly at <c>http://supervisor</c> with the token it gives every add-on, using the
/// <c>/addons/self/...</c> paths. "self" is the calling add-on, so there is no slug to hard-code or discover, and the
/// Supervisor's own rules let any add-on use <c>/addons/self/*</c> (bar <c>security</c> and <c>update</c>) without
/// asking for Supervisor API access (read from the Supervisor's api/middleware/security.py on 2026-12-02; not yet
/// seen to work from inside our add-on). Never touches any other add-on.
/// </summary>
internal sealed class AddonSupervisor(HttpClient httpClient, ILogger<AddonSupervisor> logger, Func<string, string?>? getVariable = null) : IAddonSupervisor
{
    internal static readonly Uri BaseAddress = new("http://supervisor/");

    private readonly Func<string, string?> _getVariable = getVariable ?? Environment.GetEnvironmentVariable;

    public bool IsAddOn => !string.IsNullOrEmpty(_getVariable(LocalStorageFolder.SupervisorTokenVariable));

    public async Task<AddonInfo?> GetInfoAsync(CancellationToken cancellationToken)
    {
        if (!IsAddOn)
            return null;

        try
        {
            using HttpRequestMessage request = CreateRequest(HttpMethod.Get, "addons/self/info");
            using HttpResponseMessage response = await httpClient.SendAsync(request, cancellationToken);
            string body = await response.Content.ReadAsStringAsync(cancellationToken);
            response.EnsureSuccessStatusCode();
            return ParseInfo(body);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Could not read this add-on's info from the Supervisor: {Error}", ex.Message);
            return null;
        }
    }

    public async Task RestartAsync(CancellationToken cancellationToken)
    {
        if (!IsAddOn)
            throw new InvalidOperationException("Not running as a Home Assistant add-on");

        using HttpRequestMessage request = CreateRequest(HttpMethod.Post, "addons/self/restart");
        using HttpResponseMessage response = await httpClient.SendAsync(request, cancellationToken);
        string body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"The Supervisor answered {(int)response.StatusCode}: {Truncate(ReadMessage(body) ?? body)}");
        }

        if (ReadMessage(body) is { } message)
        {
            throw new HttpRequestException($"The Supervisor refused: {Truncate(message)}");
        }
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string path)
    {
        HttpRequestMessage request = new(method, new Uri(BaseAddress, path));
        // The token is only ever put in this header, never logged.
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _getVariable(LocalStorageFolder.SupervisorTokenVariable));
        return request;
    }

    /// <summary>Reads <c>{"result":"ok","data":{...}}</c> from <c>/addons/self/info</c>; null if it is not that.</summary>
    internal static AddonInfo? ParseInfo(string json)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("result", out JsonElement result) || result.GetString() != "ok"
                || !root.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            string? slug = data.TryGetProperty("slug", out JsonElement slugElement) && slugElement.ValueKind == JsonValueKind.String
                ? slugElement.GetString()
                : null;
            bool? watchdog = data.TryGetProperty("watchdog", out JsonElement watchdogElement)
                && watchdogElement.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? watchdogElement.GetBoolean()
                : null;
            string? boot = data.TryGetProperty("boot", out JsonElement bootElement) && bootElement.ValueKind == JsonValueKind.String
                ? bootElement.GetString()
                : null;
            return new AddonInfo(slug, watchdog, boot);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The Supervisor's error text when it answered <c>{"result":"error","message":"..."}</c>, otherwise null.</summary>
    internal static string? ReadMessage(string json)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("result", out JsonElement result) && result.GetString() == "error")
            {
                return root.TryGetProperty("message", out JsonElement message) ? message.GetString() ?? "error" : "error";
            }
        }
        catch (JsonException)
        {
            // Not JSON: the caller falls back to the status code.
        }

        return null;
    }

    private static string Truncate(string text) => text.Length <= 200 ? text : text[..200];
}
