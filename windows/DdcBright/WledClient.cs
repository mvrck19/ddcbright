using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace DdcBright;

/// <summary>
/// Local JSON API client for WLED-based desk/monitor bias LED strips.
/// </summary>
internal sealed class WledClient : ILampClient
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);

    private readonly string _baseUrl;
    private readonly HttpClient _httpClient;

    public WledClient(string host)
        : this(host, new HttpClientHandler(), disposeHandler: true)
    {
    }

    internal WledClient(string host, HttpMessageHandler handler, bool disposeHandler = false)
    {
        _baseUrl = TapoKlapClient.NormalizeBaseUrl(host);
        _httpClient = new HttpClient(handler, disposeHandler)
        {
            Timeout = RequestTimeout,
        };
    }

    public async Task<LampStatusResult> GetStateAsync(CancellationToken ct = default)
    {
        using var response = await _httpClient.GetAsync($"{_baseUrl}/json/state", ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            return new LampStatusResult(false, null, $"WLED returned HTTP {(int)response.StatusCode}.");

        var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return ParseState(json);
    }

    public async Task<LampStatusResult> SetStateAsync(LampState state, CancellationToken ct = default)
    {
        var normalized = RoomLightingController.NormalizeState(state.On, state.BrightnessPercent);
        var body = BuildSetStateJson(normalized);
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        using var response = await _httpClient.PostAsync($"{_baseUrl}/json/state", content, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            return new LampStatusResult(false, null, $"WLED update failed (HTTP {(int)response.StatusCode}).");

        var message = normalized.On
            ? $"WLED set to {normalized.BrightnessPercent}%."
            : "WLED turned off.";
        return new LampStatusResult(true, normalized, message);
    }

    public void Dispose() => _httpClient.Dispose();

    internal static string BuildSetStateJson(LampState state)
    {
        if (!state.On || state.BrightnessPercent <= 0)
            return JsonSerializer.Serialize(new { on = false });

        var bri = Math.Clamp((int)Math.Round(state.BrightnessPercent * 255.0 / 100.0), 1, 255);
        return JsonSerializer.Serialize(new { on = true, bri });
    }

    internal static LampStatusResult ParseState(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var isOn = root.TryGetProperty("on", out var onProp) && onProp.GetBoolean();
        var bri = root.TryGetProperty("bri", out var briProp) && briProp.TryGetInt32(out var rawBri)
            ? rawBri
            : 255;

        var percent = isOn ? Math.Clamp((int)Math.Round(bri * 100.0 / 255.0), 1, 100) : 0;
        var state = isOn ? new LampState(true, percent) : new LampState(false, 0);
        var status = isOn ? $"WLED OK — on ({percent}%)." : "WLED OK — off.";
        return new LampStatusResult(true, state, status, "WLED");
    }
}
