using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Meridian.Application;

namespace Meridian.Infrastructure;

public sealed class Upstream(IHttpClientFactory clients, IConfiguration config) : IUpstream
{
    private const string NvidiaUrl = "https://integrate.api.nvidia.com/v1/chat/completions";
    private const string DefaultModel = "nvidia/nemotron-3.5-lightning-30b-a3b";

    // Generous ceilings for the expected JSON shapes; anything beyond this is a
    // broken or hostile response and must not be buffered into memory.
    public const int MaxLawResponseBytes = 4 * 1024 * 1024;
    public const int MaxCompletionResponseBytes = 1024 * 1024;

    public async Task<JsonElement> AskLaw(string question, string? country, string language, CancellationToken ct)
    {
        var baseUrl = config["Law:BaseUrl"];
        var key = config["Law:AccessKey"];
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri) ||
            !UpstreamValidation.IsHttpsOrigin(baseUri) ||
            string.IsNullOrWhiteSpace(key))
            throw new InvalidOperationException();
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(baseUri, "/api/ai/ask"));
        request.Headers.TryAddWithoutValidation("X-API-Key", key);
        request.Content = JsonContent.Create(new
        {
            messages = new[] { new { role = "user", content = question } },
            country,
            interfaceLanguage = language
        });
        using var client = clients.CreateClient("upstream");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(client.Timeout);
        ct = deadline.Token;
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == System.Net.HttpStatusCode.GatewayTimeout)
            throw new OperationCanceledException();
        response.EnsureSuccessStatusCode();
        using var body = await ReadJsonBoundedAsync(response.Content, MaxLawResponseBytes, ct);
        UpstreamValidation.ValidateLaw(body.RootElement);
        return body.RootElement.Clone();
    }

    public async Task<string> Complete(string system, string question, int maxTokens, CancellationToken ct,
        double? temperature = null)
    {
        var key = config["AI:Nvidia:ApiKey"];
        if (string.IsNullOrWhiteSpace(key))
            throw new InvalidOperationException();
        var model = config["AI:DefaultModel"];
        if (string.IsNullOrWhiteSpace(model))
            model = DefaultModel;

        var payload = new Dictionary<string, object>
        {
            ["model"] = model,
            ["messages"] = new[] { new { role = "system", content = system }, new { role = "user", content = question } },
            ["max_tokens"] = maxTokens,
            ["chat_template_kwargs"] = new { enable_thinking = false },
            ["stream"] = false
        };
        if (temperature.HasValue) payload["temperature"] = temperature.Value;
        using var client = clients.CreateClient("upstream");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(client.Timeout);
        ct = deadline.Token;
        using var response = await SendNvidia(client, key, payload, ct);
        if (response.StatusCode == System.Net.HttpStatusCode.GatewayTimeout)
            throw new OperationCanceledException();
        response.EnsureSuccessStatusCode();
        using var body = await ReadJsonBoundedAsync(response.Content, MaxCompletionResponseBytes, ct);
        var root = body.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array ||
            choices.GetArrayLength() == 0 || choices[0].ValueKind != JsonValueKind.Object ||
            (choices[0].TryGetProperty("finish_reason", out var finish) &&
             finish.ValueKind == JsonValueKind.String && finish.GetString() is "length" or "content_filter") ||
            !choices[0].TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object ||
            !message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(content.GetString()) || content.GetString()!.Length > 32768)
            throw new InvalidDataException();
        return content.GetString()!;
    }

    /// <summary>
    /// Parses JSON while bounding buffered memory: a declared length over the limit
    /// or an actual stream exceeding it is rejected before the whole body is held.
    /// </summary>
    internal static async Task<JsonDocument> ReadJsonBoundedAsync(HttpContent content, int maxBytes,
        CancellationToken ct)
    {
        if (content.Headers.ContentLength > maxBytes)
            throw new InvalidDataException();
        await using var stream = await content.ReadAsStreamAsync(ct);
        var chunk = new byte[81920];
        using var memory = new MemoryStream();
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (memory.Length + read > maxBytes)
                throw new InvalidDataException();
            memory.Write(chunk, 0, read);
        }
        return JsonDocument.Parse(memory.GetBuffer().AsMemory(0, (int)memory.Length));
    }

    private static async Task<HttpResponseMessage> SendNvidia(HttpClient client, string key,
        object payload, CancellationToken ct)
    {
        var remaining = TimeSpan.FromSeconds(15);
        for (var retry = 0; ; retry++)
        {
            ct.ThrowIfCancellationRequested();
            using var request = new HttpRequestMessage(HttpMethod.Post, NvidiaUrl);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            request.Content = JsonContent.Create(payload);
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode != System.Net.HttpStatusCode.TooManyRequests || retry == 3)
                return response;
            var hint = response.Headers.RetryAfter;
            var minimum = hint?.Delta ?? (hint?.Date - DateTimeOffset.UtcNow) ?? TimeSpan.Zero;
            var delay = TimeSpan.FromMilliseconds((1 << retry) * 1000 + Random.Shared.Next(201));
            if (minimum > delay) delay = minimum;
            if (delay > remaining) return response;
            response.Dispose();
            remaining -= delay;
            await Task.Delay(delay, ct);
            RoutingMetrics.RecordRetry();
        }
    }
}
