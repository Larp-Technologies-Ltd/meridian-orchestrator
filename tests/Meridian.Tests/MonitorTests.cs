using System.Diagnostics;
using Meridian.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Tests;

// LawMonitor is the only component that turns Law health into /health/ready;
// its probe cadence and failure coupling are load-bearing for the fleet.
public sealed class MonitorTests
{
    [Fact]
    public async Task LawBecomesReadyAfterSuccessfulProbeWithoutBridgeKey()
    {
        using var handler = new ProbeHandler(("/health/ready", System.Net.HttpStatusCode.OK));
        var status = new Availability();
        using var monitor = await Start(handler, Config(), status);
        Assert.True(await WaitFor(() => status.Checked));
        Assert.True(status.LawReady);
        Assert.Equal(new[] { "/health/ready" }, handler.Paths);
    }

    [Fact]
    public async Task FailedBridgeHeartbeatKeepsLawUnready()
    {
        using var handler = new ProbeHandler(
            ("/health/ready", System.Net.HttpStatusCode.OK),
            ("/api/bridge/heartbeat", System.Net.HttpStatusCode.NotFound));
        var status = new Availability();
        using var monitor = await Start(handler, Config(("Law:BridgeKey", new string('b', 40))), status);
        Assert.True(await WaitFor(() => status.Checked));
        Assert.False(status.LawReady);
        Assert.Contains("/api/bridge/heartbeat", handler.Paths);
    }

    [Fact]
    public async Task SuccessfulBridgeHeartbeatMarksReady()
    {
        using var handler = new ProbeHandler(
            ("/health/ready", System.Net.HttpStatusCode.OK),
            ("/api/bridge/heartbeat", System.Net.HttpStatusCode.NoContent));
        var status = new Availability();
        using var monitor = await Start(handler, Config(("Law:BridgeKey", new string('b', 40))), status);
        Assert.True(await WaitFor(() => status.LawReady));
    }

    [Fact]
    public async Task LawFailureClearsReadiness()
    {
        using var handler = new ProbeHandler(("/health/ready", System.Net.HttpStatusCode.InternalServerError));
        var status = new Availability();
        using var monitor = await Start(handler, Config(), status);
        Assert.True(await WaitFor(() => status.Checked));
        Assert.False(status.LawReady);
    }

    [Fact]
    public async Task StoppingIsGraceful()
    {
        using var handler = new ProbeHandler(("/health/ready", System.Net.HttpStatusCode.OK));
        using var monitor = await Start(handler, Config(), new Availability());
        await monitor.StopAsync(CancellationToken.None);
    }

    private static async Task<LawMonitor> Start(HttpMessageHandler handler, IConfiguration config, Availability status)
    {
        var monitor = new LawMonitor(new Clients(handler), config, status, NullLogger<LawMonitor>.Instance);
        await monitor.StartAsync(CancellationToken.None);
        return monitor;
    }

    private static IConfiguration Config(params (string Key, string Value)[] values)
    {
        var data = new Dictionary<string, string?> { ["Law:BaseUrl"] = "https://example.invalid" };
        foreach (var (key, value) in values)
            data[key] = value;
        return new ConfigurationBuilder().AddInMemoryCollection(data).Build();
    }

    private static async Task<bool> WaitFor(Func<bool> condition, int milliseconds = 10_000)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.ElapsedMilliseconds < milliseconds && !condition())
            await Task.Delay(50);
        return condition();
    }

    private sealed class Clients(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, false);
    }

    private sealed class ProbeHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, System.Net.HttpStatusCode> _routes;
        public List<string> Paths { get; } = [];

        public ProbeHandler(params (string Path, System.Net.HttpStatusCode Status)[] routes) =>
            _routes = routes.ToDictionary(route => route.Path, route => route.Status);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            lock (Paths) Paths.Add(path);
            return Task.FromResult(new HttpResponseMessage(_routes.GetValueOrDefault(path, System.Net.HttpStatusCode.NotFound)));
        }
    }
}