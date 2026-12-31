using System.Net;
using System.Net.Http;
using System.Text;

namespace DdcBright.Tests;

public class RoomLightingTests
{
    [Fact]
    public async Task HomeAssistantClient_ParsesStateCallsServicesAndReadsLux()
    {
        string? lastMethod = null;
        string? lastPath = null;
        string? lastBody = null;
        string? lastAuth = null;

        using var handler = new StubHandler(async req =>
        {
            lastMethod = req.Method.Method;
            lastPath = req.RequestUri!.AbsolutePath;
            lastAuth = req.Headers.Authorization?.ToString();
            lastBody = req.Content is null ? null : await req.Content.ReadAsStringAsync();

            if (lastPath == "/api/states/light.desk")
            {
                return JsonResponse("""{"state":"on","attributes":{"friendly_name":"Desk Lamp","brightness":128}}""");
            }
            if (lastPath == "/api/states/sensor.room_lux")
            {
                return JsonResponse("""{"state":"245.5"}""");
            }
            if (lastPath == "/api/states/sensor.bad_lux")
            {
                return JsonResponse("""{"state":"unavailable"}""");
            }
            if (lastPath is "/api/services/light/turn_on" or "/api/services/light/turn_off")
            {
                return JsonResponse("[]");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var client = new HomeAssistantClient("http://ha.local:8123/", "tok123", "light.desk", handler);

        var state = await client.GetStateAsync();
        Assert.True(state.Success);
        Assert.Equal("Bearer tok123", lastAuth);
        Assert.Equal(new LampState(true, 50), state.State);
        Assert.Equal("Desk Lamp", state.DeviceName);

        var turnOn = await client.SetStateAsync(new LampState(true, 70));
        Assert.True(turnOn.Success);
        Assert.Equal("POST", lastMethod);
        Assert.Equal("/api/services/light/turn_on", lastPath);
        Assert.Contains("\"brightness_pct\":70", lastBody);

        var turnOff = await client.SetStateAsync(new LampState(false, 0));
        Assert.True(turnOff.Success);
        Assert.Equal("/api/services/light/turn_off", lastPath);
        Assert.DoesNotContain("brightness", lastBody);

        Assert.Equal(245.5f, await client.ReadLuxAsync("sensor.room_lux"));
        Assert.Null(await client.ReadLuxAsync("sensor.bad_lux"));
    }

    [Fact]
    public async Task HomeAssistantClient_ReportsAuthAndMissingEntityErrors()
    {
        using var unauthHandler = new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)));
        using var unauthClient = new HomeAssistantClient("ha.local:8123", "bad", "light.desk", unauthHandler);
        var unauthResult = await unauthClient.GetStateAsync();
        Assert.False(unauthResult.Success);
        Assert.Contains("401", unauthResult.Message);

        using var missingHandler = new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)));
        using var missingClient = new HomeAssistantClient("ha.local:8123", "tok", "light.missing", missingHandler);
        var missingResult = await missingClient.GetStateAsync();
        Assert.False(missingResult.Success);
        Assert.Contains("not found", missingResult.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task WledClient_GetsAndSetsJsonState()
    {
        string? lastBody = null;
        using var handler = new StubHandler(async req =>
        {
            lastBody = req.Content is null ? null : await req.Content.ReadAsStringAsync();
            return JsonResponse("""{"on":true,"bri":128}""");
        });

        using var client = new WledClient("192.168.1.60", handler);
        var state = await client.GetStateAsync();
        Assert.True(state.Success);
        Assert.Equal(new LampState(true, 50), state.State);

        var setOn = await client.SetStateAsync(new LampState(true, 100));
        Assert.True(setOn.Success);
        Assert.Contains("\"bri\":255", lastBody);

        var setOff = await client.SetStateAsync(new LampState(false, 0));
        Assert.True(setOff.Success);
        Assert.Equal("""{"on":false}""", lastBody);
    }

    [Fact]
    public async Task RoomLightingController_NormalizesTracksCooldownAndInvalidatesClient()
    {
        var now = new DateTime(2026, 12, 31, 12, 0, 0, DateTimeKind.Utc);
        var created = 0;
        var disposed = 0;
        FakeLampClient? active = null;

        var settings = new Settings
        {
            RoomLightingEnabled = true,
            RoomLightingProvider = RoomLightingProvider.Wled,
            WledHost = "192.168.1.60",
        };

        using var controller = new RoomLightingController(
            settings,
            _ =>
            {
                created++;
                active = new FakeLampClient(() => disposed++);
                return active;
            },
            () => now);

        Assert.False(controller.IsWithinAmbientCooldown());

        var setRes = await controller.SetStateAsync(true, 140);
        Assert.True(setRes.Success);
        Assert.Equal(new LampState(true, 100), active!.LastSet);
        Assert.Equal(100, controller.LastNonZeroBrightness);
        Assert.True(controller.IsWithinAmbientCooldown());

        now = now.AddSeconds(10);
        Assert.True(controller.IsWithinAmbientCooldown());
        now = now.AddSeconds(6);
        Assert.False(controller.IsWithinAmbientCooldown());

        _ = await controller.SetBrightnessPercentAsync(0);
        Assert.Equal(new LampState(false, 0), active.LastSet);
        Assert.Equal(100, controller.LastNonZeroBrightness);

        settings.WledHost = "192.168.1.61";
        _ = await controller.GetStateAsync();
        Assert.Equal(2, created);
        Assert.Equal(1, disposed);

        settings.RoomLightingEnabled = false;
        var disabled = await controller.SetStateAsync(true, 50);
        Assert.False(disabled.Success);
    }

    [Fact]
    public void SecretProtector_HandlesEmptyPlaintextInvalidAndRoundTrips()
    {
        Assert.Equal(string.Empty, SecretProtector.Protect(null));
        Assert.Equal(string.Empty, SecretProtector.Protect(string.Empty));
        Assert.Equal(string.Empty, SecretProtector.Unprotect(null));
        Assert.Equal("legacy-plain", SecretProtector.Unprotect("legacy-plain"));
        Assert.Equal(string.Empty, SecretProtector.Unprotect("dpapi:!!!not-base64!!!"));

        var protectedValue = SecretProtector.Protect("super-secret-value");
        if (OperatingSystem.IsWindows())
        {
            Assert.True(SecretProtector.IsProtected(protectedValue));
            Assert.DoesNotContain("super-secret-value", protectedValue);
            Assert.Equal("super-secret-value", SecretProtector.Unprotect(protectedValue));
        }
    }

    private sealed class FakeLampClient(Action onDispose) : ILampClient
    {
        public LampState? LastSet { get; private set; }

        public Task<LampStatusResult> GetStateAsync(CancellationToken ct = default) =>
            Task.FromResult(new LampStatusResult(true, LastSet ?? new LampState(false, 0), "OK"));

        public Task<LampStatusResult> SetStateAsync(LampState state, CancellationToken ct = default)
        {
            LastSet = state;
            return Task.FromResult(new LampStatusResult(true, state, "OK"));
        }

        public void Dispose() => onDispose();
    }

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request);
    }

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };
}
