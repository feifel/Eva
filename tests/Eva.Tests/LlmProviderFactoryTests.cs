using Eva.Backend.Services.Llm;
using Microsoft.Extensions.Configuration;

namespace Eva.Tests;

/// <summary>Config-driven provider selection (§6.3): mock is the default; openai-compat
/// requires a base URL and resolves its key from env first (§9: no plaintext in repo).</summary>
public sealed class LlmProviderFactoryTests : IDisposable
{
    private readonly List<string> _touchedEnvVars = [];

    public void Dispose()
    {
        foreach (var key in _touchedEnvVars)
            Environment.SetEnvironmentVariable(key, null);
    }

    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value)).Build();

    [Fact]
    public void Default_IsMock()
    {
        var provider = LlmProviderFactory.Create(Config());
        Assert.Equal("mock", provider.Info.Id);
    }

    [Fact]
    public void MockIsNamedExplicitly_StillMock()
    {
        var provider = LlmProviderFactory.Create(Config(("llm:provider", "mock")));
        Assert.Equal("mock", provider.Info.Id);
    }

    [Fact]
    public void OpenAiCompat_WithoutBaseUrl_FallsBackToMock()
    {
        var provider = LlmProviderFactory.Create(Config(("llm:provider", "openai-compat")));
        Assert.Equal("mock", provider.Info.Id);
    }

    [Fact]
    public void UnknownProvider_FallsBackToMock()
    {
        var provider = LlmProviderFactory.Create(Config(("llm:provider", "mystery")));
        Assert.Equal("mock", provider.Info.Id);
    }

    [Fact]
    public void OpenAiCompat_WithBaseUrl_IsOpenAiCompat()
    {
        var provider = LlmProviderFactory.Create(Config(
            ("llm:provider", "openai-compat"),
            ("llm:openaiCompat:baseUrl", "http://127.0.0.1:8080/v1"),
            ("llm:openaiCompat:model", "llama-3"),
            ("llm:openaiCompat:maxTokens", "256"),
            ("llm:openaiCompat:temperature", "0.7")));

        Assert.Equal("openai-compat", provider.Info.Id);
        Assert.Equal("llama-3", provider.Info.Models.Single());
        Assert.True(provider.Info.IsLocal);
    }

    [Fact]
    public void ApiKey_ResolvesFromEnvVarNamedInConfig()
    {
        var envVar = $"EVA_TEST_LLM_KEY_{Guid.NewGuid():N}";
        _touchedEnvVars.Add(envVar);
        Environment.SetEnvironmentVariable(envVar, "env-secret");

        var key = LlmProviderFactory.ResolveApiKey(Config(
            ("llm:openaiCompat:apiKeyEnv", envVar),
            ("llm:openaiCompat:apiKey", "config-secret")));

        Assert.Equal("env-secret", key); // env wins over the literal config value
    }

    [Fact]
    public void ApiKey_FallsBackToConfigValue_WhenEnvUnset()
    {
        var key = LlmProviderFactory.ResolveApiKey(Config(
            ("llm:openaiCompat:apiKeyEnv", $"EVA_TEST_LLM_KEY_MISSING_{Guid.NewGuid():N}"),
            ("llm:openaiCompat:apiKey", "config-secret")));

        Assert.Equal("config-secret", key);
    }
}
