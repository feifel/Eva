using Eva.Backend.Abstractions;
using Eva.Backend.Services.Vision;

namespace Eva.Tests;

/// <summary>
/// §6.1 classification-answer parsing (hermetic — no server, no models, §13):
/// happy path, fence stripping (spike-observed model behavior), and every schema
/// violation mapped to a clear <see cref="VisionException"/>.
/// </summary>
public sealed class VisionResponseParserTests
{
    private const string Valid = """
    {"project":"Eva","task":"Unit C tests","activity":"coding","confidence":0.8,"summary":"A code editor is open."}
    """;

    [Fact]
    public void ParseClassification_MapsAllFields()
    {
        var result = VisionResponseParser.ParseClassification(Valid);

        Assert.Equal("Eva", result.Project);
        Assert.Equal("Unit C tests", result.Task);
        Assert.Equal("coding", result.Activity);
        Assert.Equal(0.8, result.Confidence);
        Assert.Equal("A code editor is open.", result.Summary);
    }

    [Fact]
    public void ParseClassification_NormalizesActivityCaseAndTrims()
    {
        var result = VisionResponseParser.ParseClassification(
            """{"project":null,"task":null,"activity":"  CODING  ","confidence":1,"summary":"  Done.  "}""");

        Assert.Equal("coding", result.Activity);
        Assert.Equal(1.0, result.Confidence);
        Assert.Equal("Done.", result.Summary);
    }

    [Fact]
    public void ParseClassification_StripsCodeFences()
    {
        // Spike-observed: models sometimes wrap the JSON in a fence despite instructions.
        var fenced = "```json\n" + Valid + "\n```";
        var result = VisionResponseParser.ParseClassification(fenced);
        Assert.Equal("coding", result.Activity);
    }

    [Fact]
    public void ParseClassification_IgnoresExtraKeysAndToleratesMissingOptionals()
    {
        var result = VisionResponseParser.ParseClassification(
            """{"activity":"other","confidence":0.1,"summary":"x","extra":"ignored"}""");

        Assert.Null(result.Project);
        Assert.Null(result.Task);
        Assert.Equal("other", result.Activity);
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("[1,2,3]")]                    // top level must be an object
    [InlineData("\"just a string\"")]
    [InlineData("{}")]                          // missing activity/confidence/summary
    [InlineData("""{"confidence":0.5,"summary":"x"}""")]                       // missing activity
    [InlineData("""{"activity":"coding","summary":"x"}""")]                    // missing confidence
    [InlineData("""{"activity":"coding","confidence":0.5}""")]                 // missing summary
    [InlineData("""{"activity":"dancing","confidence":0.5,"summary":"x"}""")]  // invalid activity
    [InlineData("""{"activity":42,"confidence":0.5,"summary":"x"}""")]         // activity not a string
    [InlineData("""{"activity":"coding","confidence":1.5,"summary":"x"}""")]   // confidence out of range
    [InlineData("""{"activity":"coding","confidence":-0.1,"summary":"x"}""")]
    [InlineData("""{"activity":"coding","confidence":"high","summary":"x"}""")]// confidence not a number
    [InlineData("""{"activity":"coding","confidence":0.5,"summary":""}""")]    // empty summary
    [InlineData("""{"activity":"coding","confidence":0.5,"summary":42}""")]    // summary not a string
    [InlineData("""{"activity":"coding","confidence":0.5,"summary":"x","project":42}""")]  // project neither string nor null
    [InlineData("""{"activity":"coding","confidence":0.5,"summary":"x","task":[]}""")]
    public void ParseClassification_Violations_ThrowClearVisionException(string content)
    {
        var ex = Assert.Throws<VisionException>(() => VisionResponseParser.ParseClassification(content));
        Assert.False(string.IsNullOrWhiteSpace(ex.Message));
    }

    [Fact]
    public void ParseExtraction_TrimsMarkdown()
    {
        Assert.Equal("# Title\n\nBody.", VisionResponseParser.ParseExtraction("  # Title\n\nBody.  "));
    }

    [Fact]
    public void ParseExtraction_Empty_Throws()
    {
        Assert.Throws<VisionException>(() => VisionResponseParser.ParseExtraction("   "));
    }

    [Fact]
    public void StripCodeFence_HandlesBareFenceAndNoFence()
    {
        Assert.Equal("payload", VisionResponseParser.StripCodeFence("```\npayload\n```"));
        Assert.Equal("plain", VisionResponseParser.StripCodeFence("plain"));
        Assert.Equal("", VisionResponseParser.StripCodeFence("```")); // degenerate: fence without content
    }
}
