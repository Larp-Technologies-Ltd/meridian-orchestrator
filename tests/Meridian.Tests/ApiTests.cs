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

    private static WebApplicationFactory<Program> Factory(HttpMessageHandler? handler, string? bridge = null,
        IReadOnlyDictionary<string, string?>? settings = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseContentRoot(Path.GetFullPath("../../../../../src/Meridian.Api", AppContext.BaseDirectory))
                .UseSetting("Sites:tech", Tech).UseSetting("Sites:law", new string('l', 40))
                .UseSetting("Sites:hygiene", new string('h', 40))
                .UseSetting("Law:BaseUrl", "https://example.invalid")
                .UseSetting("Law:AccessKey", new string('a', 40))
                .UseSetting("Law:BridgeKey", bridge ?? new string('b', 40))
                .UseSetting("AI:Nvidia:ApiKey", new string('n', 40));
            if (settings is not null)
                foreach (var (key, value) in settings)
                    b.UseSetting(key, value ?? string.Empty);
            if (handler is not null)
                b.ConfigureServices(s => s.AddHttpClient("upstream").ConfigurePrimaryHttpMessageHandler(() => handler));
        });

    private sealed class NvidiaLiveAttribute : FactAttribute
    {
        public NvidiaLiveAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("NVIDIA_TEST_API_KEY")))
                Skip = "Set NVIDIA_TEST_API_KEY to enable paid NVIDIA requests.";
        }
    }

    [NvidiaLive]
    public async Task NvidiaLive_TechAnswersSyntheticQuestion()
    {
        var key = Environment.GetEnvironmentVariable("NVIDIA_TEST_API_KEY");
        Assert.False(string.IsNullOrWhiteSpace(key));
        using var factory = Factory(null, settings: new Dictionary<string, string?> { ["AI:Nvidia:ApiKey"] = key });
        using var client = factory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(150);
        client.DefaultRequestHeaders.Add("X-Agent-Key", Tech);
        using var response = await client.PostAsJsonAsync(Ask, new
        {
            site = "tech", target = "auto", question = "Convert binary 101010 to decimal. Reply with digits only."
        });
        response.EnsureSuccessStatusCode();
        var answer = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("tech", answer.GetProperty("agent").GetString());
        Assert.Contains("42", answer.GetProperty("result").GetString());
    }

    [Theory]
    [InlineData("stop", 200)]
    [InlineData("content_filter", 502)]
    [InlineData("length", 502)]
    public async Task AutoRoutesQuestionAndRejectsInterruptedCompletion(string finish, int status)
    {
        var handler = new CompletionHandler(finish);
        using var factory = Factory(handler);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Agent-Key", Tech);
        using var response = await client.PostAsJsonAsync(Ask,
            new { site = "tech", target = "auto", question = "What is a byte?" });
        Assert.Equal(status, (int)response.StatusCode);
        Assert.Equal(2, handler.Calls);
        var body = await response.Content.ReadAsStringAsync();
        if (status == 200)
        {
            using var json = JsonDocument.Parse(body);
            Assert.Equal("tech", json.RootElement.GetProperty("agent").GetString());
            Assert.Equal("Eight bits.", json.RootElement.GetProperty("result").GetString());
        }
        else Assert.DoesNotContain("Eight bits.", body);
    }

    private sealed class CompletionHandler(string finish) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.Host == "example.invalid") return new(HttpStatusCode.OK);
            Assert.Equal("https://integrate.api.nvidia.com/v1/chat/completions", request.RequestUri.AbsoluteUri);
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            var payload = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            var classification = ++Calls == 1;
            var text = payload.GetProperty("messages")[1].GetProperty("content").GetString();
            if (classification)
            {
                Assert.StartsWith("Text: \"What is a byte?\"\nDo not answer", text);
                Assert.Equal(0, payload.GetProperty("temperature").GetDouble());
            }
            else
            {
                Assert.Equal("What is a byte?", text);
                Assert.False(payload.TryGetProperty("temperature", out _));
            }
            Assert.Equal(classification ? 512 : 1024, payload.GetProperty("max_tokens").GetInt32());
            return new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    choices = new[] { new { finish_reason = classification ? "stop" : finish,
                        message = new { content = classification ? "tech" : "Eight bits." } } }
                })
            };
        }
    }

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

    [Theory]
    [InlineData(400, "en", "rejected")]
    [InlineData(400, "ru", "отклонил")]
    [InlineData(400, "uk", "відхилив")]
    [InlineData(503, "en", "unavailable")]
    [InlineData(503, "ru", "недоступен")]
    [InlineData(503, "uk", "недоступний")]
    [InlineData(504, "en", "timed out")]
    [InlineData(504, "ru", "истекло")]
    [InlineData(500, "en", "invalid response")]
    [InlineData(500, "ru", "некорректный")]
    public async Task LawErrorBodiesAreLocalized(int upstream, string language, string fragment)
    {
        using var factory = Factory(new FakeLaw(upstream));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Agent-Key", Tech);
        client.DefaultRequestHeaders.Add("Accept-Language", language);
        var response = await client.PostAsJsonAsync(Ask, new { site = "tech", target = "law", question = "q" });
        Assert.Contains(fragment, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
    }

    [Fact]
    public async Task MalformedLawAnswerIsBadGatewayWithNoStore()
    {
        using var factory = Factory(new FakeLaw(200, """{"choices":[]}"""));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Agent-Key", Tech);
        var response = await client.PostAsJsonAsync(Ask, new { site = "tech", target = "law", question = "q" });
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.False(string.IsNullOrWhiteSpace(
            (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString()));
    }

    [Fact]
    public async Task RateLimitWindowIsPerSite()
    {
        using var factory = Factory(new FakeLaw(500));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Agent-Key", Tech);
        for (var i = 0; i < 10; i++)
            Assert.Equal(HttpStatusCode.BadGateway,
                (await client.PostAsJsonAsync(Ask, new { site = "tech", target = "tech", question = "q" })).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests,
            (await client.PostAsJsonAsync(Ask, new { site = "tech", target = "tech", question = "q" })).StatusCode);
        client.DefaultRequestHeaders.Remove("X-Agent-Key");
        client.DefaultRequestHeaders.Add("X-Agent-Key", new string('h', 40));
        Assert.Equal(HttpStatusCode.BadGateway,
            (await client.PostAsJsonAsync(Ask, new { site = "hygiene", target = "tech", question = "q" })).StatusCode);
    }

    [Fact]
    public async Task QuestionLengthIsEnforcedAtTwoThousandCharacters()
    {
        using var factory = Factory(new FakeLaw(500));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Agent-Key", Tech);
        var rejected = await client.PostAsJsonAsync(Ask,
            new { site = "tech", target = "tech", question = new string('q', 2001) });
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        var accepted = await client.PostAsJsonAsync(Ask,
            new { site = "tech", target = "tech", question = new string('q', 2000) });
        Assert.Equal(HttpStatusCode.BadGateway, accepted.StatusCode);
    }

    [Fact]
    public void RawLanguageQualityAllowsAtMostThreeDecimalPlaces()
    {
        // HttpClient rounds the weight before it reaches TestServer.
        Assert.Equal("en", ErrorMessages.AcceptLanguage("ru;q=0.1234"));
        Assert.Equal("ru", ErrorMessages.AcceptLanguage("ru;q=0.123"));
    }

    [Theory]
    [InlineData("ru;q=abc")]
    [InlineData("ru;q=2")]
    [InlineData("ru;q=-1")]
    [InlineData("ru;q=0;q=1")]
    [InlineData("zz;q=0.9, ru;q=abc")]
    public async Task MalformedQualityFallsBackToEnglish(string header)
    {
        using var factory = Factory(new FakeLaw(500));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Agent-Key", Tech);
        // The HTTP stack rejects malformed q values at Add time, so inject the raw header.
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", header);
        var response = await client.PostAsJsonAsync(Ask, new { site = "tech", question = " " });
        Assert.StartsWith("Question must contain",
            (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
    }

    [Theory]
    [InlineData("Law:BaseUrl", "http://example.invalid")]
    [InlineData("Law:BaseUrl", "https://example.invalid/law/")]
    [InlineData("Law:BaseUrl", "https://user@example.invalid")]
    [InlineData("Sites:tech", "")]
    [InlineData("Sites:law", "short")]
    [InlineData("Sites:hygiene", "k")]
    [InlineData("Law:AccessKey", "")]
    [InlineData("AI:Nvidia:ApiKey", "contains space and is long enough!!!************")]
    public void UnsafeStartupConfigurationIsRejected(string key, string value)
    {
        using var factory = Factory(new FakeLaw(500),
            settings: new Dictionary<string, string?> { [key] = value });
        Assert.Throws<InvalidOperationException>(() => factory.CreateClient());
    }

    [Fact]
    public async Task HealthAndStatusEndpointsRespondWithoutSiteKey()
    {
        using var factory = Factory(new FakeLaw(500));
        using var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);
        var status = await client.GetFromJsonAsync<JsonElement>("/api/agents/status");
        Assert.Equal("Meridian", status.GetProperty("name").GetString());
        Assert.Equal("orchestrator", status.GetProperty("routerName").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/unknown")).StatusCode);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FakeLaw(int status, string? body = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = new HttpResponseMessage(request.RequestUri!.AbsolutePath switch
            {
                "/health/ready" => HttpStatusCode.OK,
                "/api/bridge/heartbeat" => HttpStatusCode.NoContent,
                "/api/ai/ask" => (HttpStatusCode)status,
                _ => throw new InvalidOperationException("Unexpected destination")
            });
            if (status == 200 && body is not null)
                response.Content = new StringContent(body);
            return Task.FromResult(response);
        }
    }
}
