using System.Text.Json;

namespace Meridian.Infrastructure;

public static class UpstreamValidation
{
    public static bool IsHttpsOrigin(Uri uri) =>
        uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps &&
        !string.IsNullOrEmpty(uri.Host) && string.IsNullOrEmpty(uri.UserInfo) &&
        uri.AbsolutePath == "/" && string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment);

    public static void ValidateLaw(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array ||
            choices.GetArrayLength() == 0 || choices[0].ValueKind != JsonValueKind.Object ||
            !choices[0].TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object ||
            !HasText(message, "content") || !HasText(root, "disclaimer") ||
            !root.TryGetProperty("sources", out var sources) || sources.ValueKind != JsonValueKind.Array ||
            !root.TryGetProperty("claims", out var claims) || claims.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException();

        var ids = new HashSet<Guid>();
        foreach (var source in sources.EnumerateArray())
        {
            if (source.ValueKind != JsonValueKind.Object ||
                !source.TryGetProperty("citationId", out var id) || id.ValueKind != JsonValueKind.String ||
                !Guid.TryParse(id.GetString(), out var value) || value == Guid.Empty || !ids.Add(value) ||
                !source.TryGetProperty("documentId", out var documentId) || documentId.ValueKind != JsonValueKind.String ||
                !Guid.TryParse(documentId.GetString(), out var documentValue) || documentValue == Guid.Empty ||
                !HasText(source, "documentTitle") || !HasText(source, "excerpt") || !HasText(source, "sourceType") ||
                !source.TryGetProperty("sourceUrls", out var urls) || urls.ValueKind != JsonValueKind.Array ||
                urls.EnumerateArray().Any(url => url.ValueKind != JsonValueKind.String))
                throw new InvalidDataException();
        }
        foreach (var claim in claims.EnumerateArray())
        {
            if (claim.ValueKind != JsonValueKind.Object || !HasText(claim, "text") ||
                !claim.TryGetProperty("citationIds", out var citations) || citations.ValueKind != JsonValueKind.Array ||
                citations.GetArrayLength() == 0)
                throw new InvalidDataException();
            foreach (var citation in citations.EnumerateArray())
                if (citation.ValueKind != JsonValueKind.String ||
                    !Guid.TryParse(citation.GetString(), out var id) || !ids.Contains(id))
                    throw new InvalidDataException();
        }
    }

    private static bool HasText(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
        !string.IsNullOrWhiteSpace(value.GetString());
}
