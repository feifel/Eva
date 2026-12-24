using Microsoft.Extensions.Configuration;

namespace Eva.Backend.Services.M365;

/// <summary>
/// `m365:*` config (§6.4). Everything is off until <c>enabled</c>; nothing calls Graph on its
/// own unless <c>backgroundPolling</c> (counters) / <c>backgroundCalls</c> (Copilot) is set.
/// Scopes are derived from the enabled features only (least privilege).
/// </summary>
public sealed record M365Options(
    bool Enabled = false,
    string? TenantId = null,
    string? ClientId = null,
    bool Broker = true,
    bool Chat = false,
    bool MailCounter = true,
    bool TeamsCounter = true,
    bool MailDraft = false,
    bool BackgroundPolling = false,
    bool BackgroundCalls = false,
    bool WebGrounding = false,
    bool TestTokenMode = false)
{
    /// <summary>The Copilot Chat API needs all seven (Microsoft docs: no smaller set works).</summary>
    public static readonly IReadOnlyList<string> ChatScopes =
    [
        "Sites.Read.All", "Mail.Read", "People.Read.All", "OnlineMeetingTranscript.Read.All",
        "Chat.Read", "ChannelMessage.Read.All", "ExternalItem.Read.All",
    ];

    public const string MailCounterScope = "Mail.ReadBasic";
    public const string TeamsCounterScope = "Chat.Read";
    public const string MailDraftScope = "Mail.ReadWrite";

    /// <summary>TEMPORARY Graph Explorer token mode (§6.4, §16): no app registration.</summary>
    public bool TokenMode => Enabled && TestTokenMode;

    /// <summary>Tenant and client id are set and plausible (never "common"), or the temporary
    /// token mode, which needs neither.</summary>
    public bool Configured => TokenMode ||
        Guid.TryParse(ClientId, out _) && !string.IsNullOrWhiteSpace(TenantId) &&
        TenantId is not ("common" or "organizations" or "consumers") &&
        TenantId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.');

    /// <summary>Whether a draft handler may be proposed and executed; true for other handlers.</summary>
    public bool Offers(string handlerId) => handlerId.ToLowerInvariant() switch
    {
        "mail.draft" => Enabled && Configured && MailDraft,
        "teams.draft" => Enabled && Configured,
        _ => true,
    };

    /// <summary>What the sign-in asks for.</summary>
    public IReadOnlyList<string> Scopes
    {
        get
        {
            var scopes = new List<string>();
            if (Chat) scopes.AddRange(ChatScopes);
            if (MailCounter) scopes.Add(MailCounterScope);
            if (TeamsCounter) scopes.Add(TeamsCounterScope);
            if (MailDraft) scopes.Add(MailDraftScope);
            return scopes.Distinct().ToList();
        }
    }

    public static M365Options Bind(IConfiguration configuration, bool? windows = null)
    {
        string? Value(string key) =>
            configuration["m365:" + key] is { } v && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;
        bool Flag(string key, bool fallback) => bool.TryParse(Value(key), out var b) ? b : fallback;

        return new M365Options(
            Enabled: Flag("enabled", false),
            TenantId: Value("tenantId"),
            ClientId: Value("clientId"),
            Broker: Flag("broker", true),
            Chat: Flag("features:chat", false),
            MailCounter: Flag("features:mailCounter", true),
            TeamsCounter: Flag("features:teamsCounter", true),
            MailDraft: Flag("features:mailDraft", false),
            BackgroundPolling: Flag("backgroundPolling", false),
            BackgroundCalls: Flag("backgroundCalls", false),
            WebGrounding: Flag("webGrounding", false),
            // Windows only: the token is copied from the Windows work machine.
            TestTokenMode: (windows ?? OperatingSystem.IsWindows()) && Flag("testTokenMode", false));
    }
}
