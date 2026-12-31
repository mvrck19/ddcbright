using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace DdcBright;

public enum RoomLightingProvider { Tapo, HomeAssistant, Wled }

/// <summary>Normalized lamp state: On == false or BrightnessPercent &lt;= 0 represents off.</summary>
public sealed record LampState(bool On, int BrightnessPercent);

public sealed record LampStatusResult(bool Success, LampState? State, string Message, string? DeviceName = null);

internal interface ILampClient : IDisposable
{
    Task<LampStatusResult> GetStateAsync(CancellationToken ct = default);
    Task<LampStatusResult> SetStateAsync(LampState state, CancellationToken ct = default);
}

/// <summary>
/// Coordinates smart room lighting across Tapo (local KLAP v2), Home Assistant,
/// and WLED, caching the active client by config signature and tracking a short
/// cooldown window after writes so webcam Ambient mode avoids feedback loops.
/// </summary>
public sealed class RoomLightingController : IDisposable
{
    internal static readonly TimeSpan AmbientCooldown = TimeSpan.FromSeconds(15);

    private readonly Settings _settings;
    private readonly Func<Settings, ILampClient?> _clientFactory;
    private readonly Func<DateTime> _utcNow;
    private readonly object _lock = new();

    private ILampClient? _cachedClient;
    private ClientConfigSignature? _cachedSignature;
    private LampState? _lastKnownState;
    private int _lastNonZeroBrightness = 50;
    private string? _lastError;
    private DateTime? _lastLampWriteUtc;
    private bool _disposed;

    public RoomLightingController(Settings settings)
        : this(settings, CreateDefaultClient, static () => DateTime.UtcNow)
    {
    }

    internal RoomLightingController(
        Settings settings,
        Func<Settings, ILampClient?> clientFactory,
        Func<DateTime>? utcNowProvider = null)
    {
        _settings = settings;
        _clientFactory = clientFactory;
        _utcNow = utcNowProvider ?? (static () => DateTime.UtcNow);
    }

    public LampState? LastKnownState
    {
        get
        {
            lock (_lock)
                return _lastKnownState;
        }
    }

    public int LastNonZeroBrightness
    {
        get
        {
            lock (_lock)
                return _lastNonZeroBrightness;
        }
    }

    public string? LastError
    {
        get
        {
            lock (_lock)
                return _lastError;
        }
    }

    public bool IsWithinAmbientCooldown()
    {
        lock (_lock)
        {
            return _lastLampWriteUtc is { } lastWrite
                && (_utcNow() - lastWrite) < AmbientCooldown;
        }
    }

    public async Task<LampStatusResult> GetStateAsync(CancellationToken ct = default)
    {
        if (!_settings.RoomLightingEnabled)
            return new LampStatusResult(false, null, "Room lighting is disabled.");

        var client = GetOrCreateClient(out var configError);
        if (client is null)
        {
            RecordError(configError);
            return new LampStatusResult(false, null, configError);
        }

        try
        {
            var result = await client.GetStateAsync(ct).ConfigureAwait(false);
            RecordResult(result);
            return result;
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or CryptographicException or JsonException or InvalidOperationException)
        {
            var message = FormatExceptionMessage(ex);
            RecordError(message);
            return new LampStatusResult(false, null, message);
        }
    }

    public async Task<LampStatusResult> SetStateAsync(bool on, int brightnessPercent, CancellationToken ct = default)
    {
        if (!_settings.RoomLightingEnabled)
            return new LampStatusResult(false, null, "Room lighting is disabled.");

        var normalized = NormalizeState(on, brightnessPercent);
        var client = GetOrCreateClient(out var configError);
        if (client is null)
        {
            RecordError(configError);
            return new LampStatusResult(false, null, configError);
        }

        MarkLampWrite();
        try
        {
            var result = await client.SetStateAsync(normalized, ct).ConfigureAwait(false);
            MarkLampWrite();
            if (result.Success)
            {
                RecordResult(result with { State = result.State ?? normalized });
            }
            else
            {
                RecordError(result.Message);
            }
            return result;
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or CryptographicException or JsonException or InvalidOperationException)
        {
            var message = FormatExceptionMessage(ex);
            RecordError(message);
            return new LampStatusResult(false, null, message);
        }
    }

    public Task<LampStatusResult> SetBrightnessPercentAsync(int percent, CancellationToken ct = default) =>
        percent <= 0
            ? SetStateAsync(false, 0, ct)
            : SetStateAsync(true, Math.Clamp(percent, 1, 100), ct);

    public async Task<LampStatusResult> TestConnectionAsync(CancellationToken ct = default)
    {
        var configError = GetConfigError(_settings);
        if (configError is not null)
            return new LampStatusResult(false, null, configError);

        ILampClient? client;
        try
        {
            client = _clientFactory(_settings);
        }
        catch (Exception ex) when (ex is ArgumentException or UriFormatException or InvalidOperationException)
        {
            return new LampStatusResult(false, null, $"Invalid room lighting configuration: {ex.Message}");
        }

        if (client is null)
            return new LampStatusResult(false, null, "Room lighting configuration is incomplete.");

        using (client)
        {
            try
            {
                var result = await client.GetStateAsync(ct).ConfigureAwait(false);
                RecordResult(result);
                return result;
            }
            catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or CryptographicException or JsonException or InvalidOperationException)
            {
                var message = FormatExceptionMessage(ex);
                RecordError(message);
                return new LampStatusResult(false, null, message);
            }
        }
    }

    public async Task<float?> ReadExternalLuxAsync(CancellationToken ct = default)
    {
        if (!_settings.RoomLightingEnabled
            || _settings.RoomLightingProvider != RoomLightingProvider.HomeAssistant
            || string.IsNullOrWhiteSpace(_settings.HomeAssistantUrl)
            || string.IsNullOrWhiteSpace(_settings.HomeAssistantLuxEntityId))
        {
            return null;
        }

        var token = _settings.GetHomeAssistantToken();
        if (string.IsNullOrWhiteSpace(token))
            return null;

        try
        {
            using var client = new HomeAssistantClient(
                _settings.HomeAssistantUrl,
                token,
                _settings.HomeAssistantEntityId);
            return await client.ReadLuxAsync(_settings.HomeAssistantLuxEntityId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or JsonException or UriFormatException or ArgumentException)
        {
            return null;
        }
    }

    public void InvalidateClient()
    {
        ILampClient? toDispose;
        lock (_lock)
        {
            toDispose = _cachedClient;
            _cachedClient = null;
            _cachedSignature = null;
        }
        toDispose?.Dispose();
    }

    public void Dispose()
    {
        ILampClient? toDispose;
        lock (_lock)
        {
            if (_disposed)
                return;
            _disposed = true;
            toDispose = _cachedClient;
            _cachedClient = null;
            _cachedSignature = null;
        }
        toDispose?.Dispose();
    }

    internal static LampState NormalizeState(bool on, int brightnessPercent) =>
        !on || brightnessPercent <= 0
            ? new LampState(false, 0)
            : new LampState(true, Math.Clamp(brightnessPercent, 1, 100));

    private ILampClient? GetOrCreateClient(out string configError)
    {
        configError = GetConfigError(_settings) ?? string.Empty;
        if (configError.Length > 0)
            return null;

        var signature = ClientConfigSignature.FromSettings(_settings);
        ILampClient? stale = null;
        ILampClient? current;
        lock (_lock)
        {
            if (_disposed)
            {
                configError = "Room lighting controller has been disposed.";
                return null;
            }

            if (_cachedClient is not null && _cachedSignature == signature)
                return _cachedClient;

            stale = _cachedClient;
            _cachedClient = null;
            _cachedSignature = null;
        }

        stale?.Dispose();

        try
        {
            current = _clientFactory(_settings);
        }
        catch (Exception ex) when (ex is ArgumentException or UriFormatException or InvalidOperationException)
        {
            configError = $"Invalid room lighting configuration: {ex.Message}";
            return null;
        }

        if (current is null)
        {
            configError = "Room lighting configuration is incomplete.";
            return null;
        }

        lock (_lock)
        {
            if (_disposed)
            {
                current.Dispose();
                configError = "Room lighting controller has been disposed.";
                return null;
            }

            _cachedClient = current;
            _cachedSignature = signature;
            return current;
        }
    }

    private void MarkLampWrite()
    {
        lock (_lock)
            _lastLampWriteUtc = _utcNow();
    }

    private void RecordResult(LampStatusResult result)
    {
        lock (_lock)
        {
            if (result.Success)
            {
                _lastError = null;
                if (result.State is { } state)
                {
                    var normalized = NormalizeState(state.On, state.BrightnessPercent);
                    _lastKnownState = normalized;
                    if (normalized.On && normalized.BrightnessPercent > 0)
                        _lastNonZeroBrightness = normalized.BrightnessPercent;
                }
            }
            else
            {
                _lastError = result.Message;
            }
        }
    }

    private void RecordError(string message)
    {
        lock (_lock)
            _lastError = message;
    }

    private static string? GetConfigError(Settings settings) => settings.RoomLightingProvider switch
    {
        RoomLightingProvider.Tapo when string.IsNullOrWhiteSpace(settings.TapoHost)
            => "Enter the Tapo bulb IP address.",
        RoomLightingProvider.Tapo when string.IsNullOrWhiteSpace(settings.TapoEmail)
            => "Enter your TP-Link account email.",
        RoomLightingProvider.Tapo when string.IsNullOrEmpty(settings.GetTapoPassword())
            => "Enter your TP-Link account password.",
        RoomLightingProvider.HomeAssistant when string.IsNullOrWhiteSpace(settings.HomeAssistantUrl)
            => "Enter the Home Assistant server URL.",
        RoomLightingProvider.HomeAssistant when string.IsNullOrWhiteSpace(settings.GetHomeAssistantToken())
            => "Enter a Home Assistant long-lived access token.",
        RoomLightingProvider.HomeAssistant when string.IsNullOrWhiteSpace(settings.HomeAssistantEntityId)
            => "Enter the Home Assistant light entity ID.",
        RoomLightingProvider.Wled when string.IsNullOrWhiteSpace(settings.WledHost)
            => "Enter the WLED device IP address.",
        _ => null,
    };

    private static ILampClient? CreateDefaultClient(Settings settings) => settings.RoomLightingProvider switch
    {
        RoomLightingProvider.Tapo => new TapoKlapClient(
            settings.TapoHost,
            settings.TapoEmail,
            settings.GetTapoPassword()),
        RoomLightingProvider.HomeAssistant => new HomeAssistantClient(
            settings.HomeAssistantUrl,
            settings.GetHomeAssistantToken(),
            settings.HomeAssistantEntityId),
        RoomLightingProvider.Wled => new WledClient(settings.WledHost),
        _ => null,
    };

    private static string FormatExceptionMessage(Exception ex) => ex switch
    {
        OperationCanceledException => "Lamp request timed out.",
        HttpRequestException httpEx => $"Could not reach lamp: {httpEx.Message}",
        _ => $"Lamp error: {ex.Message}",
    };

    private sealed record ClientConfigSignature(
        RoomLightingProvider Provider,
        string TapoHost,
        string TapoEmail,
        string TapoPasswordProtected,
        string HaUrl,
        string HaTokenProtected,
        string HaEntityId,
        string WledHost)
    {
        public static ClientConfigSignature FromSettings(Settings s) => new(
            s.RoomLightingProvider,
            s.TapoHost,
            s.TapoEmail,
            s.TapoPasswordProtected,
            s.HomeAssistantUrl,
            s.HomeAssistantTokenProtected,
            s.HomeAssistantEntityId,
            s.WledHost);
    }
}
