using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace DdcBright;

/// <summary>
/// Home Assistant REST API client for room light control (light.turn_on /
/// light.turn_off) and optional external lux sensor polling for Ambient mode.
/// </summary>
internal sealed class HomeAssistantClient : ILampClient
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);

    private readonly string _baseUrl;
    private readonly string _entityId;
    private readonly HttpClient _httpClient;

    public HomeAssistantClient(string baseUrl, string accessToken, string entityId)
        : this(baseUrl, accessToken, entityId, new HttpClientHandler(), disposeHandler: true)
    {
    }

    internal HomeAssistantClient(
        string baseUrl,
        string accessToken,
        string entityId,
        HttpMessageHandler handler,
        bool disposeHandler = false)
    {
        _baseUrl = NormalizeBaseUrl(baseUrl);
        _entityId = entityId.Trim();
        _httpClient = new HttpClient(handler, disposeHandler)
        {
            Timeout = RequestTimeout,
        };
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken.Trim());
    }

    public async Task<LampStatusResult> GetStateAsync(CancellationToken ct = default)
    {
        var url = $"{_baseUrl}/api/states/{Uri.EscapeDataString(_entityId)}";
        using var response = await _httpClient.GetAsync(url, ct).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
            return new LampStatusResult(false, null, "Home Assistant rejected the access token (HTTP 401).");

        if (response.StatusCode == HttpStatusCode.NotFound)
            return new LampStatusResult(false, null, $"Entity '{_entityId}' not found in Home Assistant.");

        if (!response.IsSuccessStatusCode)
            return new LampStatusResult(false, null, $"Home Assistant returned HTTP {(int)response.StatusCode}.");

        var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return ParseLightState(json, _entityId);
    }

    public async Task<LampStatusResult> SetStateAsync(LampState state, CancellationToken ct = default)
    {
        var normalized = RoomLightingController.NormalizeState(state.On, state.BrightnessPercent);
        string url;
        string body;
        if (!normalized.On || normalized.BrightnessPercent <= 0)
        {
            url = $"{_baseUrl}/api/services/light/turn_off";
            body = JsonSerializer.Serialize(new { entity_id = _entityId });
        }
        else
        {
            url = $"{_baseUrl}/api/services/light/turn_on";
            body = JsonSerializer.Serialize(new
            {
                entity_id = _entityId,
                brightness_pct = Math.Clamp(normalized.BrightnessPercent, 1, 100),
            });
        }

        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        using var response = await _httpClient.PostAsync(url, content, ct).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
            return new LampStatusResult(false, null, "Home Assistant rejected the access token (HTTP 401).");

        if (!response.IsSuccessStatusCode)
            return new LampStatusResult(false, null, $"Home Assistant service call failed (HTTP {(int)response.StatusCode}).");

        var message = normalized.On
            ? $"Home Assistant light set to {normalized.BrightnessPercent}%."
            : "Home Assistant light turned off.";
        return new LampStatusResult(true, normalized, message);
    }

    public async Task<float?> ReadLuxAsync(string luxEntityId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(luxEntityId))
            return null;

        var url = $"{_baseUrl}/api/states/{Uri.EscapeDataString(luxEntityId.Trim())}";
        using var response = await _httpClient.GetAsync(url, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            return null;

        var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return ParseLuxState(json);
    }

    public void Dispose() => _httpClient.Dispose();

    internal static string NormalizeBaseUrl(string url)
    {
        var trimmed = url.Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(trimmed))
            throw new ArgumentException("Server URL must not be empty.", nameof(url));

        if (!trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            && !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = "http://" + trimmed;
        }

        return trimmed;
    }

    internal static LampStatusResult ParseLightState(string json, string fallbackName)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var stateText = root.TryGetProperty("state", out var stateProp) ? stateProp.GetString() : null;
        if (string.Equals(stateText, "unavailable", StringComparison.OrdinalIgnoreCase)
            || string.Equals(stateText, "unknown", StringComparison.OrdinalIgnoreCase))
        {
            return new LampStatusResult(false, null, $"Home Assistant entity '{fallbackName}' is {stateText}.");
        }

        var isOn = string.Equals(stateText, "on", StringComparison.OrdinalIgnoreCase);
        var friendlyName = fallbackName;
        var brightnessPercent = 100;

        if (root.TryGetProperty("attributes", out var attrs) && attrs.ValueKind == JsonValueKind.Object)
        {
            if (attrs.TryGetProperty("friendly_name", out var nameProp) && !string.IsNullOrWhiteSpace(nameProp.GetString()))
                friendlyName = nameProp.GetString()!;

            if (attrs.TryGetProperty("brightness", out var briProp) && briProp.TryGetDouble(out var bri255))
                brightnessPercent = Math.Clamp((int)Math.Round(bri255 * 100.0 / 255.0), 1, 100);
        }

        var state = isOn ? new LampState(true, brightnessPercent) : new LampState(false, 0);
        var status = isOn
            ? $"{friendlyName} OK — on ({brightnessPercent}%)."
            : $"{friendlyName} OK — off.";
        return new LampStatusResult(true, state, status, friendlyName);
    }

    internal static float? ParseLuxState(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("state", out var stateProp))
            return null;

        var text = stateProp.GetString();
        if (string.IsNullOrWhiteSpace(text))
            return null;

        return float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var lux) && lux >= 0f
            ? lux
            : null;
    }
}
