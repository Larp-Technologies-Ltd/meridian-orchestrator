using System.Net;
using Microsoft.Extensions.Configuration;
using Meridian.Application;
using Meridian.Infrastructure;

var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
{
    ["AI:Nvidia:ApiKey"] = "test",
    ["Law:BaseUrl"] = "https://example.invalid",
    ["Law:AccessKey"] = "test"
}).Build();

foreach (var (target, code, wait, count, expected) in new[]
{
    ("tech", 429, 0, 2, AskStatus.Success),
    ("law", 429, 0, 1, AskStatus.RateLimited),
    ("hygiene", 429, 60, 1, AskStatus.RateLimited),
    ("tech", 500, 0, 1, AskStatus.UpstreamFailure)
})
{
    using var fake = new Fake(code, wait);
    var router = new Router(new Upstream(fake, config));
    var result = await router.Ask(new("test", "law", Target: target), CancellationToken.None);
    if (result.Status != expected || fake.Calls != count)
        throw new Exception($"Failed: {target}, HTTP {code}, {fake.Calls} calls, {result.Status}");
    Console.WriteLine($"PASS {target} HTTP {code} -> {result.Status}, calls={fake.Calls}");
}

sealed class Fake(int code, int wait) : HttpMessageHandler, IHttpClientFactory
{
    public int Calls { get; private set; }
    public HttpClient CreateClient(string name) => new(this, false);
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (++Calls == 1)
        {
            var response = new HttpResponseMessage((HttpStatusCode)code);
            if (wait > 0) response.Headers.RetryAfter = new(TimeSpan.FromSeconds(wait));
            return Task.FromResult(response);
        }
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"choices":[{"message":{"content":"ok"}}]}""")
        });
    }
}
