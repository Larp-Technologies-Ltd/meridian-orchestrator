using System.Text.Json;
using Meridian.Infrastructure;
using Xunit;

namespace Meridian.Tests;

// Contract tests for the Law answer shape Meridian accepts before rendering it.
public sealed class ValidationTests
{
    private const string Citation = "11111111-1111-1111-1111-111111111111";
    private const string Document = "22222222-2222-2222-2222-222222222222";

    private static string Source(string citationId = Citation, string documentId = Document,
        string excerpt = "Quoted passage", string sourceUrls = "\"https://example.com/law\"") =>
        "{\"citationId\":\"" + citationId + "\",\"documentId\":\"" + documentId + "\",\"documentTitle\":\"Law\"," +
        "\"excerpt\":\"" + excerpt + "\",\"sourceType\":\"library\",\"sourceUrls\":[" + sourceUrls + "]}";

    private static string Valid(string sources = "", string claims = "", string disclaimer = "Informational only") =>
        "{\"choices\":[{\"message\":{\"content\":\"Answer\"}}],\"disclaimer\":\"" + disclaimer + "\"," +
        "\"sources\":[" + sources + "],\"claims\":[" + claims + "]}";

    private static string Claim(string text = "Answer", string citationIds = "\"" + Citation + "\"") =>
        "{\"text\":\"" + text + "\",\"citationIds\":[" + citationIds + "]}";

    private static void Validate(string json) =>
        UpstreamValidation.ValidateLaw(JsonDocument.Parse(json).RootElement);

    [Fact]
    public void CompleteValidAnswerPasses() => Validate(Valid(Source(), Claim()));

    [Fact]
    public void MultipleSourcesAndClaimsAllResolve() => Validate(Valid(
        Source() + "," + Source("33333333-3333-3333-3333-333333333333", "44444444-4444-4444-4444-444444444444"),
        Claim() + "," + Claim("B", "\"33333333-3333-3333-3333-333333333333\"")));

    [Fact]
    public void EmptySourcesAndClaimsAreValid() => Validate(Valid());

    [Theory]
    [InlineData("[]")]
    [InlineData("""{"disclaimer":"d","sources":[],"claims":[]}""")]
    [InlineData("""{"choices":[{"message":{"content":"a"}}],"sources":[],"claims":[]}""")]
    [InlineData("""{"choices":[{"message":{"content":"a"}}],"disclaimer":"d","claims":[]}""")]
    [InlineData("""{"choices":[{"message":{"content":"a"}}],"disclaimer":"d","sources":[]}""")]
    public void MissingTopLevelPartsAreRejected(string json) =>
        Assert.Throws<InvalidDataException>(() => Validate(json));

    [Theory]
    [InlineData("""{"choices":[]}""")]
    [InlineData("""{"choices":[{"message":{"content":" "}}]}""")]
    [InlineData("""{"choices":[{"message":{"content":42}}]}""")]
    [InlineData("""{"choices":[{"message":{}}]}""")]
    [InlineData("""{"choices":[],"disclaimer":"d","sources":[],"claims":[]}""")]
    public void IncompleteCompletionShapeIsRejected(string json) =>
        Assert.Throws<InvalidDataException>(() => Validate(json));

    [Fact]
    public void BlankDisclaimerIsRejected() =>
        Assert.Throws<InvalidDataException>(() => Validate(Valid(Source(), Claim(), disclaimer: "  ")));

    [Theory]
    [InlineData("duplicate-citation")]
    [InlineData("empty-citation")]
    [InlineData("empty-document")]
    [InlineData("blank-excerpt")]
    [InlineData("blank-title")]
    [InlineData("numeric-url")]
    [InlineData("missing-title")]
    [InlineData("non-object-source")]
    public void BrokenSourceIsRejected(string scenario)
    {
        var sources = scenario switch
        {
            "duplicate-citation" => Source() + "," + Source(Citation, "44444444-4444-4444-4444-444444444444"),
            "empty-citation" => Source("00000000-0000-0000-0000-000000000000"),
            "empty-document" => Source(Citation, "00000000-0000-0000-0000-000000000000"),
            "blank-excerpt" => Source(excerpt: " "),
            "blank-title" => """{"citationId":"11111111-1111-1111-1111-111111111111","documentId":"22222222-2222-2222-2222-222222222222","documentTitle":" ","excerpt":"q","sourceType":"library","sourceUrls":[]}""",
            "numeric-url" => Source(sourceUrls: "42"),
            "missing-title" => """{"citationId":"11111111-1111-1111-1111-111111111111","documentId":"22222222-2222-2222-2222-222222222222","excerpt":"q","sourceType":"library","sourceUrls":[]}""",
            _ => "42"
        };
        Assert.Throws<InvalidDataException>(() => Validate(Valid(sources, Claim())));
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("empty-ids")]
    [InlineData("numeric-id")]
    [InlineData("blank-text")]
    [InlineData("non-object-claim")]
    public void BrokenClaimIsRejected(string scenario)
    {
        var claims = scenario switch
        {
            "unknown" => Claim(citationIds: "\"33333333-3333-3333-3333-333333333333\""),
            "empty-ids" => Claim(citationIds: ""),
            "numeric-id" => Claim(citationIds: "42"),
            "blank-text" => Claim(text: " "),
            _ => "42"
        };
        Assert.Throws<InvalidDataException>(() => Validate(Valid(Source(), claims)));
    }
}