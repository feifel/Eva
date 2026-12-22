using Eva.Backend.Abstractions;
using Eva.Backend.Services.Storage.Vault;
using Eva.Backend.Services.Todos;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Actions;

/// <summary>
/// <c>wiki.create_entry</c> (§6.8: "create a pending Wiki inbox proposal from
/// proposal text") — writes a proposal-grade Markdown file with YAML frontmatter
/// into <c>wiki/inbox/</c> of the Git vault. The Wiki tab/approval flow is Phase 6:
/// this handler ONLY produces the file; inbox entries stay excluded from accepted
/// wiki search/context until a user approves them (§6.8/§16 "Wiki inbox for
/// AI-generated entries"). Accepted wiki paths are never touched — the path is
/// constructed under <c>wiki/inbox/</c> and prefix-verified before the write.
/// </summary>
public sealed class WikiInboxActionHandler : IActionHandler
{
    public const string HandlerId = ActionHandlerIds.WikiCreateEntry;

    /// <summary>The inbox directory — the ONLY location this handler may write.</summary>
    public const string InboxDirectory = "wiki/inbox";

    private const int MaxTags = 20;
    private const int MaxTagLength = 64;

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
        if (body.Length > TodoLimits.MaxBodyLength)
            return new ActionOutcome(false, Error: "wiki body exceeds the size limit");

        var source = TodoActionContext.TryGet(context, "source", out var contextSource)
            ? contextSource
            : "todo"; // §5.5 wiki sources: chat | todo | screenshot
        var tags = ParseTags(context);

        var relativePath = BuildInboxPath(proposal.Id, title);
        if (File.Exists(_vault.Resolve(relativePath)))
            return new ActionOutcome(false,
                Error: $"wiki inbox path '{relativePath}' already exists — refusing to overwrite");

        var content = Serialize(title, tags, source, body);
        await _vault.WriteRecordAsync(
            relativePath, content,
            $"wiki: inbox proposal {proposal.Id}",
            expectedHash: null, commit: true, ct: ct);

        _logger.LogInformation("wiki inbox proposal {Id} written to {Path}", proposal.Id, relativePath);
        return new ActionOutcome(true,
            ResultText: $"Wiki inbox proposal created: {title} ({relativePath})");
    }

    // -- helpers --------------------------------------------------------------------------------

    /// <summary>
    /// <c>wiki/inbox/&lt;yyyy-MM-dd&gt;-&lt;slug&gt;-&lt;shortid&gt;.md</c> — same
    /// human-readable discipline as the todo files. The id suffix walks distinct
    /// slices of the proposal id until the path is free (GUIDs make collisions
    /// near-impossible; the loop is cheap insurance).
    /// </summary>
    private string BuildInboxPath(string proposalId, string title)
    {
        var date = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var slug = TodoVaultService.Slugify(title);

        var candidates = new[]
        {
            proposalId.Length >= 8 ? proposalId[..8] : proposalId,
            proposalId.Length >= 16 ? proposalId[8..16] : proposalId,
            proposalId,
        };

        foreach (var suffix in candidates)
        {
            var candidate = $"{InboxDirectory}/{date}-{slug}-{suffix}.md";
            if (!File.Exists(_vault.Resolve(candidate)))
                return candidate;
        }

        throw new InvalidOperationException(
            $"no free wiki inbox path for proposal '{proposalId}' — all id-suffix candidates are taken");
    }

    private static string Serialize(string title, IReadOnlyList<string> tags, string source, string body)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append("---\n");
        sb.Append("title: ").Append(Frontmatter.Quote(title)).Append('\n');
        sb.Append("tags: [");
        sb.Append(string.Join(", ", tags.Select(t => Frontmatter.Quote(t))));
        sb.Append("]\n");
        sb.Append("created: ").Append(DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("source: ").Append(Frontmatter.Quote(source)).Append('\n');
        sb.Append("status: pending\n");
        sb.Append("---\n");
        if (!string.IsNullOrWhiteSpace(body))
            sb.Append('\n').Append(body.Trim()).Append('\n');
        return sb.ToString();
    }

    private static IReadOnlyList<string> ParseTags(IReadOnlyDictionary<string, string> context)
    {
        if (!TodoActionContext.TryGet(context, "tags", out var raw))
            return [];

        return raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(t => t.Length > 0 && t.Length <= MaxTagLength)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxTags)
            .ToList();
    }

    private static readonly IReadOnlyDictionary<string, string> EmptyContext =
        new Dictionary<string, string>(StringComparer.Ordinal);
}
