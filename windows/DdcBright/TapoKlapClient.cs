using System.Buffers.Binary;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DdcBright;

/// <summary>
/// Local LAN client for TP-Link Tapo devices speaking the KLAP v2 protocol
/// (including the Tapo L510E v3 warm-white dimmable bulb). Communicates over
/// HTTP port 80 with mutual seed verification and AES-128-CBC + SHA-256 framed
/// payloads. Only sends device_on and brightness (1..100) so dimmable-only
/// bulbs never receive unsupported color or zero-brightness parameters.
/// </summary>
internal sealed class TapoKlapClient : ILampClient
{
    private const string SessionCookieName = "TP_SESSIONID";
    private const string AuthFailedMessage =
        "Tapo authentication failed — check your TP-Link account email and password. If you signed up with Google/Apple, set a password via Forgot Password in the Tapo app.";

    private static string FormatForbiddenMessage(string step) =>
        $"Tapo rejected local access during {step} (HTTP 403). In the Tapo app, toggle Me → Third-Party Services → Third-Party Compatibility off and back on, then retry.";

    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);

    private readonly string _baseUrl;
    private readonly string _email;
    private readonly string _password;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly Func<byte[]> _seedGenerator;
    private readonly SemaphoreSlim _sessionLock = new(1, 1);

    private KlapCipher? _cipher;
    private string? _sessionCookie;

    public TapoKlapClient(string host, string email, string password)
        : this(host, email, password, CreateDefaultHandler(), static () => RandomNumberGenerator.GetBytes(16), disposeHandler: true)
    {
    }

    internal TapoKlapClient(
        string host,
        string email,
        string password,
        HttpMessageHandler handler,
        Func<byte[]>? seedGenerator = null,
        bool disposeHandler = false)
    {
        _baseUrl = NormalizeBaseUrl(host);
        _email = email.Trim();
        _password = password;
        _httpClient = new HttpClient(handler, disposeHandler)
        {
            Timeout = RequestTimeout,
        };
        _ownsHttpClient = true;
        _seedGenerator = seedGenerator ?? (static () => RandomNumberGenerator.GetBytes(16));
    }

    public async Task<LampStatusResult> GetStateAsync(CancellationToken ct = default)
    {
        await _sessionLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var payloadJson = BuildGetDeviceInfoJson(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            var response = await SendEncryptedWithRetryAsync(payloadJson, ct).ConfigureAwait(false);
            if (!response.Success)
                return new LampStatusResult(false, null, response.ErrorMessage!);

            return ParseDeviceInfoResponse(response.Json!);
        }
        finally
        {
            _sessionLock.Release();
        }
    }

    public async Task<LampStatusResult> SetStateAsync(LampState state, CancellationToken ct = default)
    {
        var normalized = RoomLightingController.NormalizeState(state.On, state.BrightnessPercent);
        await _sessionLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var payloadJson = BuildSetDeviceInfoJson(normalized, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            var response = await SendEncryptedWithRetryAsync(payloadJson, ct).ConfigureAwait(false);
            if (!response.Success)
                return new LampStatusResult(false, null, response.ErrorMessage!);

            using var doc = JsonDocument.Parse(response.Json!);
            if (!doc.RootElement.TryGetProperty("error_code", out var codeProp) || codeProp.GetInt32() != 0)
            {
                var errorCode = doc.RootElement.TryGetProperty("error_code", out var ec) ? ec.GetInt32() : -1;
                return new LampStatusResult(false, null, $"Tapo rejected command (error {errorCode}).");
            }

            var message = normalized.On
                ? $"Tapo set to {normalized.BrightnessPercent}%."
                : "Tapo turned off.";
            return new LampStatusResult(true, normalized, message);
        }
        finally
        {
            _sessionLock.Release();
        }
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
            _httpClient.Dispose();
        _sessionLock.Dispose();
    }

    internal static string NormalizeBaseUrl(string host)
    {
        var trimmed = host.Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(trimmed))
            throw new ArgumentException("Host must not be empty.", nameof(host));

        if (!trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            && !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = "http://" + trimmed;
        }

        return trimmed;
    }

    internal static byte[] ComputeAuthHashV2(string email, string password)
    {
        var emailBytes = Encoding.UTF8.GetBytes(email);
        var passwordBytes = Encoding.UTF8.GetBytes(password);

#pragma warning disable CA5350 // TP-Link KLAP v2 wire protocol mandates SHA-1 for credential hashing.
        var emailHash = SHA1.HashData(emailBytes);
        var passwordHash = SHA1.HashData(passwordBytes);
#pragma warning restore CA5350

        return SHA256.HashData([.. emailHash, .. passwordHash]);
    }

    internal static byte[] ComputeHandshakeServerHash(ReadOnlySpan<byte> localSeed, ReadOnlySpan<byte> remoteSeed, ReadOnlySpan<byte> authHash)
    {
        var combined = new byte[localSeed.Length + remoteSeed.Length + authHash.Length];
        localSeed.CopyTo(combined);
        remoteSeed.CopyTo(combined.AsSpan(localSeed.Length));
        authHash.CopyTo(combined.AsSpan(localSeed.Length + remoteSeed.Length));
        return SHA256.HashData(combined);
    }

    internal static byte[] ComputeHandshakeClientHash(ReadOnlySpan<byte> remoteSeed, ReadOnlySpan<byte> localSeed, ReadOnlySpan<byte> authHash)
    {
        var combined = new byte[remoteSeed.Length + localSeed.Length + authHash.Length];
        remoteSeed.CopyTo(combined);
        localSeed.CopyTo(combined.AsSpan(remoteSeed.Length));
        authHash.CopyTo(combined.AsSpan(remoteSeed.Length + localSeed.Length));
        return SHA256.HashData(combined);
    }

    internal static string BuildGetDeviceInfoJson(long unixTimeMs) =>
        JsonSerializer.Serialize(new
        {
            method = "get_device_info",
            requestTimeMils = unixTimeMs,
        });

    internal static string BuildSetDeviceInfoJson(LampState state, long unixTimeMs)
    {
        if (!state.On || state.BrightnessPercent <= 0)
        {
            return JsonSerializer.Serialize(new
            {
                method = "set_device_info",
                @params = new { device_on = false },
                requestTimeMils = unixTimeMs,
            });
        }

        // L510E accepts brightness 1..100 only (never 0) and is fixed 2700K warm white.
        var brightness = Math.Clamp(state.BrightnessPercent, 1, 100);
        return JsonSerializer.Serialize(new
        {
            method = "set_device_info",
            @params = new { device_on = true, brightness },
            requestTimeMils = unixTimeMs,
        });
    }

    internal static LampStatusResult ParseDeviceInfoResponse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("error_code", out var errorCodeProp) || errorCodeProp.GetInt32() != 0)
        {
            var code = root.TryGetProperty("error_code", out var ec) ? ec.GetInt32() : -1;
            return new LampStatusResult(false, null, $"Tapo returned error {code}.");
        }

        if (!root.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object)
            return new LampStatusResult(false, null, "Tapo response is missing device info.");

        var isOn = result.TryGetProperty("device_on", out var onProp) && onProp.GetBoolean();
        var brightness = result.TryGetProperty("brightness", out var briProp) && briProp.TryGetInt32(out var parsedBri)
            ? Math.Clamp(parsedBri, 1, 100)
            : 100;
        var model = result.TryGetProperty("model", out var modelProp) ? modelProp.GetString() : null;
        var nickname = result.TryGetProperty("nickname", out var nickProp)
            ? DecodeNickname(nickProp.GetString())
            : null;

        var displayName = !string.IsNullOrWhiteSpace(nickname)
            ? (!string.IsNullOrWhiteSpace(model) ? $"{nickname} ({model})" : nickname)
            : (!string.IsNullOrWhiteSpace(model) ? $"Tapo {model}" : "Tapo bulb");

        var state = isOn ? new LampState(true, brightness) : new LampState(false, 0);
        var status = isOn ? $"{displayName} OK — on ({brightness}%)." : $"{displayName} OK — off.";
        return new LampStatusResult(true, state, status, displayName);
    }

    internal static string? DecodeNickname(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        try
        {
            var bytes = Convert.FromBase64String(raw);
            return Encoding.UTF8.GetString(bytes);
        }
        catch (FormatException)
        {
            return raw;
        }
    }

    internal static string? ExtractSessionCookie(HttpResponseHeaders headers)
    {
        if (!headers.TryGetValues("Set-Cookie", out var values))
            return null;

        foreach (var header in values)
        {
            var pair = header.Split(';', 2)[0].Trim();
            if (pair.StartsWith(SessionCookieName + "=", StringComparison.OrdinalIgnoreCase))
            {
                var value = pair[(SessionCookieName.Length + 1)..].Trim();
                return value.Length > 0 ? $"{SessionCookieName}={value}" : null;
            }
        }

        return null;
    }

    private async Task<RawCommandResult> SendEncryptedWithRetryAsync(string payloadJson, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (_cipher is null || _sessionCookie is null)
            {
                var handshakeError = await HandshakeAsync(ct).ConfigureAwait(false);
                if (handshakeError is not null)
                    return RawCommandResult.Fail(handshakeError);
            }

            var cipher = _cipher!;
            var cookie = _sessionCookie!;
            var plaintext = Encoding.UTF8.GetBytes(payloadJson);
            var encryptedFrame = cipher.Encrypt(plaintext, out var seq);

            using var request = CreateBinaryPost($"{_baseUrl}/app/request?seq={seq}", encryptedFrame, cookie);
            using var response = await _httpClient.SendAsync(request, ct).ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.Forbidden)
            {
                ClearSession();
                if (attempt == 0)
                    continue;

                return RawCommandResult.Fail(FormatForbiddenMessage("request"));
            }

            if (!response.IsSuccessStatusCode)
            {
                ClearSession();
                if (attempt == 0)
                    continue;

                return RawCommandResult.Fail($"Tapo request failed (HTTP {(int)response.StatusCode}).");
            }

            var responseBytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            if (!cipher.TryDecrypt(responseBytes, seq, out var decrypted))
            {
                ClearSession();
                return RawCommandResult.Fail("Tapo returned an invalid encrypted response.");
            }

            return RawCommandResult.Ok(Encoding.UTF8.GetString(decrypted));
        }

        return RawCommandResult.Fail("Tapo request failed after re-authentication.");
    }

    private async Task<string?> HandshakeAsync(CancellationToken ct)
    {
        ClearSession();

        var localSeed = _seedGenerator();
        if (localSeed.Length != 16)
            throw new InvalidOperationException("KLAP local seed must be exactly 16 bytes.");

        using var hs1Request = CreateBinaryPost($"{_baseUrl}/app/handshake1", localSeed, cookie: null);
        using var hs1Response = await _httpClient.SendAsync(hs1Request, ct).ConfigureAwait(false);

        if (hs1Response.StatusCode == HttpStatusCode.Forbidden)
            return FormatForbiddenMessage("handshake1");

        if (!hs1Response.IsSuccessStatusCode)
            return $"Tapo handshake1 failed (HTTP {(int)hs1Response.StatusCode}). Ensure the IP points to a Tapo device.";

        var hs1Body = await hs1Response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        if (hs1Body.Length < 48)
            return "Unexpected Tapo handshake1 response. This device may not support KLAP v2.";

        var remoteSeed = hs1Body[..16];
        var serverHash = hs1Body[16..48];

        var authHash = ComputeAuthHashV2(_email, _password);
        var expectedServerHash = ComputeHandshakeServerHash(localSeed, remoteSeed, authHash);
        if (!CryptographicOperations.FixedTimeEquals(serverHash, expectedServerHash))
        {
            var loweredEmail = _email.ToLowerInvariant();
            if (!string.Equals(_email, loweredEmail, StringComparison.Ordinal))
            {
                var lowerAuthHash = ComputeAuthHashV2(loweredEmail, _password);
                var lowerExpected = ComputeHandshakeServerHash(localSeed, remoteSeed, lowerAuthHash);
                if (CryptographicOperations.FixedTimeEquals(serverHash, lowerExpected))
                {
                    authHash = lowerAuthHash;
                }
                else
                {
                    return AuthFailedMessage;
                }
            }
            else
            {
                return AuthFailedMessage;
            }
        }

        var sessionCookie = ExtractSessionCookie(hs1Response.Headers);
        if (sessionCookie is null)
            return "Tapo handshake1 did not return a TP_SESSIONID cookie.";

        var clientHash = ComputeHandshakeClientHash(remoteSeed, localSeed, authHash);
        using var hs2Request = CreateBinaryPost($"{_baseUrl}/app/handshake2", clientHash, sessionCookie);
        using var hs2Response = await _httpClient.SendAsync(hs2Request, ct).ConfigureAwait(false);

        if (hs2Response.StatusCode == HttpStatusCode.Forbidden)
            return FormatForbiddenMessage("handshake2");

        if (!hs2Response.IsSuccessStatusCode)
            return $"Tapo handshake2 failed (HTTP {(int)hs2Response.StatusCode}).";

        _sessionCookie = sessionCookie;
        _cipher = KlapCipher.Derive(localSeed, remoteSeed, authHash);
        return null;
    }

    private void ClearSession()
    {
        _cipher = null;
        _sessionCookie = null;
    }

    private static HttpRequestMessage CreateBinaryPost(string url, byte[] body, string? cookie)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new ByteArrayContent(body),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        if (!string.IsNullOrEmpty(cookie))
            request.Headers.TryAddWithoutValidation("Cookie", cookie);
        return request;
    }

    private static HttpClientHandler CreateDefaultHandler() => new()
    {
        UseCookies = false,
    };

    private sealed record RawCommandResult(bool Success, string? Json, string? ErrorMessage)
    {
        public static RawCommandResult Ok(string json) => new(true, json, null);
        public static RawCommandResult Fail(string message) => new(false, null, message);
    }

    /// <summary>Pure KLAP v2 session cipher (AES-128-CBC + PKCS7 + SHA-256 signature).</summary>
    internal sealed class KlapCipher
    {
        private readonly byte[] _key;
        private readonly byte[] _sig;
        private readonly byte[] _ivPrefix;
        private int _seq;

        private KlapCipher(byte[] key, byte[] sig, byte[] ivPrefix, int initialSeq)
        {
            _key = key;
            _sig = sig;
            _ivPrefix = ivPrefix;
            _seq = initialSeq;
        }

        internal int CurrentSequence => _seq;

        internal static KlapCipher Derive(ReadOnlySpan<byte> localSeed, ReadOnlySpan<byte> remoteSeed, ReadOnlySpan<byte> authHash)
        {
            var shared = new byte[localSeed.Length + remoteSeed.Length + authHash.Length];
            localSeed.CopyTo(shared);
            remoteSeed.CopyTo(shared.AsSpan(localSeed.Length));
            authHash.CopyTo(shared.AsSpan(localSeed.Length + remoteSeed.Length));

            var key = SHA256.HashData([.. "lsk"u8, .. shared])[..16];
            var sig = SHA256.HashData([.. "ldk"u8, .. shared])[..28];
            var fullIv = SHA256.HashData([.. "iv"u8, .. shared]);
            var ivPrefix = fullIv[..12];
            var initialSeq = BinaryPrimitives.ReadInt32BigEndian(fullIv.AsSpan(28, 4));
            return new KlapCipher(key, sig, ivPrefix, initialSeq);
        }

        internal byte[] Encrypt(ReadOnlySpan<byte> plaintext, out int seq)
        {
            seq = unchecked(++_seq);
            var (seqBytes, iv) = BuildSequenceParts(seq);

            using var aes = Aes.Create();
            aes.Key = _key;
            var ciphertext = aes.EncryptCbc(plaintext, iv, PaddingMode.PKCS7);
            var signature = ComputeSignature(seqBytes, ciphertext);

            var frame = new byte[signature.Length + ciphertext.Length];
            signature.CopyTo(frame.AsSpan());
            ciphertext.CopyTo(frame.AsSpan(signature.Length));
            return frame;
        }

        internal bool TryDecrypt(ReadOnlySpan<byte> frame, int seq, out byte[] plaintext)
        {
            plaintext = [];
            if (frame.Length < 48 || (frame.Length - 32) % 16 != 0)
                return false;

            var (seqBytes, iv) = BuildSequenceParts(seq);
            var signature = frame[..32];
            var ciphertext = frame[32..];
            var expectedSignature = ComputeSignature(seqBytes, ciphertext);

            if (!CryptographicOperations.FixedTimeEquals(signature, expectedSignature))
                return false;

            try
            {
                using var aes = Aes.Create();
                aes.Key = _key;
                plaintext = aes.DecryptCbc(ciphertext, iv, PaddingMode.PKCS7);
                return true;
            }
            catch (CryptographicException)
            {
                return false;
            }
        }

        private (byte[] SeqBytes, byte[] Iv) BuildSequenceParts(int seq)
        {
            var seqBytes = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(seqBytes, seq);

            var iv = new byte[16];
            _ivPrefix.CopyTo(iv, 0);
            seqBytes.CopyTo(iv, 12);
            return (seqBytes, iv);
        }

        private byte[] ComputeSignature(ReadOnlySpan<byte> seqBytes, ReadOnlySpan<byte> ciphertext)
        {
            var input = new byte[_sig.Length + seqBytes.Length + ciphertext.Length];
            _sig.CopyTo(input.AsSpan());
            seqBytes.CopyTo(input.AsSpan(_sig.Length));
            ciphertext.CopyTo(input.AsSpan(_sig.Length + seqBytes.Length));
            return SHA256.HashData(input);
        }
    }
}
