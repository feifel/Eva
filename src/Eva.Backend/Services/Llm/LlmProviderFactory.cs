using Eva.Backend.Abstractions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Llm;

/// <summary>
/// Config-driven provider selection (§6.3 / §13): `llm:provider` names the concrete
/// provider. Default (and what tests/dev/E2E use) is <c>mock</c> — everything must be
/// runnable without models or cloud services. <c>openai-compat</c> requires
/// `llm:openaiCompat:baseUrl`; the API key is resolved from
/// `llm:openaiCompat:apiKeyEnv` (env var NAME, default `EVA_LLM_API_KEY`), then the
/// platform credential store (<see cref="SecretNames.OpenAiCompatApiKey"/>), then the
/// literal `llm:openaiCompat:apiKey` (user config only — never the repo's appsettings).
/// </summary>
public static class LlmProviderFactory
{
    public const string DefaultProviderEnvVar = "EVA_LLM_API_KEY";

    public static ILlmProvider Create(
        IConfiguration configuration, ILogger? logger = null, ISecretStore? secrets = null)
    {
        var log = logger ?? NullLogger.Instance;

        var name = configuration["llm:provider"];
        if (string.IsNullOrWhiteSpace(name) ||
            name.Equals("mock", StringComparison.OrdinalIgnoreCase))
        {
            log.LogInformation("LLM provider: mock (default — no models required, §13)");
            return new MockLlmProvider();
        }

        if (name.Equals("openai-compat", StringComparison.OrdinalIgnoreCase))
        {
            var baseUrl = configuration["llm:openaiCompat:baseUrl"];
            if (string.IsNullOrWhiteSpace(baseUrl))
            {
                log.LogWarning("llm:provider=openai-compat but llm:openaiCompat:baseUrl is unset — falling back to mock");
                return new MockLlmProvider();
            }

            var options = new OpenAiCompatOptions(
                BaseUrl: baseUrl,
                ApiKey: ResolveApiKey(configuration, secrets),
                Model: configuration["llm:openaiCompat:model"] ?? "default",
                Temperature: ParseDouble(configuration["llm:openaiCompat:temperature"]),
                MaxTokens: ParseInt(configuration["llm:openaiCompat:maxTokens"]));

            log.LogInformation("LLM provider: openai-compat → {BaseUrl} (model: {Model}, key: {KeySource})",
                options.BaseUrl, options.Model,
                options.ApiKey is null ? "none" : "configured");
            return new OpenAiCompatProvider(options);
        }

        log.LogWarning("Unknown llm:provider '{Name}' — falling back to mock (known: mock, openai-compat)", name);
        return new MockLlmProvider();
    }

    /// <summary>Env var named by `llm:openaiCompat:apiKeyEnv` (default EVA_LLM_API_KEY), else the
    /// credential store, else the literal config value.</summary>
    public static string? ResolveApiKey(IConfiguration configuration, ISecretStore? secrets = null)
    {
        var envVarName = configuration["llm:openaiCompat:apiKeyEnv"] ?? DefaultProviderEnvVar;
        var fromEnv = Environment.GetEnvironmentVariable(envVarName);
        return !string.IsNullOrWhiteSpace(fromEnv)
            ? fromEnv
            : NullIfBlank(secrets?.TryRead(SecretNames.OpenAiCompatApiKey))
              ?? NullIfBlank(configuration["llm:openaiCompat:apiKey"]);
    }

    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value;

    private static double? ParseDouble(string? value) =>
        double.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : null;

    private static int? ParseInt(string? value) =>
        int.TryParse(value, out var i) ? i : null;
}
