using System.Buffers.Binary;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DdcBright.Tests;

public class TapoKlapClientTests
{
    [Fact]
    public void ComputeAuthHashV2_MatchesKlapV2Formula()
    {
        const string email = "user@example.com";
        const string password = "secret-password";

#pragma warning disable CA5350 // Verify against TP-Link KLAP v2 protocol specification.
        var expected = SHA256.HashData([
            .. SHA1.HashData(Encoding.UTF8.GetBytes(email)),
            .. SHA1.HashData(Encoding.UTF8.GetBytes(password)),
        ]);
#pragma warning restore CA5350

        Assert.Equal(expected, TapoKlapClient.ComputeAuthHashV2(email, password));
    }

    [Fact]
    public void KlapCipher_RoundTripsPayloadAndDetectsTampering()
    {
        var localSeed = Enumerable.Range(0, 16).Select(i => (byte)i).ToArray();
        var remoteSeed = Enumerable.Range(16, 16).Select(i => (byte)i).ToArray();
        var authHash = TapoKlapClient.ComputeAuthHashV2("user@example.com", "pw123");

        var clientCipher = TapoKlapClient.KlapCipher.Derive(localSeed, remoteSeed, authHash);
        var serverCipher = TapoKlapClient.KlapCipher.Derive(localSeed, remoteSeed, authHash);

        var shared = new byte[localSeed.Length + remoteSeed.Length + authHash.Length];
        localSeed.CopyTo(shared, 0);
        remoteSeed.CopyTo(shared, 16);
        authHash.CopyTo(shared, 32);
        var expectedInitialSeq = BinaryPrimitives.ReadInt32BigEndian(SHA256.HashData([.. "iv"u8, .. shared]).AsSpan(28, 4));
        Assert.Equal(expectedInitialSeq, clientCipher.CurrentSequence);

        var plaintext = Encoding.UTF8.GetBytes("""{"method":"get_device_info"}""");
        var frame = clientCipher.Encrypt(plaintext, out var seq);
        Assert.Equal(unchecked(expectedInitialSeq + 1), seq);

        Assert.True(serverCipher.TryDecrypt(frame, seq, out var decrypted));
        Assert.Equal(plaintext, decrypted);

        var tampered = (byte[])frame.Clone();
        tampered[0] ^= 0xFF;
        Assert.False(serverCipher.TryDecrypt(tampered, seq, out _));
        Assert.False(serverCipher.TryDecrypt(frame, unchecked(seq + 1), out _));
    }

    [Fact]
    public void BuildSetDeviceInfoJson_OmitsBrightnessWhenOffAndClampsWhenOn()
    {
        using var offDoc = JsonDocument.Parse(TapoKlapClient.BuildSetDeviceInfoJson(new LampState(false, 0), 1000));
        var offParams = offDoc.RootElement.GetProperty("params");
        Assert.False(offParams.GetProperty("device_on").GetBoolean());
        Assert.False(offParams.TryGetProperty("brightness", out _));
        Assert.False(offParams.TryGetProperty("color_temp", out _));

        using var onDoc = JsonDocument.Parse(TapoKlapClient.BuildSetDeviceInfoJson(new LampState(true, 150), 2000));
        var onParams = onDoc.RootElement.GetProperty("params");
        Assert.True(onParams.GetProperty("device_on").GetBoolean());
        Assert.Equal(100, onParams.GetProperty("brightness").GetInt32());
        Assert.False(onParams.TryGetProperty("color_temp", out _));
    }

    [Fact]
    public async Task GetAndSetState_CompletesHandshakeLowercaseFallbackAndRehandshakesOn403()
    {
        var localSeed = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
        var remoteSeed = Enumerable.Range(101, 16).Select(i => (byte)i).ToArray();
        var server = new MockTapoServer("user@example.com", "pw123", remoteSeed);

        using var client = new TapoKlapClient(
            "192.168.1.50",
            "User@Example.com",
            "pw123",
            server,
            () => localSeed,
            disposeHandler: false);

        var info = await client.GetStateAsync();
        Assert.True(info.Success);
        Assert.Equal(new LampState(true, 45), info.State);
        Assert.Equal("Desk Lamp (L510E)", info.DeviceName);

        server.ForceNextRequestForbidden = true;
        var setOff = await client.SetStateAsync(new LampState(false, 0));
        Assert.True(setOff.Success);
        Assert.Equal(new LampState(false, 0), setOff.State);
        Assert.Equal(2, server.Handshake1Count);
        Assert.Contains("\"device_on\":false", server.LastDecryptedRequestJson);
        Assert.DoesNotContain("\"brightness\"", server.LastDecryptedRequestJson);
    }

    [Fact]
    public async Task Handshake1Forbidden_ReturnsThirdPartyCompatibilityGuidance()
    {
        using var handler = new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)));
        using var client = new TapoKlapClient("192.168.1.50", "user@example.com", "pw123", handler);

        var result = await client.GetStateAsync();

        Assert.False(result.Success);
        Assert.Contains("handshake1", result.Message);
        Assert.Contains("Third-Party Compatibility", result.Message);
    }

    [Fact]
    public async Task Handshake2Forbidden_IncludesStepNameAndThirdPartyGuidance()
    {
        var localSeed = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
        var remoteSeed = Enumerable.Range(101, 16).Select(i => (byte)i).ToArray();
        var server = new MockTapoServer("user@example.com", "pw123", remoteSeed)
        {
            ForceHandshake2Forbidden = true,
        };

        using var client = new TapoKlapClient("192.168.1.50", "user@example.com", "pw123", server, () => localSeed);
        var result = await client.GetStateAsync();

        Assert.False(result.Success);
        Assert.Contains("handshake2", result.Message);
        Assert.Contains("Third-Party Compatibility", result.Message);
    }

    [Fact]
    public async Task Handshake1WrongPassword_ReturnsAuthFailure()
    {
        var localSeed = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
        var remoteSeed = Enumerable.Range(101, 16).Select(i => (byte)i).ToArray();
        var server = new MockTapoServer("user@example.com", "correct-password", remoteSeed);

        using var client = new TapoKlapClient("192.168.1.50", "user@example.com", "wrong-password", server, () => localSeed);
        var result = await client.GetStateAsync();

        Assert.False(result.Success);
        Assert.Contains("authentication failed", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class MockTapoServer(string email, string password, byte[] remoteSeed) : HttpMessageHandler
    {
        private readonly byte[] _authHash = TapoKlapClient.ComputeAuthHashV2(email, password);
        private byte[]? _localSeed;
        private TapoKlapClient.KlapCipher? _clientCipher;
        private TapoKlapClient.KlapCipher? _serverCipher;
        private string? _sessionId;

        public int Handshake1Count { get; private set; }
        public bool ForceHandshake2Forbidden { get; set; }
        public bool ForceNextRequestForbidden { get; set; }
        public string? LastDecryptedRequestJson { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = await request.Content!.ReadAsByteArrayAsync(cancellationToken);

            if (path == "/app/handshake1")
            {
                Handshake1Count++;
                _localSeed = body;
                _sessionId = $"SID{Handshake1Count}";
                var serverHash = TapoKlapClient.ComputeHandshakeServerHash(_localSeed, remoteSeed, _authHash);
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent([.. remoteSeed, .. serverHash]),
                };
                response.Headers.TryAddWithoutValidation("Set-Cookie", $"TP_SESSIONID={_sessionId}; TIMEOUT=86400");
                return response;
            }

            if (path == "/app/handshake2")
            {
                if (ForceHandshake2Forbidden)
                    return new HttpResponseMessage(HttpStatusCode.Forbidden);

                var cookie = request.Headers.GetValues("Cookie").Single();
                Assert.Equal($"TP_SESSIONID={_sessionId}", cookie);
                var expectedClientHash = TapoKlapClient.ComputeHandshakeClientHash(remoteSeed, _localSeed!, _authHash);
                if (!expectedClientHash.SequenceEqual(body))
                    return new HttpResponseMessage(HttpStatusCode.Forbidden);

                _clientCipher = TapoKlapClient.KlapCipher.Derive(_localSeed!, remoteSeed, _authHash);
                _serverCipher = TapoKlapClient.KlapCipher.Derive(_localSeed!, remoteSeed, _authHash);
                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            if (path == "/app/request")
            {
                if (ForceNextRequestForbidden)
                {
                    ForceNextRequestForbidden = false;
                    return new HttpResponseMessage(HttpStatusCode.Forbidden);
                }

                var query = request.RequestUri.Query;
                var seq = int.Parse(query["?seq=".Length..]);
                Assert.True(_clientCipher!.TryDecrypt(body, seq, out var plaintext));
                LastDecryptedRequestJson = Encoding.UTF8.GetString(plaintext);

                using var doc = JsonDocument.Parse(LastDecryptedRequestJson);
                var method = doc.RootElement.GetProperty("method").GetString();
                string replyJson;
                if (method == "get_device_info")
                {
                    var nicknameB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("Desk Lamp"));
                    replyJson = JsonSerializer.Serialize(new
                    {
                        error_code = 0,
                        result = new { device_on = true, brightness = 45, model = "L510E", nickname = nicknameB64 },
                    });
                }
                else
                {
                    replyJson = """{"error_code":0}""";
                }

                var encryptedReply = _serverCipher!.Encrypt(Encoding.UTF8.GetBytes(replyJson), out var replySeq);
                Assert.Equal(seq, replySeq);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(encryptedReply),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request);
    }
}
