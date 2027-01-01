using System.Net;
using System.Net.Http.Headers;
using Meridian.Infrastructure;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Meridian.Tests;

public sealed class UpstreamRetryTests
{
    [Fact]
    public async Task FourthRateLimitEndsRetries()
    {
        using var fake = new RateLimited();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            Create(fake).Complete("system", "question", 32, deadline.Token));

        Assert.Equal(HttpStatusCode.TooManyRequests, error.StatusCode);
        Assert.Equal(4, fake.Calls);
    }

    [Fact]
    public async Task RetryAfterExceedingRemainingBudgetStopsAtSecondResponse()
    {
        using var fake = new RateLimited(2, 14);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            Create(fake).Complete("system", "question", 32, deadline.Token));

        Assert.Equal(HttpStatusCode.TooManyRequests, error.StatusCode);
        Assert.Equal(2, fake.Calls);
    }

    [Fact]
    public async Task CancellationDuringBackoffPreventsNextRequest()
    {
        using var fake = new RateLimited(10);
        using var cts = new CancellationTokenSource();
        var completion = Create(fake).Complete("system", "question", 32, cts.Token);

        // The handler completes synchronously, so the first pending await is the delay.
        Assert.Equal(1, fake.Calls);
        Assert.False(completion.IsCompleted);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            completion.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(1, fake.Calls);
    }

    private static Upstream Create(IHttpClientFactory clients) =>
        new(clients, new ConfigurationManager { ["AI:Nvidia:ApiKey"] = "test" });

    private sealed class RateLimited(params int[] retryAfterSeconds) : HttpMessageHandler, IHttpClientFactory
    {
        public int Calls { get; private set; }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var index = Calls++;
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            if (index < retryAfterSeconds.Length)
                response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(retryAfterSeconds[index]));
            return Task.FromResult(response);
        }
    }
}
