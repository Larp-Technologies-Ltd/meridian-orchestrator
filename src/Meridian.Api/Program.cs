using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;
using Meridian.Application;
using Meridian.Infrastructure;

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;
var keys = new Dictionary<string, byte[]>();
foreach (var site in new[] { "law", "tech", "hygiene" })
{
    var key = config[$"Sites:{site}"];
    if (key is not { Length: >= 32 and <= 256 } || key.Any(c => c < 33 || c > 126)
        || key == config["Law:AccessKey"] || key == config["AI:Nvidia:ApiKey"]
        || keys.Values.Any(hash => hash.SequenceEqual(Hash(key))))
        throw new InvalidOperationException("Configure unique site credentials.");
    keys.Add(site, Hash(key));
}
if (string.IsNullOrWhiteSpace(config["AI:Nvidia:ApiKey"]) ||
    string.IsNullOrWhiteSpace(config["Law:AccessKey"]) ||
    !Uri.TryCreate(config["Law:BaseUrl"], UriKind.Absolute, out var law) || law.Scheme != "https")
    throw new InvalidOperationException("Configure NVIDIA and Law credentials and HTTPS URL.");

builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 16384);
builder.Services.AddHttpClient("upstream", client => client.Timeout = TimeSpan.FromSeconds(90))
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        { AllowAutoRedirect = false, UseCookies = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5) });
builder.Services.AddSingleton<IUpstream, Upstream>();
builder.Services.AddSingleton<Router>();
builder.Services.AddHostedService<LawMonitor>();
builder.Services.AddSingleton<Availability>();
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = 429;
    o.AddPolicy("ask", context => RateLimitPartition.GetFixedWindowLimiter(
        (string)context.Items["site"]!, _ => new FixedWindowRateLimiterOptions
        { PermitLimit = 10, Window = TimeSpan.FromMinutes(1) }));
});
var app = builder.Build();
using var slots = new SemaphoreSlim(3, 3);
app.UseRouting();
app.Use(async (context, next) =>
{
    context.Response.Headers.CacheControl = "no-store";
    if (context.GetEndpoint()?.Metadata.GetMetadata<SiteAccess>() is not null)
    {
        var header = context.Request.Headers["X-Agent-Key"];
        var site = header.Count == 1 && header[0] is { Length: <= 256 } candidate
            ? keys.FirstOrDefault(pair => CryptographicOperations.FixedTimeEquals(pair.Value, Hash(candidate))).Key
            : null;
        if (site is null)
        {
            context.Response.StatusCode = 401;
            return;
        }
        context.Items["site"] = site;
    }
    await next();
});
app.UseRateLimiter();
app.MapGet("/health", () => Results.Ok());
app.MapGet("/health/ready", (Availability status) => status.LawReady ? Results.Ok() : Results.StatusCode(503));
app.MapGet("/api/agents/status", (Availability status) => new
{
    name = "Meridian", routerName = "orchestrator",
    status = status.LawReady ? "ready" : status.Checked ? "error" : "loading",
    agentCount = status.LawReady ? 1 : 0
});
app.MapPost("/api/orchestrator/ask", async (AskRequest input, HttpContext context, Router router, CancellationToken ct) =>
{
    if (input.Site != (string)context.Items["site"]!) return Results.StatusCode(403);
    if (!await slots.WaitAsync(0, ct)) return Results.StatusCode(429);
    try
    {
        var result = await router.Ask(input, ct);
        IResult response = result.Status switch
        {
            AskStatus.Success => Results.Ok(new { agent = result.Agent, result = result.Result }),
            AskStatus.RateLimited => Results.StatusCode(429),
            AskStatus.InvalidQuestion => Results.BadRequest(new { error = "Question must contain 1 to 2000 characters." }),
            AskStatus.InvalidParameters => Results.BadRequest(new { error = "Invalid site, target, language, or country." }),
            AskStatus.Timeout => Results.Json(new { error = "Upstream request timed out." }, statusCode: 504),
            _ => Results.Json(new { error = "Upstream service unavailable or returned an invalid response." }, statusCode: 502)
        };
        return response;
    }
    finally { slots.Release(); }
}).WithMetadata(new SiteAccess()).RequireRateLimiting("ask");
app.Run();

static byte[] Hash(string key) => SHA256.HashData(Encoding.UTF8.GetBytes(key));
sealed class SiteAccess;
