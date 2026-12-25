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

    // Wave 7a (JIRA + GitLab adapters, §6.10/§9): the adapter PATs. The user stores
    // them with the OS tooling (Windows Credential Manager); Eva only READS them and
    // never writes/logs them. Without the store (Linux dev box) TryRead returns null
    // and the adapters report the honest "not configured" state.
    /// <summary>The JIRA personal access token (PAT) — required for every JIRA call.</summary>
    public const string JiraPat = "Eva/jira/pat";

    /// <summary>The JIRA account e-mail (Cloud basic auth: base64(email:pat)).</summary>
    public const string JiraEmail = "Eva/jira/email";

    /// <summary>The GitLab personal access token (PRIVATE-TOKEN header).</summary>
    public const string GitLabPat = "Eva/gitlab/pat";

    /// <summary>
    /// OPTIONAL separate Tempo API token (Bearer). When absent, the Tempo client falls
    /// back to the Cloud basic-auth pair above (Eva/jira/email + pat) — the lead's
    /// Wave-7a lock. A tenant that requires its own Tempo token stores it HERE
    /// (Windows-time config concern; documented in the report).
    /// </summary>
    public const string TempoApiToken = "Eva/tempo/apiToken";
}
