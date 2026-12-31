using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace DdcBright.Tests;

public class LocalApiServerTests
{
    [Fact]
    public async Task RouteRequestAsync_HandlesEndpointsValidationAndErrors()
    {
        var handler = new FakeApiHandler();

        var (statusOk, statusBody) = await LocalApiServer.RouteRequestAsync(
            new ParsedHttpRequest("GET", "/status", ""), handler, CancellationToken.None);
        Assert.Equal(200, statusOk);
        Assert.Contains("brightness", JsonSerializer.Serialize(statusBody));

        var (wrongMethod, _) = await LocalApiServer.RouteRequestAsync(
            new ParsedHttpRequest("POST", "/status", ""), handler, CancellationToken.None);
        Assert.Equal(405, wrongMethod);

        var (brightOk, _) = await LocalApiServer.RouteRequestAsync(
            new ParsedHttpRequest("POST", "/brightness", """{"value":42}"""), handler, CancellationToken.None);
        Assert.Equal(200, brightOk);
        Assert.Equal(42, handler.LastBrightness);

        var (badBright, _) = await LocalApiServer.RouteRequestAsync(
            new ParsedHttpRequest("POST", "/brightness", """{"nope":42}"""), handler, CancellationToken.None);
        Assert.Equal(400, badBright);

        var (warmthOk, _) = await LocalApiServer.RouteRequestAsync(
            new ParsedHttpRequest("POST", "/warmth", """{"kelvin":3800}"""), handler, CancellationToken.None);
        Assert.Equal(200, warmthOk);
        Assert.Equal(3800, handler.LastWarmth);

        var (sceneOk, _) = await LocalApiServer.RouteRequestAsync(
            new ParsedHttpRequest("POST", "/scene", """{"id":"reading"}"""), handler, CancellationToken.None);
        Assert.Equal(200, sceneOk);
        Assert.Equal("reading", handler.LastScene);

        var (lampOk, _) = await LocalApiServer.RouteRequestAsync(
            new ParsedHttpRequest("POST", "/lamp", """{"on":true,"brightness":65}"""), handler, CancellationToken.None);
        Assert.Equal(200, lampOk);
        Assert.Equal((true, 65), handler.LastLamp);

        var (badLamp, _) = await LocalApiServer.RouteRequestAsync(
            new ParsedHttpRequest("POST", "/lamp", """{}"""), handler, CancellationToken.None);
        Assert.Equal(400, badLamp);

        var (missing, _) = await LocalApiServer.RouteRequestAsync(
            new ParsedHttpRequest("GET", "/unknown", ""), handler, CancellationToken.None);
        Assert.Equal(404, missing);
    }

    [Fact]
    public async Task LoopbackServer_ServesRealHttpRequestsAndDisposesCleanly()
    {
        var handler = new FakeApiHandler();
        using var server = new LocalApiServer(handler);
        Assert.True(server.Start(0));
        Assert.True(server.IsRunning);
        Assert.NotNull(server.BoundPort);

        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.BoundPort}") };

        var statusResp = await http.GetAsync("/status");
        Assert.Equal(HttpStatusCode.OK, statusResp.StatusCode);
        var statusJson = await statusResp.Content.ReadAsStringAsync();
        Assert.Contains("\"brightness\":55", statusJson);

        using var content = new StringContent("""{"id":"night"}""", Encoding.UTF8, "application/json");
        var sceneResp = await http.PostAsync("/scene", content);
        Assert.Equal(HttpStatusCode.OK, sceneResp.StatusCode);
        Assert.Equal("night", handler.LastScene);

        var notFound = await http.GetAsync("/missing");
        Assert.Equal(HttpStatusCode.NotFound, notFound.StatusCode);

        server.Stop();
        Assert.False(server.IsRunning);
    }

    private sealed class FakeApiHandler : ILocalApiHandler
    {
        public int? LastBrightness { get; private set; }
        public int? LastWarmth { get; private set; }
        public string? LastScene { get; private set; }
        public (bool? On, int? Brightness)? LastLamp { get; private set; }

        public Task<object> GetStatusAsync(CancellationToken ct) =>
            Task.FromResult<object>(new { brightness = 55, colorTempKelvin = 4200 });

        public Task<(int StatusCode, object Body)> SetBrightnessAsync(int value, CancellationToken ct)
        {
            LastBrightness = value;
            return Task.FromResult<(int, object)>((200, new { brightness = value }));
        }

        public Task<(int StatusCode, object Body)> SetWarmthAsync(int kelvin, CancellationToken ct)
        {
            LastWarmth = kelvin;
            return Task.FromResult<(int, object)>((200, new { kelvin }));
        }

        public Task<(int StatusCode, object Body)> ApplySceneAsync(string sceneId, CancellationToken ct)
        {
            LastScene = sceneId;
            return Task.FromResult<(int, object)>((200, new { scene = sceneId }));
        }

        public Task<(int StatusCode, object Body)> SetLampAsync(bool? on, int? brightness, CancellationToken ct)
        {
            LastLamp = (on, brightness);
            return Task.FromResult<(int, object)>((200, new { on, brightness }));
        }
    }
}
