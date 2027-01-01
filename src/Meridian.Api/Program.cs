using System.Threading.RateLimiting;
using Meridian.Application;
using Meridian.Infrastructure;

var builder = WebApplication.CreateBuilder(args);
builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(155));
var config = builder.Configuration;
var credentials = new SiteCredentials(config);
if (!Uri.TryCreate(config["Law:BaseUrl"], UriKind.Absolute, out var law) || !UpstreamValidation.IsHttpsOrigin(law))
    throw new InvalidOperationException("Configure NVIDIA and Law credentials and HTTPS URL.");

builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 16384);
builder.Services.AddHttpClient("upstream", client => client.Timeout = TimeSpan.FromSeconds(125))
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
var slots = new FairSlots(TimeSpan.FromSeconds(5));
app.UseRouting();
app.Use(async (context, next) =>
{
    context.Response.Headers.CacheControl = "no-store";
    if (context.GetEndpoint()?.Metadata.GetMetadata<SiteAccess>() is not null)
    {
        var header = context.Request.Headers["X-Agent-Key"];
        var site = header.Count == 1 ? credentials.Identify(header[0]) : null;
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
app.MapGet("/api/agents/status", (Availability status) =>
{
    var ready = status.LawReady;
    return new
    {
        name = "Meridian", routerName = "orchestrator",
        status = ready ? "ready" : status.Checked ? "error" : "loading",
        agentCount = ready ? 1 : 0
    };
});
app.MapPost("/api/orchestrator/ask", async (AskRequest input, HttpContext context, Router router, CancellationToken ct) =>
{
    var site = (string)context.Items["site"]!;
    if (input.Site?.Trim().ToLowerInvariant() != site) return Results.StatusCode(403);
    var started = System.Diagnostics.Stopwatch.GetTimestamp();
    if (!await slots.EnterAsync(site, ct)) return Results.StatusCode(429);
    try
    {
        input = input with { Language = input.Language ?? ErrorMessages.AcceptLanguage(context.Request.Headers.AcceptLanguage.ToString()) };
        var result = await router.Ask(input, ct, System.Diagnostics.Stopwatch.GetElapsedTime(started));
        var language = ErrorMessages.Normalize(input.Language);
        IResult response = result.Status switch
        {
            AskStatus.Success => Results.Ok(new { agent = result.Agent, result = result.Result }),
            AskStatus.RateLimited => Results.StatusCode(429),
            AskStatus.InvalidQuestion => Results.BadRequest(new { error = ErrorMessages.Get("question", language) }),
            AskStatus.InvalidParameters => Results.BadRequest(new { error = ErrorMessages.Get("parameters", language) }),
            AskStatus.NoSources => Results.Json(new { error = "no_sources" }, statusCode: 404),
            AskStatus.LawBadRequest => Results.Json(new { error = ErrorMessages.Get("law_bad_request", language) }, statusCode: 400),
            AskStatus.LawUnavailable => Results.Json(new { error = ErrorMessages.Get("unavailable", language) }, statusCode: 503),
            AskStatus.Timeout => Results.Json(new { error = ErrorMessages.Get("timeout", language) }, statusCode: 504),
            _ => Results.Json(new { error = ErrorMessages.Get("upstream", language) }, statusCode: 502)
        };
        return response;
    }
    finally { slots.Release(site); }
}).WithMetadata(new SiteAccess()).RequireRateLimiting("ask");
app.Run();

sealed class SiteAccess;
public partial class Program { }
