namespace Eva.Backend.Abstractions;

/// <summary>
/// Access to the platform credential store (§6.9/§9). API keys are stored by the user with
/// the OS tooling; Eva itself writes only tokens it obtained through a sign-in flow.
/// There is deliberately no plaintext fallback: without a store, <see cref="CanWrite"/>
/// is false and sign-in is unavailable.
/// </summary>
public interface ISecretStore
{
    /// <summary>The secret stored under <paramref name="name"/> (see <see cref="SecretNames"/>),
    /// or <c>null</c> when absent or unreadable. Never throws for a missing entry.</summary>
    string? TryRead(string name);

    /// <summary>True when <see cref="Write"/>/<see cref="Delete"/> are backed by a secure store.</summary>
    bool CanWrite => false;

    /// <summary>Creates or replaces the entry. Throws when the store cannot persist it.</summary>
    void Write(string name, string secret) =>
        throw new NotSupportedException("No secure credential store on this platform.");

    /// <summary>Removes the entry; a missing entry is not an error.</summary>
    void Delete(string name) =>
        throw new NotSupportedException("No secure credential store on this platform.");
}

/// <summary>Credential-store entry names (Windows: the generic credential's target name).</summary>
public static class SecretNames
{
    public const string OpenAiCompatApiKey = "Eva/llm/openaiCompat/apiKey";

    public const string GitHubCopilotTokens = "Eva/llm/githubCopilot/tokens";
}
