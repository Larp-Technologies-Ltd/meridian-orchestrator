using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Meridian.Tests;

// MeterListener observes the entire process, including other test hosts.
[CollectionDefinition("Routing metrics", DisableParallelization = true)]
public sealed class RoutingMetricsCollection { }

[Collection("Routing metrics")]
public sealed class LoadTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ThreeSlotsRecoverAfterSaturation(bool failFirstBatch)
    {
        var upstream = new BlockingHandler(failFirstBatch);
        var key = new string('t', 40);
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseContentRoot(Path.GetFullPath("../../../../../src/Meridian.Api", AppContext.BaseDirectory))
            .UseSetting("Sites:tech", key).UseSetting("Sites:law", new string('l', 40))
            .UseSetting("Sites:hygiene", new string('h', 40))
            .UseSetting("Law:BaseUrl", "https://example.invalid")
            .UseSetting("Law:AccessKey", new string('a', 40))
            .UseSetting("Law:BridgeKey", new string('b', 40))
            .UseSetting("AI:Nvidia:ApiKey", new string('n', 40))
            .ConfigureServices(s => s.AddHttpClient("upstream").ConfigurePrimaryHttpMessageHandler(() => upstream)));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Agent-Key", key);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var samples = new ConcurrentQueue<Sample>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, owner) =>
        {
            if (instrument.Meter.Name == "Meridian.Routing")
                owner.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((i, value, tags, _) =>
            samples.Enqueue(new(i.Name, value, tags.ToArray())));
        listener.SetMeasurementEventCallback<double>((i, value, tags, _) =>
            samples.Enqueue(new(i.Name, value, tags.ToArray())));
        listener.Start();

        async Task<HttpStatusCode> Ask()
        {
            using var response = await client.PostAsJsonAsync("/api/orchestrator/ask",
                new { site = "tech", target = "tech", question = "private question" }, timeout.Token);
            return response.StatusCode;
        }

        for (var batch = 0; batch < 2; batch++)
        {
            var pending = Enumerable.Range(0, 3).Select(_ => Ask()).ToArray();
            try
            {
                await upstream.Full[batch].Task.WaitAsync(timeout.Token);
                Assert.Equal(HttpStatusCode.TooManyRequests, await Ask());
                Assert.Equal(3 * (batch + 1), upstream.Calls);
            }
            finally
            {
                upstream.Release[batch].TrySetResult();
            }
            var expected = batch == 0 && failFirstBatch ? HttpStatusCode.BadGateway : HttpStatusCode.OK;
            Assert.All(await Task.WhenAll(pending), status => Assert.Equal(expected, status));
        }

        Assert.Equal(12, samples.Count);
        foreach (var name in new[] { "meridian.requests", "meridian.duration" })
        {
            var values = samples.Where(s => s.Name == name).ToArray();
            Assert.Equal(6, values.Length);
            var successes = 0;
            foreach (var sample in values)
            {
                var tags = sample.Tags.ToDictionary(t => t.Key, t => t.Value);
                Assert.Equal(2, tags.Count);
                if (Equals(tags["status"], "Success"))
                {
                    Assert.Equal("tech", tags["agent"]);
                    successes++;
                }
                else
                {
                    Assert.Equal("UpstreamFailure", tags["status"]);
                    Assert.Equal("unresolved", tags["agent"]);
                }
                if (name == "meridian.requests") Assert.Equal(1d, sample.Value);
                else Assert.True(double.IsFinite(sample.Value) && sample.Value >= 0);
            }
            Assert.Equal(failFirstBatch ? 3 : 6, successes);
        }
    }

    private sealed record Sample(string Name, double Value, KeyValuePair<string, object?>[] Tags);

    private sealed class BlockingHandler(bool failFirstBatch) : HttpMessageHandler
    {
        private int calls;
        public int Calls => Volatile.Read(ref calls);
        public TaskCompletionSource[] Full { get; } = [Signal(), Signal()];
        public TaskCompletionSource[] Release { get; } = [Signal(), Signal()];
        private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/health/ready": return new(HttpStatusCode.OK);
                case "/api/bridge/heartbeat": return new(HttpStatusCode.NoContent);
                case "/v1/chat/completions": break;
                default: throw new InvalidOperationException("Unexpected destination");
            }
            var call = Interlocked.Increment(ref calls);
            var batch = (call - 1) / 3;
            if (call % 3 == 0) Full[batch].TrySetResult();
            await Release[batch].Task.WaitAsync(ct);
            if (batch == 0 && failFirstBatch) return new(HttpStatusCode.InternalServerError);
            return new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { choices = new[] { new { message = new { content = "private answer" } } } })
            };
        }
    }
}
