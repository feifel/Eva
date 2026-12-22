using System.Text.Json;
using System.Text.Json.Nodes;
using Eva.Backend.Services.State;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Storage.Vault;
using Eva.Backend.Services.Todos;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Voice;

/// <summary>§5.4: the voice proposal lifecycle — pending → accepted | rejected.</summary>
public static class VoiceProposalStatus
{
    public const string Pending = "pending";
    public const string Accepted = "accepted";
    public const string Rejected = "rejected";

    public static readonly IReadOnlyList<string> All = [Pending, Accepted, Rejected];
}

/// <summary>
/// One LLM-proposed voice todo (§5.4: "an LLM pass over recent transcripts proposes todo
/// entries … shown in the TODO tab for one-click accept/edit/reject"). Durable form: one
/// entry of the <c>proposals</c> array in <c>voice/proposals.json</c> (a MUTABLE-state
/// collection — status flips and edits rewrite the file with conflict detection, unlike
/// the append-only transcripts JSONL). Cache mirror: <c>voice_proposals</c>.
/// </summary>
public sealed record VoiceProposal(
    string Id,
    string Status,
    string Title,
    string? Notes,
    string? Due,
    IReadOnlyList<string> TranscriptIds,
    string? TranscriptExcerpt,
    string? TodoId,
    DateTimeOffset CreatedAt,
    DateTimeOffset? DecidedAt)
{
    public VoiceProposal WithStatus(string status, DateTimeOffset? decidedAt, string? todoId) =>
        this with { Status = status, DecidedAt = decidedAt, TodoId = todoId };

    /// <summary>CamelCase JSON options for the durable proposals file (REST/SSE shape).</summary>
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
    };
}

/// <summary>
/// Voice todo proposal lifecycle (§5.4): listing, one-click ACCEPT (creates the real
/// todo with <c>source=voice</c> + guarantees ≥1 AI-proposed next action via
/// <see cref="TodoProposalService.EnsureProposalsAsync"/>), REJECT and EDIT (while
/// pending). Durable vault-first persistence of <c>voice/proposals.json</c> with
/// conflict-checked RMW + bounded retry (§6.7 discipline); the SQLite
/// <c>voice_proposals</c> mirror is a cache artifact. Every lifecycle change publishes
/// <c>voice-proposal-updated</c> (accept additionally rides TodoService's
/// <c>todo-updated</c>).
/// </summary>
public sealed class VoiceTodoProposalService
{
    /// <summary>Durable proposals file (vault-relative).</summary>
    public const string ProposalsVaultPath = "voice/proposals.json";

    /// <summary>Cap for the transcript excerpt carried on a proposal (and onto the todo body).</summary>
    public const int MaxExcerptLength = 2000;

    /// <summary>Dedupe window: recent proposals compared against new extraction output.</summary>
    public const int DedupeProposalLimit = 200;

    /// <summary>Dedupe window: voice-source todos compared against new extraction output.</summary>
    public const int DedupeTodoLimit = 500;

    private readonly VaultStore _vault;
    private readonly VoiceTodoRepository _repository;
    private readonly ITodoService _todos;
    private readonly TodoProposalService _todoProposals;
    private readonly EvaEventHub _events;
    private readonly ILogger<VoiceTodoProposalService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public VoiceTodoProposalService(
        VaultStore vault,
        VoiceTodoRepository repository,
        ITodoService todos,
        TodoProposalService todoProposals,
        EvaEventHub events,
        ILogger<VoiceTodoProposalService>? logger = null)
    {
        _vault = vault;
        _repository = repository;
        _todos = todos;
        _todoProposals = todoProposals;
        _events = events;
        _logger = logger ?? NullLogger<VoiceTodoProposalService>.Instance;
    }

    // -- reads ---------------------------------------------------------------------------

    public async Task<IReadOnlyList<VoiceProposal>> ListAsync(
        string? status, int limit = 100, CancellationToken ct = default)
    {
        var rows = await _repository.ListProposalsAsync(status, limit, ct);
        return rows.Select(ToRecord).ToList();
    }

    public async Task<VoiceProposal?> GetAsync(string id, CancellationToken ct = default)
    {
        var row = await _repository.GetProposalAsync(id, ct);
        return row is null ? null : ToRecord(row);
    }

    // -- extraction path (append) ----------------------------------------------------------

    /// <summary>
    /// Persists the proposals produced by ONE extraction pass: all of them into the
    /// durable file in a single conflict-checked rewrite + commit, then the cache mirror.
    /// An empty batch is a no-op.
    /// </summary>
    public async Task AppendProposalsAsync(
        IReadOnlyList<VoiceProposal> proposals, CancellationToken ct = default)
    {
        if (proposals.Count == 0)
            return;

        await _gate.WaitAsync(ct);
        try
        {
            await RewriteProposalsAsync(nodes =>
            {
                foreach (var proposal in proposals)
                    nodes.Add(ToJson(proposal));
            }, ct);

            foreach (var proposal in proposals)
                await MirrorAsync(proposal, ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    // -- lifecycle -------------------------------------------------------------------------

    /// <summary>
    /// ACCEPT a pending proposal (§5.4 one-click accept): creates the real todo
    /// (<c>source=voice</c>, body = notes + transcript excerpt, due carried over),
    /// guarantees ≥1 AI-proposed next action, then flips the proposal to accepted.
    /// Throws <see cref="InvalidOperationException"/> when the id is unknown or the
    /// proposal is not pending (the endpoint maps those to 404/409).
    /// </summary>
    public async Task<VoiceProposal> AcceptAsync(string id, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var proposal = await RequirePendingAsync(id, ct);

            var todo = await _todos.CreateAsync(new TodoCreateInput(
                Title: proposal.Title,
                Body: BuildTodoBody(proposal),
                Source: TodoSource.Voice,
                Due: proposal.Due), ct);

            // §5.5: "every todo shows at least one AI-proposed next action" — best
            // effort like the quick-add endpoint (the accept never fails because of it).
            try
            {
                await _todoProposals.EnsureProposalsAsync(todo.Id, ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "proposal attachment failed for voice todo {Id}", todo.Id);
            }

            var accepted = proposal.WithStatus(VoiceProposalStatus.Accepted, DateTimeOffset.UtcNow, todo.Id);
            await RewriteProposalsAsync(nodes => ReplaceById(nodes, id, ToJson(accepted)), ct);
            await MirrorAsync(accepted, ct);
            Publish("accepted", accepted);

            _logger.LogInformation("voice proposal {Id} accepted → todo {TodoId}", id, todo.Id);
            return accepted;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>REJECT a pending proposal (status flip, committed). Same error mapping as accept.</summary>
    public async Task<VoiceProposal> RejectAsync(string id, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var proposal = await RequirePendingAsync(id, ct);
            var rejected = proposal.WithStatus(VoiceProposalStatus.Rejected, DateTimeOffset.UtcNow, null);
            await RewriteProposalsAsync(nodes => ReplaceById(nodes, id, ToJson(rejected)), ct);
            await MirrorAsync(rejected, ct);
            Publish("rejected", rejected);
            return rejected;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// EDIT a pending proposal (title/notes/due). Field semantics mirror the todo PATCH:
    /// null = leave unchanged, "" = clear (notes/due). Title must stay non-empty and
    /// within <see cref="Todos.TodoLimits.MaxTitleLength"/>; <c>due</c> is normalized
    /// (invalid → <see cref="ArgumentException"/>). Edits on decided proposals throw
    /// <see cref="InvalidOperationException"/> (409).
    /// </summary>
    public async Task<VoiceProposal> EditAsync(
        string id, string? title, string? notes, string? due, CancellationToken ct = default)
    {
        if (title is not null)
        {
            var trimmed = title.Trim();
            if (trimmed.Length == 0)
                throw new ArgumentException("title cannot be empty");
            if (trimmed.Length > TodoLimits.MaxTitleLength)
                throw new ArgumentException($"title exceeds the {TodoLimits.MaxTitleLength} character limit");
        }
        if (notes is not null && notes.Length > TodoLimits.MaxBodyLength)
            throw new ArgumentException($"notes exceed the {TodoLimits.MaxBodyLength} character limit");

        // Invalid due → ArgumentException (the endpoint maps it to 400); null stays null.
        var normalizedDue = TodoVocabulary.NormalizeDue(due);

        await _gate.WaitAsync(ct);
        try
        {
            var proposal = await RequirePendingAsync(id, ct);
            var edited = proposal with
            {
                Title = title is null ? proposal.Title : title.Trim(),
                Notes = notes is null ? proposal.Notes : (notes.Length == 0 ? null : notes),
                Due = due is null ? proposal.Due : normalizedDue,
            };
            await RewriteProposalsAsync(nodes => ReplaceById(nodes, id, ToJson(edited)), ct);
            await MirrorAsync(edited, ct);
            Publish("edited", edited);
            return edited;
        }
        finally
        {
            _gate.Release();
        }
    }

    // -- helpers ----------------------------------------------------------------------------

    private async Task<VoiceProposal> RequirePendingAsync(string id, CancellationToken ct)
    {
        var proposal = await _repository.GetProposalAsync(id, ct)
            ?? throw new KeyNotFoundException($"voice proposal '{id}' not found");
        if (!string.Equals(proposal.Status, VoiceProposalStatus.Pending, StringComparison.Ordinal))
            throw new InvalidOperationException($"voice proposal '{id}' is already {proposal.Status}");
        return ToRecord(proposal);
    }

    /// <summary>The todo body of an accepted voice proposal: notes + the transcript excerpt.</summary>
    private static string? BuildTodoBody(VoiceProposal proposal)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(proposal.Notes))
            parts.Add(proposal.Notes.Trim());
        if (!string.IsNullOrWhiteSpace(proposal.TranscriptExcerpt))
            parts.Add("Voice transcript excerpt:\n" + proposal.TranscriptExcerpt.Trim());

        if (parts.Count == 0)
            return null;

        var body = string.Join("\n\n", parts);
        return body.Length <= TodoLimits.MaxBodyLength
            ? body
            : string.Concat(body.AsSpan(0, TodoLimits.MaxBodyLength), "…");
    }

    /// <summary>
    /// Normalizes a proposal title for the extraction dedupe set: lowercase, trimmed,
    /// whitespace collapsed, trailing sentence punctuation stripped — so "Remind me
    /// about X!" and "remind me about x" collide.
    /// </summary>
    public static string NormalizeTitle(string title)
    {
        var normalized = string.Join(' ', title.Split((char[])null!, StringSplitOptions.RemoveEmptyEntries))
            .Trim()
            .ToLowerInvariant();
        return normalized.TrimEnd('.', '!', '?', ',', ';', ':');
    }

    private void Publish(string action, VoiceProposal proposal) =>
        _events.Publish(new ServerEvent(
            "voice-proposal-updated",
            new { action, id = proposal.Id, todoId = proposal.TodoId },
            DateTimeOffset.UtcNow));

    // -- durable proposals.json RMW ----------------------------------------------------------

    /// <summary>
    /// Conflict-checked read-modify-write of <c>voice/proposals.json</c> (§6.7): reads
    /// the array + the file hash, applies <paramref name="modify"/>, writes with
    /// <c>expectedHash</c>; a Conflict re-runs the cycle (bounded) instead of silently
    /// clobbering an external change. Commits immediately — proposals are user-paced,
    /// low-frequency mutations and an accept must never be lost on a crash.
    /// </summary>
    private async Task RewriteProposalsAsync(Action<List<JsonNode>> modify, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            var (nodes, expectedHash) = await ReadProposalsWithHashAsync(ct);
            modify(nodes);

            var array = new JsonArray(nodes.ToArray());
            var doc = new JsonObject { ["proposals"] = array };
            var content = doc.ToJsonString(VoiceProposal.JsonOptions) + "\n";

            var result = await _vault.WriteRecordAsync(
                ProposalsVaultPath, content, "voice: proposal lifecycle change",
                expectedHash: expectedHash, commit: true, ct: ct);

            if (result.Status != VaultWriteStatus.Conflict)
                return;

            if (attempt >= TranscriptVaultService.MaxConflictRetries)
                throw new VaultException(
                    $"'{ProposalsVaultPath}' changed externally {attempt}x during rewrite — " +
                    "refusing to clobber the external change (retry the operation)");

            _logger.LogWarning(
                "'{Path}' changed externally mid-rewrite — re-reading (attempt {Attempt}/{Max})",
                ProposalsVaultPath, attempt, TranscriptVaultService.MaxConflictRetries);
        }
    }

    private async Task<(List<JsonNode> Nodes, string? Hash)> ReadProposalsWithHashAsync(CancellationToken ct)
    {
        var full = _vault.Resolve(ProposalsVaultPath);
        if (!File.Exists(full))
            return ([], null);

        var text = await File.ReadAllTextAsync(full, ct);
        var nodes = new List<JsonNode>();
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("proposals", out var proposals) &&
                proposals.ValueKind == JsonValueKind.Array)
            {
                foreach (var element in proposals.EnumerateArray())
                {
                    if (JsonNode.Parse(element.GetRawText()) is { } node)
                        nodes.Add(node);
                }
            }
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex,
                "'{Path}' is not valid JSON — proposals will be appended to an empty list " +
                "(the external file is preserved in Git history)", ProposalsVaultPath);
        }
        return (nodes, RecordHashing.Compute(text));
    }

    private static void ReplaceById(List<JsonNode> nodes, string id, JsonNode replacement)
    {
        for (var i = 0; i < nodes.Count; i++)
        {
            if (nodes[i] is JsonObject obj &&
                obj["id"]?.GetValue<string>() == id)
            {
                nodes[i] = replacement;
                return;
            }
        }
        // Self-heal: the id vanished externally — append rather than drop the mutation.
        nodes.Add(replacement);
    }

    private static JsonNode ToJson(VoiceProposal proposal)
    {
        var obj = new JsonObject
        {
            ["id"] = proposal.Id,
            ["status"] = proposal.Status,
            ["title"] = proposal.Title,
            ["transcriptIds"] = new JsonArray(proposal.TranscriptIds.Select(id => (JsonNode?)id).ToArray()),
            ["createdAt"] = proposal.CreatedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
        };
        if (proposal.Notes is not null) obj["notes"] = proposal.Notes;
        if (proposal.Due is not null) obj["due"] = proposal.Due;
        if (proposal.TranscriptExcerpt is not null) obj["transcriptExcerpt"] = proposal.TranscriptExcerpt;
        if (proposal.TodoId is not null) obj["todoId"] = proposal.TodoId;
        if (proposal.DecidedAt is not null)
            obj["decidedAt"] = proposal.DecidedAt.Value.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        return obj;
    }

    private static VoiceProposal ToRecord(VoiceProposalRow row) => new(
        row.Id, row.Status, row.Title, row.Notes, row.Due,
        ParseTranscriptIds(row.TranscriptIds), row.TranscriptExcerpt, row.TodoId,
        ParseTimestamp(row.CreatedAt) ?? DateTimeOffset.MinValue,
        ParseTimestamp(row.DecidedAt));

    private static IReadOnlyList<string> ParseTranscriptIds(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Array
                ? doc.RootElement.EnumerateArray()
                    .Select(e => e.GetString())
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .Select(s => s!)
                    .ToList()
                : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static DateTimeOffset? ParseTimestamp(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? null
            : DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind, out var parsed)
                ? parsed
                : null;

    private async Task MirrorAsync(VoiceProposal proposal, CancellationToken ct)
    {
        try
        {
            await _repository.UpsertProposalAsync(new VoiceProposalRow(
                proposal.Id, proposal.Status, proposal.Title, proposal.Notes, proposal.Due,
                JsonSerializer.Serialize(proposal.TranscriptIds), proposal.TranscriptExcerpt,
                proposal.TodoId,
                proposal.CreatedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                proposal.DecidedAt?.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                ProposalsVaultPath), ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "cache mirror failed for voice proposal {Id} — vault stays authoritative, cache rebuilds on reconciliation",
                proposal.Id);
        }
    }
}
