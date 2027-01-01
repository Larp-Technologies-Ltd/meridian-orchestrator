using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Meridian.Infrastructure;

public sealed class Availability(TimeProvider? clock = null)
{
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private long lastSuccess = -1;
    public bool Checked => Interlocked.Read(ref lastSuccess) >= 0;
    public bool LawReady
    {
        get
        {
            var ticks = Interlocked.Read(ref lastSuccess);
            return ticks > 0 && time.GetUtcNow().Ticks - ticks < TimeSpan.FromSeconds(90).Ticks;
        }
    }
    public void Report(bool ready)
    {
        Interlocked.Exchange(ref lastSuccess, ready ? time.GetUtcNow().Ticks : 0);
    }
}

public sealed class LawMonitor(IHttpClientFactory clients, IConfiguration config, Availability status,
    ILogger<LawMonitor> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        do
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            using var client = clients.CreateClient("upstream");
            client.BaseAddress = new Uri(config["Law:BaseUrl"]!);
            var stage = "readiness";
            try
            {
                using (var response = await client.GetAsync("/health/ready", HttpCompletionOption.ResponseHeadersRead, timeout.Token))
                    response.EnsureSuccessStatusCode();
                if (config["Law:BridgeKey"] is { Length: > 0 } key)
                {
                    stage = "heartbeat";
                    using var pulse = new HttpRequestMessage(HttpMethod.Post, "/api/bridge/heartbeat");
                    pulse.Headers.Add("X-Agent-Key", key);
                    using var result = await client.SendAsync(pulse, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                    result.EnsureSuccessStatusCode();
                }
                status.Report(true);
            }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
            {
                if (stoppingToken.IsCancellationRequested) return;
                status.Report(false);
                logger.LogWarning("Law {Stage} failed: {Reason}, HTTP {Code}", stage,
                    e.GetType().Name, (e as HttpRequestException)?.StatusCode);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
