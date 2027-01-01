using Eva.Backend.Abstractions;
using Eva.Backend.Services.M365;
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
/// Optional sampling/knob keys (<c>llm:openaiCompat:temperature|maxTokens|topP|topK|
/// enableThinking</c>) flow into <see cref="OpenAiCompatOptions"/> — absent or
/// unparseable values are simply never sent (the provider omits the field/kwarg).
/// </summary>
public static class LlmProviderFactory
{
    public const string DefaultProviderEnvVar = "EVA_LLM_API_KEY";

    public static ILlmProvider Create(
        IConfiguration configuration, ILogger? logger = null, ISecretStore? secrets = null,
        Func<ILlmProvider>? gitHubCopilot = null,
        Func<ILlmProvider>? m365 = null, bool m365SignedIn = false,
        IModelManager? modelManager = null) =>
        Create(configuration, logger, secrets, gitHubCopilot, m365, m365SignedIn, modelManager, null, null);

    internal static ILlmProvider Create(
        IConfiguration configuration, ILogger? logger, ISecretStore? secrets,
        Func<ILlmProvider>? gitHubCopilot,
        Func<ILlmProvider>? m365, bool m365SignedIn, IModelManager? modelManager,
        Func<ICopilotRuntime>? strataSearch, TavilySearchClient? tavily, Func<ICopilotRuntime>? strataFetch = null)
    {
        var log = logger ?? NullLogger.Instance;

        var name = SelectProvider(configuration, secrets?.CanWrite ?? false, m365SignedIn);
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

            // Sampling + thinking knobs — ALL optional: absent/unparseable (or, for
            // topP/topK, out of range) → null → the provider never sends the field /
            // the chat_template_kwargs.enable_thinking kwarg. The topP/topK ranges
            // mirror LocalModelLlmOptions.Bind (the same provider sits underneath it).
            var topP = ParseDouble(configuration["llm:openaiCompat:topP"]);
            if (topP is null or <= 0 or > 1)
                topP = null;
            var topK = ParseInt(configuration["llm:openaiCompat:topK"]);
            if (topK is null or <= 0)
                topK = null;

            var options = new OpenAiCompatOptions(
                BaseUrl: baseUrl,
                ApiKey: ResolveApiKey(configuration, secrets),
                Model: configuration["llm:openaiCompat:model"] ?? "default",
                Temperature: ParseDouble(configuration["llm:openaiCompat:temperature"]),
                MaxTokens: ParseInt(configuration["llm:openaiCompat:maxTokens"]),
                TopP: topP,
                TopK: topK,
                EnableThinking: ParseNullableBool(configuration["llm:openaiCompat:enableThinking"]));

            log.LogInformation("LLM provider: openai-compat → {BaseUrl} (model: {Model}, key: {KeySource})",
                options.BaseUrl, options.Model,
                options.ApiKey is null ? "none" : "configured");
            var plain = new OpenAiCompatProvider(options);
            var enabled = bool.TryParse(configuration["llm:openaiCompat:strataWebSearchEnabled"], out var optIn) && optIn;
            var fetchEnabled = bool.TryParse(configuration["llm:openaiCompat:strataWebFetchEnabled"], out var optInFetch) && optInFetch;
            var search = tavily is not null && StrataWebSearchProvider.CanConfigure(
                OperatingSystem.IsLinux(), enabled, baseUrl, hasKey: true) ? strataSearch?.Invoke() : null;
            var fetch = StrataWebSearchProvider.CanConfigureFetch(OperatingSystem.IsLinux(), fetchEnabled, baseUrl)
                ? strataFetch?.Invoke() : null;
            return search is not null || fetch is not null
                ? new StrataWebSearchProvider(plain, options, search, tavily, fetch)
                : plain;
        }

        if (name.Equals(LocalModelLlmProvider.ProviderId, StringComparison.OrdinalIgnoreCase))
        {
            if (modelManager is null)
            {
                log.LogWarning("llm:provider=local-model but no model manager is registered — falling back to mock");
                return new MockLlmProvider();
            }

            return new LocalModelLlmProvider(
                modelManager, LocalModelLlmOptions.Bind(configuration), logger: log);
        }

        if (name.Equals(GitHubCopilotProvider.ProviderId, StringComparison.OrdinalIgnoreCase) &&
            gitHubCopilot is not null)
        {
            log.LogInformation("LLM provider: github-copilot (GitHub Copilot SDK)");
            return gitHubCopilot();
        }

        if (name.Equals(M365GraphProvider.ProviderId, StringComparison.OrdinalIgnoreCase) && m365 is not null)
        {
            log.LogInformation("LLM provider: m365-graph (Microsoft 365 Copilot, experimental beta API)");
            return m365();
        }

        log.LogWarning("Unknown llm:provider '{Name}' — falling back to mock (known: mock, openai-compat, local-model, m365-graph, github-copilot, auto)", name);
        return new MockLlmProvider();
    }

    /// <summary>
    /// The configured provider name. <c>auto</c> resolves by what is configured (§6.3):
    /// GitHub Copilot (client id and a secure token store — so not on Linux), else the OpenAI-compatible endpoint, else mock.
    /// M365 Copilot comes first when it is configured and already signed in (Windows).
    /// </summary>
    public static string? SelectProvider(
        IConfiguration configuration, bool secretStoreAvailable, bool m365SignedIn = false)
    {
        var name = configuration["llm:provider"];
        if (name is null || !name.Equals("auto", StringComparison.OrdinalIgnoreCase))
            return name;

        if (m365SignedIn)
            return M365GraphProvider.ProviderId;
        var copilot = GitHubCopilotOptions.Bind(configuration);
        if (copilot.ClientId is not null && secretStoreAvailable)
            return GitHubCopilotProvider.ProviderId;
        if (!string.IsNullOrWhiteSpace(configuration["llm:openaiCompat:baseUrl"]))
            return "openai-compat";
        if (!string.IsNullOrWhiteSpace(configuration["llm:localModel:modelId"]))
            return LocalModelLlmProvider.ProviderId;
        return "mock";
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

    /// <summary>Strict <c>true</c>/<c>false</c> (case-insensitive); anything else —
    /// absent, blank, garbage — stays <c>null</c> (= the setting is never sent).</summary>
    private static bool? ParseNullableBool(string? value) =>
        bool.TryParse(value, out var b) ? b : null;
}
