using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace DdcBright;

internal interface ILocalApiHandler
{
    Task<object> GetStatusAsync(CancellationToken ct);
    Task<(int StatusCode, object Body)> SetBrightnessAsync(int value, CancellationToken ct);
    Task<(int StatusCode, object Body)> SetWarmthAsync(int kelvin, CancellationToken ct);
    Task<(int StatusCode, object Body)> ApplySceneAsync(string sceneId, CancellationToken ct);
    Task<(int StatusCode, object Body)> SetLampAsync(bool? on, int? brightness, CancellationToken ct);
}

internal sealed record ParsedHttpRequest(string Method, string Path, string Body);

/// <summary>
/// Opt-in loopback-only HTTP/1.1 API server backed by TcpListener so non-admin
/// Windows users never hit HTTP.SYS URL ACL errors.
/// </summary>
internal sealed class LocalApiServer : IDisposable
{
    internal const int DefaultPort = 18420;
    internal const int MinPort = 1024;
    internal const int MaxPort = 65535;
    private const int MaxRequestBytes = 16 * 1024;

    private readonly ILocalApiHandler _handler;
    private readonly object _lock = new();
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;
    private string? _lastError;

    public LocalApiServer(ILocalApiHandler handler)
    {
        _handler = handler;
    }

    public bool IsRunning
    {
        get
        {
            lock (_lock)
                return _listener is not null;
        }
    }

    public int? BoundPort
    {
        get
        {
            lock (_lock)
                return (_listener?.LocalEndpoint as IPEndPoint)?.Port;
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

    public bool Start(int port)
    {
        Stop();

        var clampedPort = port == 0 ? 0 : Math.Clamp(port, MinPort, MaxPort);
        TcpListener? listener = null;
        try
        {
            listener = new TcpListener(IPAddress.Loopback, clampedPort);
            listener.Start();

            var cts = new CancellationTokenSource();
            lock (_lock)
            {
                _listener = listener;
                _cts = cts;
                _lastError = null;
                _acceptLoop = Task.Run(() => AcceptLoopAsync(listener, cts.Token));
            }
            return true;
        }
        catch (SocketException ex)
        {
            listener?.Stop();
            lock (_lock)
                _lastError = $"Couldn't bind 127.0.0.1:{clampedPort} ({ex.SocketErrorCode}).";
            return false;
        }
    }

    public void Stop()
    {
        TcpListener? listener;
        CancellationTokenSource? cts;
        Task? acceptLoop;
        lock (_lock)
        {
            listener = _listener;
            cts = _cts;
            acceptLoop = _acceptLoop;
            _listener = null;
            _cts = null;
            _acceptLoop = null;
        }

        if (cts is not null)
        {
            cts.Cancel();
            cts.Dispose();
        }

        listener?.Stop();

        if (acceptLoop is not null)
        {
            try
            {
                _ = acceptLoop.Wait(TimeSpan.FromSeconds(1));
            }
            catch (AggregateException)
            {
            }
        }
    }

    public void Dispose() => Stop();

    internal static async Task<ParsedHttpRequest?> ReadHttpRequestAsync(Stream stream, CancellationToken ct)
    {
        var buffer = new byte[MaxRequestBytes];
        var totalRead = 0;
        var headerEndIndex = -1;

        while (headerEndIndex < 0)
        {
            if (totalRead >= buffer.Length)
                return null;

            var read = await stream.ReadAsync(buffer.AsMemory(totalRead, buffer.Length - totalRead), ct).ConfigureAwait(false);
            if (read == 0)
                return null;

            totalRead += read;
            headerEndIndex = FindHeaderTerminator(buffer.AsSpan(0, totalRead));
        }

        var headerText = Encoding.ASCII.GetString(buffer, 0, headerEndIndex);
        var lines = headerText.Split("\r\n", StringSplitOptions.None);
        if (lines.Length == 0)
            return null;

        var requestLineParts = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (requestLineParts.Length < 2)
            return null;

        var method = requestLineParts[0].ToUpperInvariant();
        var rawTarget = requestLineParts[1];
        var queryIdx = rawTarget.IndexOf('?');
        var path = (queryIdx >= 0 ? rawTarget[..queryIdx] : rawTarget).TrimEnd('/');
        if (path.Length == 0)
            path = "/";

        var contentLength = 0;
        for (var i = 1; i < lines.Length; i++)
        {
            var colon = lines[i].IndexOf(':');
            if (colon <= 0)
                continue;

            var name = lines[i][..colon].Trim();
            if (!name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                continue;

            if (!int.TryParse(lines[i][(colon + 1)..].Trim(), out contentLength) || contentLength < 0)
                return null;

            break;
        }

        var bodyStart = headerEndIndex + 4;
        if (bodyStart + contentLength > MaxRequestBytes)
            return null;

        while (totalRead < bodyStart + contentLength)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(totalRead, bodyStart + contentLength - totalRead), ct).ConfigureAwait(false);
            if (read == 0)
                break;
            totalRead += read;
        }

        var availableBody = Math.Min(contentLength, Math.Max(0, totalRead - bodyStart));
        var body = availableBody > 0 ? Encoding.UTF8.GetString(buffer, bodyStart, availableBody) : string.Empty;
        return new ParsedHttpRequest(method, path, body);
    }

    internal static async Task<(int StatusCode, object Body)> RouteRequestAsync(
        ParsedHttpRequest request,
        ILocalApiHandler handler,
        CancellationToken ct)
    {
        var path = request.Path.ToLowerInvariant();
        switch (path)
        {
            case "/status":
                if (request.Method != "GET")
                    return (405, new { error = "Method not allowed. Use GET." });
                return (200, await handler.GetStatusAsync(ct).ConfigureAwait(false));

            case "/brightness":
                if (request.Method != "POST")
                    return (405, new { error = "Method not allowed. Use POST." });
                if (!TryReadIntProperty(request.Body, "value", out var value))
                    return (400, new { error = "Expected JSON body with integer 'value'." });
                return await handler.SetBrightnessAsync(value, ct).ConfigureAwait(false);

            case "/warmth":
                if (request.Method != "POST")
                    return (405, new { error = "Method not allowed. Use POST." });
                if (!TryReadIntProperty(request.Body, "kelvin", out var kelvin))
                    return (400, new { error = "Expected JSON body with integer 'kelvin'." });
                return await handler.SetWarmthAsync(kelvin, ct).ConfigureAwait(false);

            case "/scene":
                if (request.Method != "POST")
                    return (405, new { error = "Method not allowed. Use POST." });
                if (!TryReadStringProperty(request.Body, "id", out var sceneId) || string.IsNullOrWhiteSpace(sceneId))
                    return (400, new { error = "Expected JSON body with string 'id'." });
                return await handler.ApplySceneAsync(sceneId, ct).ConfigureAwait(false);

            case "/lamp":
                if (request.Method != "POST")
                    return (405, new { error = "Method not allowed. Use POST." });
                if (!TryReadLampPayload(request.Body, out var on, out var brightness))
                    return (400, new { error = "Expected JSON body with 'on' (bool) and/or 'brightness' (int)." });
                return await handler.SetLampAsync(on, brightness, ct).ConfigureAwait(false);

            default:
                return (404, new { error = "Not found." });
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                break;
            }

            _ = HandleClientAsync(client, ct);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
                await using var stream = client.GetStream();

                var request = await ReadHttpRequestAsync(stream, timeoutCts.Token).ConfigureAwait(false);
                var (statusCode, body) = request is null
                    ? (400, (object)new { error = "Malformed HTTP request." })
                    : await RouteRequestAsync(request, _handler, timeoutCts.Token).ConfigureAwait(false);

                await WriteJsonResponseAsync(stream, statusCode, body, timeoutCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
            }
        }
    }

    private static async Task WriteJsonResponseAsync(Stream stream, int statusCode, object body, CancellationToken ct)
    {
        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(body);
        var reason = statusCode switch
        {
            200 => "OK",
            400 => "Bad Request",
            404 => "Not Found",
            405 => "Method Not Allowed",
            502 => "Bad Gateway",
            _ => "Error",
        };
        var headers = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {statusCode} {reason}\r\n" +
            "Content-Type: application/json; charset=utf-8\r\n" +
            $"Content-Length: {jsonBytes.Length}\r\n" +
            "Connection: close\r\n\r\n");
        await stream.WriteAsync(headers, ct).ConfigureAwait(false);
        await stream.WriteAsync(jsonBytes, ct).ConfigureAwait(false);
    }

    private static int FindHeaderTerminator(ReadOnlySpan<byte> data)
    {
        for (var i = 0; i <= data.Length - 4; i++)
        {
            if (data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n')
                return i;
        }
        return -1;
    }

    private static bool TryReadIntProperty(string json, string propertyName, out int value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(json))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return false;

            return doc.RootElement.TryGetProperty(propertyName, out var prop)
                && prop.ValueKind == JsonValueKind.Number
                && prop.TryGetInt32(out value);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryReadStringProperty(string json, string propertyName, out string? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(json))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return false;

            if (!doc.RootElement.TryGetProperty(propertyName, out var prop) || prop.ValueKind != JsonValueKind.String)
                return false;

            value = prop.GetString();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryReadLampPayload(string json, out bool? on, out int? brightness)
    {
        on = null;
        brightness = null;
        if (string.IsNullOrWhiteSpace(json))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return false;

            if (doc.RootElement.TryGetProperty("on", out var onProp))
            {
                if (onProp.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    return false;
                on = onProp.GetBoolean();
            }

            if (doc.RootElement.TryGetProperty("brightness", out var briProp))
            {
                if (briProp.ValueKind != JsonValueKind.Number || !briProp.TryGetInt32(out var parsedBri))
                    return false;
                brightness = parsedBri;
            }

            return on is not null || brightness is not null;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
