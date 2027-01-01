using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace Meridian.Infrastructure;

public sealed class Availability
{
    private long lastSuccess;
    public volatile bool Checked;
    public bool LawReady => DateTime.UtcNow.Ticks - Interlocked.Read(ref lastSuccess) < TimeSpan.FromSeconds(75).Ticks;
    public void Report(bool ready)
    {
        Interlocked.Exchange(ref lastSuccess, ready ? DateTime.UtcNow.Ticks : 0);
        Checked = true;
    }
}

public sealed class LawMonitor(IHttpClientFactory clients, IConfiguration config, Availability status) : BackgroundService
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
            try
            {
                using var response = await client.GetAsync("/health/ready", timeout.Token);
                status.Report(response.IsSuccessStatusCode);
                if (status.LawReady && config["Law:BridgeKey"] is { Length: > 0 } key)
                {
                    using var pulse = new HttpRequestMessage(HttpMethod.Post, "/api/bridge/heartbeat");
                    pulse.Headers.Add("X-Agent-Key", key);
                    using var result = await client.SendAsync(pulse, timeout.Token);
                    result.EnsureSuccessStatusCode();
                }
            }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
            {
                status.Report(false);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
