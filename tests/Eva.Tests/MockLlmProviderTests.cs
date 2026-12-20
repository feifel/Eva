using Eva.Backend.Abstractions;
using Eva.Backend.Services.Llm;

namespace Eva.Tests;

/// <summary>MockProvider contract: deterministic, no models, no network (binding rule).</summary>
public sealed class MockLlmProviderTests
{
    private static LlmRequest Sample(string text = "Hello Eva") =>
        new([new LlmMessage("user", text)]);

    [Fact]
    public async Task CompleteAsync_ReturnsDeterministicEcho()
    {
        var provider = new MockLlmProvider();
        var first = await provider.CompleteAsync(Sample("Hello Eva"));
        var second = await provider.CompleteAsync(Sample("Hello Eva"));

        Assert.Equal(first.Text, second.Text);
        Assert.StartsWith("mock:", first.Text);
        Assert.Contains("Hello Eva", first.Text);
        Assert.Equal("mock", first.ProviderId);
        Assert.Equal("stop", first.FinishReason);
    }

    [Fact]
    public async Task CompleteAsync_UsesLastUserMessage()
    {
        var provider = new MockLlmProvider();
        var request = new LlmRequest(
        [
            new LlmMessage("system", "You are Eva."),
            new LlmMessage("user", "first question"),
            new LlmMessage("assistant", "answer"),
            new LlmMessage("user", "second question"),
        ]);
        var response = await provider.CompleteAsync(request);
        Assert.Contains("second question", response.Text);
    }

    [Fact]
    public async Task StreamAsync_YieldsAllTextAndFinalChunk()
    {
        var provider = new MockLlmProvider();
        var chunks = new List<LlmChunk>();
        await foreach (var chunk in provider.StreamAsync(Sample("streaming test")))
            chunks.Add(chunk);

        Assert.NotEmpty(chunks);
        Assert.True(chunks.Count > 1, "expected multiple chunks for a multi-word answer");
        Assert.True(chunks[^1].IsFinal);
        Assert.Equal("stop", chunks[^1].FinishReason);

        var assembled = string.Concat(chunks.Select(c => c.Text));
        var complete = await provider.CompleteAsync(Sample("streaming test"));
        Assert.Equal(complete.Text, assembled);
    }

    [Fact]
    public async Task Info_DescribesMockCapabilities()
    {
        var info = new MockLlmProvider().Info;
        Assert.Equal("mock", info.Id);
        Assert.True(info.SupportsStreaming);
        Assert.True(info.IsLocal);
    }
}
