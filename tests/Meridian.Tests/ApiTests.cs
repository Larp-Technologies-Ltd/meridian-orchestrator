using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Meridian.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Meridian.Tests;

public sealed class ApiTests
{
    private const string Ask = "/api/orchestrator/ask";
    private static readonly string Tech = new('t', 40);

    private static WebApplicationFactory<Program> Factory(HttpMessageHandler handler, string? bridge = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseContentRoot(Path.GetFullPath("../../../../../src/Meridian.Api", AppContext.BaseDirectory))
            .UseSetting("Sites:tech", Tech).UseSetting("Sites:law", new string('l', 40))
            .UseSetting("Sites:hygiene", new string('h', 40))
            .UseSetting("Law:BaseUrl", "https://example.invalid")
            .UseSetting("Law:AccessKey", new string('a', 40))
            .UseSetting("Law:BridgeKey", bridge ?? new string('b', 40))
            .UseSetting("AI:Nvidia:ApiKey", new string('n', 40))
            .ConfigureServices(s => s.AddHttpClient("upstream").ConfigurePrimaryHttpMessageHandler(() => handler)));

    [Theory]
    [InlineData(400, 400)]
    [InlineData(404, 404)]
    [InlineData(429, 429)]
    [InlineData(500, 502)]
    [InlineData(503, 503)]
    [InlineData(504, 504)]
    public async Task LawErrorsHaveDistinctHttpSemantics(int upstream, int expected)
    {
        using var factory = Factory(new FakeLaw(upstream));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Agent-Key", Tech);
        var response = await client.PostAsJsonAsync(Ask, new { site = " Tech ", target = "law", question = "q" });
        Assert.Equal(expected, (int)response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        if (expected == 404)
            Assert.Equal("no_sources", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
    }

    [Theory]
    [InlineData(null, "ru;q=0.2, uk-UA;q=0.8", "Запитання")]
    [InlineData("ru", "uk", "Вопрос")]
    [InlineData(null, "uk;q=0", "Question")]
    public async Task LanguagePrecedence(string? language, string header, string prefix)
    {
        using var factory = Factory(new FakeLaw(500));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Agent-Key", Tech);
        client.DefaultRequestHeaders.Add("Accept-Language", header);
        var response = await client.PostAsJsonAsync(Ask, new { site = "tech", question = " ", language });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.StartsWith(prefix, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
    }

    [Fact]
    public async Task SiteIdentityAndWindowAreEnforcedBeforeDispatch()
    {
        using var factory = Factory(new FakeLaw(500));
        using var client = factory.CreateClient();
        var payload = new { site = "tech", question = "" };
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync(Ask, payload)).StatusCode);
        client.DefaultRequestHeaders.Add("X-Agent-Key", Tech);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(Ask, new { site = "law" })).StatusCode);
        for (var i = 0; i < 9; i++)
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Ask, payload)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await client.PostAsJsonAsync(Ask, payload)).StatusCode);
    }

    [Fact]
    public void RejectsSharedBridgeAndSiteKey()
    {
        using var factory = Factory(new FakeLaw(500), Tech);
        Assert.Throws<InvalidOperationException>(() => factory.CreateClient());
    }

    [Fact]
    public void LawCitationsMustResolveWithinTheSameAnswer()
    {
        var id = Guid.NewGuid();
        JsonElement Response(Guid reference) => JsonSerializer.SerializeToElement(new
        {
            choices = new[] { new { message = new { content = "Answer" } } },
            disclaimer = "Informational only",
            claims = new[] { new { text = "Answer", citationIds = new[] { reference } } },
            sources = new[] { new { citationId = id, documentId = Guid.NewGuid(), documentTitle = "Law",
                excerpt = "Quoted passage", sourceType = "library", sourceUrls = Array.Empty<string>() } }
        });
        UpstreamValidation.ValidateLaw(Response(id));
        Assert.Throws<InvalidDataException>(() => UpstreamValidation.ValidateLaw(Response(Guid.NewGuid())));
    }

    [Theory]
    [InlineData("https://example.invalid", true)]
    [InlineData("https://example.invalid/law/", false)]
    [InlineData("https://example.invalid/?x=1", false)]
    [InlineData("http://example.invalid", false)]
    public void OnlyHttpsOriginsAreAllowed(string url, bool expected) =>
        Assert.Equal(expected, UpstreamValidation.IsHttpsOrigin(new Uri(url)));

    [Fact]
    public void AvailabilityExpiresAtNinetySeconds()
    {
        var clock = new Clock();
        var status = new Availability(clock);
        Assert.False(status.Checked);
        status.Report(true);
        clock.Now = clock.Now.AddSeconds(89);
        Assert.True(status.LawReady);
        clock.Now = clock.Now.AddSeconds(1);
        Assert.False(status.LawReady);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FakeLaw(int status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(request.RequestUri!.AbsolutePath switch
            {
                "/health/ready" => HttpStatusCode.OK,
                "/api/bridge/heartbeat" => HttpStatusCode.NoContent,
                "/api/ai/ask" => (HttpStatusCode)status,
                _ => throw new InvalidOperationException("Unexpected destination")
            }));
    }
}
