using Eva.Backend.Abstractions;
using Eva.Backend.Services.Storage.Vault;
using Eva.Backend.Services.Todos;
using Eva.Backend.Services.Wiki;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Actions;

/// <summary>
/// <c>wiki.create_entry</c> (§6.8: "create a pending Wiki inbox proposal from
/// proposal text") — writes a proposal-grade Markdown file with YAML frontmatter
/// into <c>wiki/inbox/</c> of the Git data vault (shared layout helper
/// <see cref="WikiInboxFile"/>; Phase 6 owns the approval flow). The inbox directory
/// is the ONLY location this handler may write (prefix-verified); inbox entries stay
/// excluded from accepted wiki search/context until a user approves them (§6.8/§16
/// "Wiki inbox for AI-generated entries"). Accepted wiki paths are never touched.
/// </summary>
public sealed class WikiInboxActionHandler : IActionHandler
{
    public const string HandlerId = ActionHandlerIds.WikiCreateEntry;

    /// <summary>The inbox directory — the ONLY location this handler may write.</summary>
    public const string InboxDirectory = WikiVaultService.InboxDirectory;

    private readonly VaultStore _vault;
    private readonly ILogger<WikiInboxActionHandler> _logger;

    public WikiInboxActionHandler(
        VaultStore vault,
        ILogger<WikiInboxActionHandler>? logger = null)
    {
        _vault = vault;
        _logger = logger ?? NullLogger<WikiInboxActionHandler>.Instance;
    }

    public string Id => HandlerId;

    public async Task<ActionOutcome> ExecuteAsync(ActionProposal proposal, CancellationToken ct = default)
    {
        var context = proposal.Context ?? EmptyContext;

        var title = !string.IsNullOrWhiteSpace(proposal.Title)
            ? proposal.Title.Trim()
            : TodoActionContext.TryGet(context, "title", out var contextTitle) ? contextTitle : null;
        if (string.IsNullOrWhiteSpace(title))
            return new ActionOutcome(false, Error: "wiki.create_entry needs a title (the proposal title)");
        if (title.Length > TodoLimits.MaxTitleLength)
            return new ActionOutcome(false, Error: "wiki title exceeds the size limit");

        var body = proposal.Body is { Length: > 0 }
            ? proposal.Body
            : TodoActionContext.TryGet(context, "body", out var contextBody) ? contextBody : string.Empty;
        if (body.Length > WikiLimits.MaxBodyLength)
            return new ActionOutcome(false, Error: "wiki body exceeds the size limit");

        var source = TodoActionContext.TryGet(context, "source", out var contextSource)
            ? contextSource
            : "todo"; // §5.5 wiki sources: chat | todo | screenshot
        var tags = WikiVocabulary.ParseTags(TodoActionContext.TryGet(context, "tags", out var contextTags)
            ? contextTags
            : null);

        var now = DateTimeOffset.UtcNow;
        var relativePath = WikiInboxFile.BuildPath(proposal.Id, title, now, _vault.RootPath);
        if (File.Exists(_vault.Resolve(relativePath)))
            return new ActionOutcome(false,
                Error: $"wiki inbox path '{relativePath}' already exists — refusing to overwrite");

        // Phase-5 layout (unchanged): no id/source_context/confidence fields — the
        // cache falls back to the filename stem as the proposal id, exactly as before.
        var content = WikiInboxFile.Serialize(null, title, tags, source, body, now);
        await _vault.WriteRecordAsync(
            relativePath, content,
            $"wiki: inbox proposal {proposal.Id}",
            expectedHash: null, commit: true, ct: ct);

        _logger.LogInformation("wiki inbox proposal {Id} written to {Path}", proposal.Id, relativePath);
        return new ActionOutcome(true,
            ResultText: $"Wiki inbox proposal created: {title} ({relativePath})");
    }

    private static readonly IReadOnlyDictionary<string, string> EmptyContext =
        new Dictionary<string, string>(StringComparer.Ordinal);
}
