namespace Eva.Backend.Abstractions;

/// <summary>
/// Read access to the platform credential store (§6.9/§9). Deliberately read-only: Eva
/// never writes secrets — the user stores them with the OS tooling.
/// </summary>
public interface ISecretStore
{
    /// <summary>The secret stored under <paramref name="name"/> (see <see cref="SecretNames"/>),
    /// or <c>null</c> when absent or unreadable. Never throws for a missing entry.</summary>
    string? TryRead(string name);
}

/// <summary>Credential-store entry names (Windows: the generic credential's target name).</summary>
public static class SecretNames
{
    public const string OpenAiCompatApiKey = "Eva/llm/openaiCompat/apiKey";
}
