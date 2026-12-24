using Eva.Backend.Services.Embeddings;
using Eva.Backend.Services.Requests;
using Eva.Backend.Services.State;
using Eva.Backend.Services.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Wiki;

/// <summary>Create input (POST /api/wiki — manual entries save DIRECTLY accepted, §5.5).</summary>
/// <param name="SourceContext">Optional provenance note (Phase 10D-2a: the
/// <c>wiki.create_entry</c> handler carries the draft's source_context through to the
/// accepted entry — §6.7 "inbox proposals preserve their source context"). Capped at
/// <see cref="WikiLimits.MaxSourceContextLength"/> (truncated, never rejected).</param>
public sealed record WikiCreateInput(
    string Title,
    string? Body,
    IReadOnlyList<string>? Tags,
    WikiSource Source,
    string? SourceContext = null);

/// <summary>
/// Patch input (PATCH /api/wiki/{id}). Null = leave unchanged; whitespace title/body
/// = 400 (same discipline as todos). <paramref name="ExpectedHash"/> is the optional
/// optimistic-concurrency token from the last read (<see cref="WikiEntry.Hash"/>);
/// a mismatch surfaces as <see cref="WikiConflictException"/> (409) instead of a
/// stale overwrite.
/// </summary>
public sealed record WikiPatchInput(
    string? Title,
    string? Body,
    IReadOnlyList<string>? Tags,
    bool? Context,
    string? ExpectedHash);

/// <summary>Optional approve overrides (edit & approve, §5.5 tab 4).</summary>
public sealed record WikiInboxApproveInput(string? Title, IReadOnlyList<string>? Tags, string? Body);

/// <summary>One wiki search result: hits + the honest search mode ("fts" in Unit 1;
/// "hybrid" — FTS + embedding similarity — arrives with Unit 2).</summary>
public sealed record WikiSearchResult(IReadOnlyList<WikiSearchHit> Hits, string SearchMode);

/// <summary>
/// Wiki application service (§5.5 tab 4): accepted-entry CRUD (manual entries save
/// directly accepted), the inbox review gate (approve = ONE-commit move inbox →
/// accepted, discard = committed delete), FTS5 search (pending proposals are NEVER
/// searchable — the inbox has no FTS leg at all) and the {wiki_context} producer
/// (toggled entries as chat grounding, §5.5).
///
/// All mutations emit <c>wiki-updated</c> SSE events (kind ∈ created | updated |
/// deleted | inbox_added | inbox_approved | inbox_discarded) — event-driven delivery,
/// no polling. Mutations are serialized by one gate (wiki edits are user-paced);
/// external vault changes are handled by the vault layer's conflict-checked RMW.
/// </summary>
public sealed class WikiService
{
    /// <summary>Sort values accepted by GET /api/wiki?q filter lists.</summary>
    public const string SortUpdated = "updated";
    public const string SortCreated = "created";
    public const string SortTitle = "title";

    /// <summary>Minimum budget one context entry needs to be worth including.</summary>
    private const int MinContextEntryChars = 80;

    private readonly WikiVaultService _vault;
    private readonly WikiRepository _repository;
    private readonly EvaEventHub _events;
    private readonly WikiOptions _options;
    private readonly Func<DateTimeOffset> _clock;
    private readonly ILogger<WikiService> _logger;
    private readonly WikiEmbeddingService? _embeddings;
    private readonly Func<ILegacyProposalFreeze?>? _freezeFactory;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public WikiService(
        WikiVaultService vault,
        WikiRepository repository,
        EvaEventHub events,
        WikiOptions? options = null,
        Func<DateTimeOffset>? clock = null,
        ILogger<WikiService>? logger = null,
        WikiEmbeddingService? embeddings = null,
        Func<ILegacyProposalFreeze?>? freezeFactory = null)
    {
        _vault = vault;
        _repository = repository;
        _events = events;
        _options = options ?? new WikiOptions();
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _logger = logger ?? NullLogger<WikiService>.Instance;
        _embeddings = embeddings; // null when embeddings are disabled → search stays FTS-only
        // LAZY freeze gate (Phase 10D-2a): a factory, not the service itself — the
        // migration service depends back on this one (WikiService ← ILegacyProposalFreeze
        // ← LegacyProposalMigrationService), so resolving it eagerly at construction
        // would be a DI cycle. null = never frozen (tests/rigs).
        _freezeFactory = freezeFactory;
    }

    /// <summary>
    /// Resolves the freeze gate defensively — NEVER throws and NEVER lets a missing or
    /// broken factory sink a background write path. Any problem (factory null, factory
    /// throwing, migration service not registered yet, freeze check throwing) resolves to
    /// <c>false</c> = NOT frozen = the legacy write proceeds. Failing OPEN is the safe
    /// direction here: the producers are re-pointed at the request pipeline anyway, so a
    /// frozen writer only ever fires for a stale caller or a startup-window race, and the
    /// migration is idempotent (a stray legacy record is consumed on the next run).
    /// </summary>
    private async Task<bool> IsLegacyWritesFrozenAsync(CancellationToken ct)
    {
        if (_freezeFactory is null)
            return false;

        ILegacyProposalFreeze? freeze;
        try
        {
            freeze = _freezeFactory(); // may return null until the migration service is registered
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "legacy freeze gate unavailable — treating legacy writes as NOT frozen");
            return false;
        }

        if (freeze is null)
            return false; // fail-open: migration service not registered (yet)

        try
        {
            return await freeze.IsLegacyWritesFrozenAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "legacy freeze check failed — treating legacy writes as NOT frozen");
            return false;
        }
    }

    /// <summary>Payload of the <c>wiki-updated</c> SSE event.</summary>
    public sealed record WikiUpdatedPayload(string Kind, string Id, string? Title = null);

    /// <summary>The vault root (anchors vault-relative paths for the draft flow).</summary>
    public string VaultRoot => _vault.RootPath;

    // -- accepted entries: reads -----------------------------------------------------------

    /// <summary>
    /// Filtered list of ACCEPTED entries. Null/empty filters are absent (Phase-4 rule).
    /// <paramref name="q"/> is sanitized HERE (the service owns the FTS5 contract
    /// regardless of the caller — review M1: raw FTS operators must never reach MATCH;
    /// a query with no usable terms yields an empty list). <paramref name="tag"/>
    /// matches one tag of an entry (case-insensitive).
    /// </summary>
    public async Task<IReadOnlyList<WikiEntry>> ListAsync(
        string? tag, string? q, string? sort, CancellationToken ct = default)
    {
        IReadOnlyList<WikiEntryRow> rows;
        if (string.IsNullOrEmpty(q))
        {
            rows = await _repository.GetAllAsync(ct);
        }
        else if (Eva.Backend.Api.ApiEndpoints.SanitizeFtsQuery(q) is not { } sanitized)
        {
            // No usable FTS terms survived sanitization — nothing can match honestly.
            rows = [];
        }
        else
        {
            var search = await SearchCoreAsync(sanitized, limit: 200, ct);
            var ids = search.Hits.Select(h => h.Id).ToHashSet(StringComparer.Ordinal);
            rows = (await _repository.GetAllAsync(ct)).Where(r => ids.Contains(r.Id)).ToList();
        }

        var entries = new List<WikiEntry>(rows.Count);
        foreach (var r in rows)
            entries.Add(FromRow(r, await HashOfAsync(r.VaultPath, ct)));

        if (!string.IsNullOrWhiteSpace(tag))
        {
            entries = entries
                .Where(e => e.Tags.Any(t => string.Equals(t, tag, StringComparison.OrdinalIgnoreCase)))
                .ToList();
        }

        return sort switch
        {
            SortCreated => entries.OrderByDescending(e => e.CreatedAt).ToList(),
            SortTitle => entries.OrderBy(e => e.Title, StringComparer.OrdinalIgnoreCase).ToList(),
            _ => entries.OrderByDescending(e => e.UpdatedAt).ToList(),
        };
    }

    /// <summary>One accepted entry by id — cache first, bounded vault scan fallback
    /// (self-healing). Null when it exists nowhere.</summary>
    public async Task<WikiEntry?> GetAsync(string id, CancellationToken ct = default)
    {
        var row = await _repository.GetAsync(id, ct);
        if (row is not null)
            return FromRow(row, await HashOfAsync(row.VaultPath, ct));

        // Cache miss — the durable file may exist without a mirror row (tolerated
        // mirror failure): bounded vault scan, self-heals the cache.
        if (await _vault.FindInVaultAsync(id, ct) is { } found)
            return found.Entry with { Hash = await HashOfAsync(found.RelativePath, ct) };
        return null;
    }

    // -- accepted entries: mutations ---------------------------------------------------------

    /// <summary>Create → directly ACCEPTED (durable file + commit → cache mirror
    /// → SSE). §5.5: AI-generated entries must pass the review gate — since the
    /// Phase 10D-2a request-pipeline adoption (lead decision 10D-2a-1) that gate IS
    /// the request approval (02 → 03), so this path serves BOTH the manual create
    /// (the UI) AND the <c>wiki.create_entry</c> action handler (the pipeline's
    /// approved draft) — the legacy inbox gate is frozen (read/migration residual).</summary>
    public async Task<WikiEntry> CreateAsync(WikiCreateInput input, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(input.Title))
            throw new ArgumentException("title is required");
        CheckLength(input.Title, WikiLimits.MaxTitleLength, "title");
        CheckLength(input.Body, WikiLimits.MaxBodyLength, "body");
        var tags = NormalizeTags(input.Tags);

        await _gate.WaitAsync(ct);
        try
        {
            var now = _clock();
            var entry = new WikiEntry(
                Id: Guid.NewGuid().ToString("N"),
                Title: input.Title.Trim(),
                Body: NormalizeOptional(input.Body),
                Tags: tags,
                Source: input.Source,
                Context: false,
                CreatedAt: now,
                UpdatedAt: now,
                SourceContext: TruncateSourceContext(input.SourceContext));

            var path = await _vault.CreateAsync(entry, ct);
            _logger.LogInformation("wiki entry {Id} created at {Path}", entry.Id, path);
            Publish("created", entry.Id, entry.Title);

            // Embedding leg (§6.7, Unit 2): never fails the mutation — a failure stays
            // logged + 'none'/0 and the rebuild pass retries.
            if (_embeddings is not null)
                await _embeddings.TryEmbedAsync(entry, ct);

            return entry with { Hash = await HashOfAsync(path, ct) };
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// User edit (title/tags/body/context — conflict-checked RMW with the vault-layer
    /// expectedHash; the client may additionally pin <see cref="WikiPatchInput.ExpectedHash"/>
    /// for optimistic concurrency). Null when the entry exists neither in cache nor
    /// vault; <see cref="WikiConflictException"/> on token mismatch (409).
    /// </summary>
    public async Task<WikiEntry?> PatchAsync(string id, WikiPatchInput patch, CancellationToken ct = default)
    {
        if (patch.Title is not null && string.IsNullOrWhiteSpace(patch.Title))
            throw new ArgumentException("title must not be empty");
        CheckLength(patch.Title, WikiLimits.MaxTitleLength, "title");
        CheckLength(patch.Body, WikiLimits.MaxBodyLength, "body");
        var tags = patch.Tags is null ? null : NormalizeTags(patch.Tags);

        await _gate.WaitAsync(ct);
        try
        {
            var path = await _vault.FindPathAsync(id, ct);
            if (path is null)
                return null;

            if (patch.ExpectedHash is not null)
            {
                var currentHash = await _vault.CurrentHashAsync(path, ct);
                if (!string.Equals(currentHash, patch.ExpectedHash, StringComparison.Ordinal))
                    throw new WikiConflictException(
                        $"wiki entry '{id}' changed since it was read (expectedHash mismatch) — reload and retry");
            }

            var now = _clock();
            var updated = await _vault.UpdateAsync(
                path,
                record => record with
                {
                    Title = patch.Title is null ? record.Title : patch.Title.Trim(),
                    Body = patch.Body is null ? record.Body
                        : string.IsNullOrWhiteSpace(patch.Body) ? null : patch.Body.Trim(),
                    Tags = tags ?? record.Tags,
                    Context = patch.Context ?? record.Context,
                    UpdatedAt = now,
                },
                $"wiki: update {id}",
                ct);

            _logger.LogInformation("wiki entry {Id} updated", id);
            Publish("updated", id, updated.Title);

            // Embedding leg: the content-hash idempotence check skips unchanged
            // documents (a context-only toggle) for free; changed content re-embeds.
            // A SET-CONTEXT-only edit never reaches here with a changed document.
            if (_embeddings is not null)
                await _embeddings.TryEmbedAsync(updated, ct);

            return updated;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Delete: durable file + commit first, then the cache rows. False when unknown.</summary>
    public async Task<bool> DeleteAsync(string id, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var path = await _vault.FindPathAsync(id, ct);
            if (path is null)
                return false;

            await _vault.DeleteAsync(path, id, ct);
            _logger.LogInformation("wiki entry {Id} deleted", id);
            Publish("deleted", id);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Sets (or, when <paramref name="value"/> is null, TOGGLES) the §5.5 chat-context
    /// flag of an accepted entry. Null when the entry is unknown.
    /// </summary>
    public async Task<WikiEntry?> SetContextAsync(string id, bool? value, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var path = await _vault.FindPathAsync(id, ct);
            if (path is null)
                return null;

            var updated = await _vault.UpdateAsync(
                path,
                record => record with { Context = value ?? !record.Context },
                $"wiki: set context on {id}",
                ct);

            _logger.LogInformation("wiki entry {Id} context set to {Context}", id, updated.Context);
            Publish("updated", id, updated.Title);
            return updated;
        }
        finally
        {
            _gate.Release();
        }
    }

    // -- inbox review gate (the Phase-6 DoD core) -----------------------------------------

    /// <summary>
    /// Pending inbox proposals — cache rows PLUS a bounded vault scan (the Phase-5
    /// <c>wiki.create_entry</c> handler writes files without touching the cache; the
    /// scan self-heals every missing row so the list is always truthful). Newest
    /// first. Pending proposals are NEVER in search results or chat context — this
    /// list is their only read surface besides GetInboxAsync.
    /// </summary>
    public async Task<IReadOnlyList<WikiInboxProposal>> ListInboxAsync(CancellationToken ct = default)
    {
        var cached = (await _repository.GetAllInboxAsync(ct))
            .ToDictionary(r => r.Id, StringComparer.Ordinal);

        var dir = Path.Combine(_vault.RootPath, WikiVaultService.InboxDirectory);
        if (Directory.Exists(dir))
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*.md", SearchOption.AllDirectories)
                         .Take(WikiVaultService.MaxVaultScanFiles))
            {
                try
                {
                    var relative = ToVaultRelative(file);
                    var proposal = WikiInboxFile.Parse(await File.ReadAllTextAsync(file, ct),
                        Path.GetFileNameWithoutExtension(file));
                    if (!cached.ContainsKey(proposal.Id))
                    {
                        var row = await TryMirrorInboxAsync(proposal, relative, ct);
                        cached[proposal.Id] = row;
                    }
                }
                catch (IOException)
                {
                    continue; // an unreadable file — keep scanning
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "inbox file {File} not importable — skipped", file);
                }
            }
        }

        return cached.Values
            .Select(r => FromInboxRow(r))
            .OrderByDescending(p => p.CreatedAt)
            .ToList();
    }

    /// <summary>One inbox proposal by id — cache first, bounded vault scan fallback
    /// (self-healing). Null when it exists nowhere.</summary>
    public async Task<WikiInboxProposal?> GetInboxAsync(string id, CancellationToken ct = default)
    {
        var row = await _repository.GetInboxAsync(id, ct);
        if (row is not null)
            return FromInboxRow(row);

        var found = await _vault.FindInboxInVaultAsync(id, ct);
        return found?.Proposal;
    }

    /// <summary>
    /// APPROVE (edit &amp; approve optional): moves the proposal from <c>wiki/inbox/</c>
    /// to <c>wiki/</c> in ONE Git commit (<see cref="VaultStore.MoveRecordAsync"/>),
    /// preserving the proposal id and creation time as provenance, keeping source and
    /// source_context on the accepted entry, and dropping <c>status: pending</c>.
    /// With embeddings enabled the approved entry is embedded into the search index
    /// (§6.7 — the embedding failure never fails the approval). Emits
    /// <c>wiki-updated</c> (kind <c>inbox_approved</c>). Null when the proposal is
    /// unknown; <see cref="WikiConflictException"/> when the inbox file changed
    /// externally since it was read.
    /// </summary>
    public async Task<WikiEntry?> ApproveAsync(
        string id, WikiInboxApproveInput? overrides, CancellationToken ct = default)
    {
        if (overrides is not null)
        {
            if (overrides.Title is not null && string.IsNullOrWhiteSpace(overrides.Title))
                throw new ArgumentException("title must not be empty");
            CheckLength(overrides.Title, WikiLimits.MaxTitleLength, "title");
            CheckLength(overrides.Body, WikiLimits.MaxBodyLength, "body");
        }

        await _gate.WaitAsync(ct);
        try
        {
            // FULL data (body + tags): the cache mirror intentionally stores no inbox
            // body/tags (the list surface stays cheap) — approving from the lean
            // GetInboxAsync row would silently DROP the proposal's body and tags
            // (Phase-6 harness find: approved entries came out bodyless → FTS
            // snippet() NULL → search 500). GetInboxWithBodyAsync re-reads the
            // durable file whenever the cache row carries no body.
            var proposal = await GetInboxWithBodyAsync(id, ct);
            if (proposal is null)
                return null;

            var inboxPath = await _vault.FindInboxPathAsync(id, ct);
            if (inboxPath is null)
                return null; // self-heal found nothing — treat as gone

            var inboxHash = await _vault.CurrentHashAsync(inboxPath, ct);

            var title = (overrides?.Title ?? proposal.Title).Trim();
            if (string.IsNullOrWhiteSpace(title))
                throw new ArgumentException("wiki proposal has no usable title — supply one to approve");
            var tags = overrides?.Tags is null ? proposal.Tags : NormalizeTags(overrides.Tags);
            var body = overrides?.Body is null ? proposal.Body
                : string.IsNullOrWhiteSpace(overrides.Body) ? null : overrides.Body.Trim();

            var now = _clock();
            var entry = new WikiEntry(
                Id: proposal.Id, // stable across the move — the cache id never changes
                Title: title,
                Body: body,
                Tags: tags,
                Source: MapSource(proposal.Source),
                Context: false, // an approved entry starts OUT of chat context — explicit toggle
                CreatedAt: proposal.CreatedAt, // preserved provenance (§6.7)
                UpdatedAt: now,
                SourceContext: proposal.SourceContext);

            var result = await _vault.MoveFromInboxAsync(inboxPath, entry, $"wiki: approve {id}", inboxHash, ct);
            if (result.Status == Storage.Vault.VaultWriteStatus.Conflict)
            {
                _logger.LogWarning("wiki approve {Id} conflicted ({Status}) — inbox or target changed externally",
                    id, result.Status);
                throw new WikiConflictException(
                    $"wiki proposal '{id}' or its target path changed during approval — reload and retry");
            }
            if (result.Status != Storage.Vault.VaultWriteStatus.Written)
                return null; // identical content — nothing moved (already approved?)

            _logger.LogInformation("wiki proposal {Id} approved → {Path}", id, result.Path);
            Publish("inbox_approved", id, title);

            // Embedding leg: an approved entry ENTERS the search/embedding index (§6.7:
            // "adding it to the search/embedding index"). Failure never fails the approve.
            if (_embeddings is not null)
                await _embeddings.TryEmbedAsync(entry, ct);

            return entry with { Hash = result.CurrentHash };
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// DISCARD: deletes the inbox file (committed) and the cache row. Pending proposals
    /// never touched accepted state, so this is purely subtractive. Emits
    /// <c>wiki-updated</c> (kind <c>inbox_discarded</c>). False when unknown.
    /// </summary>
    public async Task<bool> DiscardAsync(string id, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var inboxPath = await _vault.FindInboxPathAsync(id, ct);
            if (inboxPath is null)
                return false;

            var deleted = await _vault.DeleteInboxFileAsync(inboxPath, id, ct);

            try
            {
                await _repository.DeleteInboxAsync(id, ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "inbox cache delete failed for {Id} — vault stays authoritative, the stale row drops on rebuild", id);
            }

            if (deleted)
            {
                _logger.LogInformation("wiki inbox proposal {Id} discarded", id);
                Publish("inbox_discarded", id);
            }
            else
            {
                // The file vanished between path resolution and delete — the endpoint
                // 404s; publishing an event for a discard that did NOT happen would
                // mislead listeners (review M4).
                _logger.LogInformation(
                    "wiki inbox proposal {Id} was already gone — nothing discarded, no event", id);
            }
            return deleted;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Writes a NEW inbox proposal (the template-3 draft flow's producer side) —
    /// durable file (one commit) + cache mirror + <c>wiki-updated</c> (kind
    /// <c>inbox_added</c>). Kept here so the event/vault discipline lives in one place.
    ///
    /// <para><b>FROZEN (Phase 10D-2a):</b> the template-3 flow is re-pointed at the
    /// request pipeline (<c>WikiDraftService</c> → <c>CreateWithProposalAsync</c>) —
    /// after the migration this writer is a safety net: a frozen call logs a warning
    /// and persists NOTHING. The returned proposal is NOT durable in that case (the
    /// caller must not treat it as persisted); no production caller remains after
    /// the re-point, the guard only catches a stale caller or a race during the
    /// startup migration window.</para>
    /// </summary>
    public async Task<WikiInboxProposal> AddInboxProposalAsync(
        WikiInboxProposal proposal, string relativePath, string content, CancellationToken ct = default)
    {
        if (await IsLegacyWritesFrozenAsync(ct))
        {
            _logger.LogWarning(
                "wiki inbox write BLOCKED — the legacy proposal store is FROZEN " +
                "({Marker} completed); proposal {Id} NOT persisted",
                LegacyProposalMigrationService.MarkerKey, proposal.Id);
            return proposal; // not persisted — the request pipeline is the only wiki producer now
        }

        WikiVaultService.EnsureInboxPath(relativePath);

        if (File.Exists(_vault.Resolve(relativePath)))
            throw new InvalidOperationException(
                $"wiki inbox path '{relativePath}' already exists — refusing to overwrite");

        await _vault.WriteInboxRecordAsync(relativePath, content, $"wiki: inbox proposal {proposal.Id}", ct);

        try
        {
            await _repository.UpsertInboxAsync(ToInboxRow(proposal, relativePath), ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "inbox cache mirror failed for {Id} — rebuild heals it", proposal.Id);
        }

        _logger.LogInformation("wiki inbox proposal {Id} added at {Path}", proposal.Id, relativePath);
        Publish("inbox_added", proposal.Id, proposal.Title);
        return proposal;
    }

    // -- search (accepted entries ONLY — §6.7/§16) ------------------------------------------

    /// <summary>
    /// FTS5 search over ACCEPTED entries (title/tags/body). <paramref name="q"/> is
    /// the RAW user query — sanitized here; a syntax error that somehow survives
    /// sanitization degrades to a safe LIKE match, NEVER a 500. Pending inbox
    /// proposals are structurally unreachable: wiki_inbox has no FTS leg.
    ///
    /// HYBRID LEG (§6.7, Unit 2): when embeddings are enabled AND vectors exist, the
    /// query is embedded (Kind.Query) and its cosine ranking is fused with the FTS
    /// ranking via RRF (<see cref="WikiHybridRanker"/>) — <c>searchMode</c> becomes
    /// "hybrid" when the vector leg contributed, else stays "fts". Query-embed failure,
    /// missing vectors or the LIKE-degrade path all stay honest "fts" results — never
    /// a 500. The vector leg is SKIPPED on the LIKE-degrade path (unranked LIKE hits
    /// carry no rank to fuse).
    /// </summary>
    public async Task<WikiSearchResult> SearchAsync(string? q, int limit, CancellationToken ct = default)
    {
        var query = Eva.Backend.Api.ApiEndpoints.SanitizeFtsQuery(q);
        if (query is null)
            return new WikiSearchResult([], "fts");

        return await SearchCoreAsync(query, Math.Clamp(limit, 1, 200), ct);
    }

    private async Task<WikiSearchResult> SearchCoreAsync(string sanitizedQuery, int limit, CancellationToken ct)
    {
        IReadOnlyList<WikiSearchHit> ftsHits;
        try
        {
            ftsHits = await _repository.SearchAsync(sanitizedQuery, limit, ct);
        }
        catch (SqliteException ex)
        {
            // FTS5 syntax errors must never surface (brief: degrade to LIKE) — the
            // sanitizer strips operators, but a pathological query can still slip one
            // past (e.g. a reserved phrase); this is the honest fallback.
            _logger.LogWarning(ex, "FTS5 MATCH failed for a sanitized query — degrading to LIKE");
            try
            {
                var raw = Eva.Backend.Api.ApiEndpoints.SanitizeFtsQuery(sanitizedQuery) ?? sanitizedQuery;
                var hits = await _repository.SearchLikeAsync(raw, limit, ct);
                return new WikiSearchResult(hits, "fts");
            }
            catch (Exception likeEx)
            {
                _logger.LogWarning(likeEx, "LIKE fallback also failed — returning no results");
                return new WikiSearchResult([], "fts");
            }
        }

        var vectorLeg = await TryVectorLegAsync(sanitizedQuery, limit, ct);
        if (vectorLeg is null)
            return new WikiSearchResult(ftsHits, "fts");

        return new WikiSearchResult(WikiHybridRanker.Merge(ftsHits, vectorLeg, limit), "hybrid");
    }

    /// <summary>
    /// The vector leg of hybrid search: embed the (sanitized) query as Kind.Query,
    /// load the stored vectors under the CURRENT provider identity, rank by cosine.
    /// Candidates with cosine ≤ 0 carry no positive evidence and are dropped (the leg
    /// never adds noise hits).
    /// Returns null — the honest "no contribution" signal (search stays "fts") — when
    /// embeddings are disabled, the query embed fails, no vectors exist, or no vector
    /// has positive evidence. Never throws.
    /// </summary>
    private async Task<IReadOnlyList<WikiHybridRanker.VectorCandidate>?> TryVectorLegAsync(
        string sanitizedQuery, int limit, CancellationToken ct)
    {
        if (_embeddings is null)
            return null;

        try
        {
            var queryVector = await _embeddings.TryEmbedQueryAsync(sanitizedQuery, ct);
            if (queryVector is null)
                return null;

            var identity = _embeddings.CurrentIdentity;
            var rows = await _repository.GetEmbeddingsAsync(identity.ModelId, identity.Dimensions, ct);
            if (rows.Count == 0)
                return null;

            var candidates = new List<WikiHybridRanker.VectorCandidate>(rows.Count);
            foreach (var row in rows)
            {
                float[] vector;
                try
                {
                    vector = EmbeddingVectors.FromBlob(row.Blob);
                }
                catch (InvalidDataException ex)
                {
                    _logger.LogWarning(ex, "corrupt embedding BLOB for wiki entry {Id} — skipped in the vector leg", row.Id);
                    continue;
                }

                if (vector.Length != identity.Dimensions)
                    continue; // defensive: never compare mismatched dimensions

                var cosine = EmbeddingVectors.Cosine(queryVector, vector);
                if (cosine <= 0)
                    continue; // no POSITIVE evidence — the vector leg never adds noise hits

                candidates.Add(new WikiHybridRanker.VectorCandidate(
                    new WikiSearchHit(row.Id, row.Title ?? string.Empty, SnippetFromBody(row.Body), cosine),
                    cosine));
            }

            // Within-leg ranking: cosine DESC, id ordinal as the deterministic tie-break.
            return candidates.Count == 0
                ? null
                : candidates
                    .OrderByDescending(c => c.Cosine)
                    .ThenBy(c => c.Hit.Id, StringComparer.Ordinal)
                    .Take(limit)
                    .ToList();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Query-embed failure / storage hiccup — graceful FTS-only, never a 500.
            _logger.LogWarning(ex, "wiki hybrid search: vector leg unavailable — returning FTS-only results");
            return null;
        }
    }

    /// <summary>Snippet for a vector-only hit: the leading body text (the FTS leg's
    /// snippet carries the match highlight; the vector leg has none — an honest prefix).</summary>
    private static string SnippetFromBody(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return string.Empty;
        var trimmed = body.Trim();
        const int max = 180;
        return trimmed.Length <= max
            ? trimmed
            : string.Concat(trimmed.AsSpan(0, max), "…");
    }

    // -- chat context producer ({wiki_context}, §5.5) -----------------------------------------

    /// <summary>
    /// Assembles the deterministic chat-context string from ACCEPTED entries toggled
    /// as context (the inbox is NEVER included). Order: updated_at desc; total budget
    /// <see cref="WikiOptions.MaxContextChars"/> (config <c>wiki:maxContextChars</c>,
    /// default 4000); entries are walked newest-first until the budget is exhausted —
    /// an entry whose body no longer fits the remaining budget is truncated (a "…"
    /// marks the cut), and an entry that cannot fit even its header + a minimal body
    /// (<see cref="MinContextEntryChars"/>) ends the walk. Returns null when nothing
    /// is toggled (the renderer then emits an empty string — §5.3 semantics).
    /// </summary>
    public async Task<string?> BuildContextAsync(CancellationToken ct = default)
    {
        var rows = await _repository.GetContextEntriesAsync(ct);
        if (rows.Count == 0)
            return null;

        var budget = _options.MaxContextChars;
        var blocks = new List<string>();
        var remaining = budget;

        foreach (var row in rows)
        {
            var title = row.Title ?? string.Empty;
            var tags = WikiVocabulary.ParseTags(row.Tags);
            var header = tags.Count == 0
                ? "## " + title
                : $"## {title} ({string.Join(", ", tags)})";

            var body = row.Body ?? string.Empty;

            // Header alone already over budget? Only worth it when almost nothing is
            // left — otherwise the walk ends here (newest entries win).
            if (header.Length + 1 >= remaining && remaining < MinContextEntryChars + header.Length)
                break;

            var bodyBudget = Math.Max(0, remaining - header.Length - 2); // "\n\n" separator allowance
            string renderedBody;
            if (body.Length <= bodyBudget)
            {
                renderedBody = body;
            }
            else
            {
                var cut = Math.Max(0, bodyBudget - 1);
                renderedBody = body.Length <= cut
                    ? body
                    : string.Concat(body.AsSpan(0, cut), "…");
            }

            var block = string.IsNullOrWhiteSpace(renderedBody) ? header : header + "\n\n" + renderedBody;
            blocks.Add(block);
            remaining -= block.Length + 2; // "\n\n" join separator
            if (remaining <= 0)
                break;
        }

        if (blocks.Count == 0)
            return null;

        var assembled = string.Join("\n\n", blocks);
        return assembled.Length > budget ? assembled[..budget] : assembled;
    }

    // -- mapping + helpers -------------------------------------------------------------------------

    private WikiEntry FromRow(WikiEntryRow row, string? hash) => new(
        row.Id,
        row.Title ?? string.Empty,
        row.Body,
        WikiVocabulary.ParseTags(row.Tags),
        ParseSourceSafe(row.Source),
        row.Context,
        ParseTimestamp(row.CreatedAt) ?? DateTimeOffset.MinValue,
        ParseTimestamp(row.UpdatedAt) ?? ParseTimestamp(row.CreatedAt) ?? DateTimeOffset.MinValue,
        row.SourceContext,
        hash);

    private static WikiInboxProposal FromInboxRow(WikiInboxRow row) => new(
        row.Id,
        row.Title ?? string.Empty,
        null, // body is NOT cached for inbox proposals — GetInboxAsync re-reads the file for full data
        WikiVocabulary.ParseTags(null),
        row.Source ?? "chat",
        row.SourceContext,
        row.Confidence,
        ParseTimestamp(row.CreatedAt) ?? DateTimeOffset.MinValue,
        ParseTimestamp(row.UpdatedAt) ?? ParseTimestamp(row.CreatedAt) ?? DateTimeOffset.MinValue,
        row.VaultPath);

    /// <summary>
    /// Full inbox proposal INCLUDING the body (reads the durable file when the cache
    /// row carries no body — the list surface omits bodies to stay cheap).
    /// </summary>
    public async Task<WikiInboxProposal?> GetInboxWithBodyAsync(string id, CancellationToken ct = default)
    {
        var proposal = await GetInboxAsync(id, ct);
        if (proposal?.Body is not null)
            return proposal;

        var path = proposal?.VaultPath ?? await _vault.FindInboxPathAsync(id, ct);
        if (path is null)
            return proposal;

        try
        {
            var content = await _vault.ReadRecordAsync(path, ct);
            if (content is null)
                return proposal;
            var parsed = WikiInboxFile.Parse(content, Path.GetFileNameWithoutExtension(path));
            if (proposal is null)
                return parsed with { VaultPath = path };
            return proposal with
            {
                Title = string.IsNullOrWhiteSpace(proposal.Title) ? parsed.Title : proposal.Title,
                Body = parsed.Body,
                Tags = parsed.Tags.Count > 0 ? parsed.Tags : proposal.Tags,
                SourceContext = proposal.SourceContext ?? parsed.SourceContext,
                Confidence = proposal.Confidence ?? parsed.Confidence,
                CreatedAt = proposal.CreatedAt == DateTimeOffset.MinValue ? parsed.CreatedAt : proposal.CreatedAt,
                UpdatedAt = proposal.UpdatedAt,
            };
        }
        catch (IOException)
        {
            return proposal;
        }
    }

    /// <summary>Maps a proposal source string onto the accepted-entry vocabulary.
    /// Unknown values (e.g. the Phase-5 default "todo" or a flow-specific marker)
    /// degrade to <see cref="WikiSource.Chat"/> for template-3-like origins and
    /// <see cref="WikiSource.Todo"/> for todo-origin markers — anything unrecognized
    /// is Chat (the conservative default: chat-origin drafts).</summary>
    private static WikiSource MapSource(string source)
    {
        var normalized = (source ?? string.Empty).Trim().ToLowerInvariant();
        return normalized switch
        {
            "manual" => WikiSource.Manual,
            "chat" => WikiSource.Chat,
            "todo" => WikiSource.Todo,
            "screenshot" => WikiSource.Screenshot,
            _ => WikiSource.Chat,
        };
    }

    private static WikiSource ParseSourceSafe(string? value)
    {
        try { return WikiVocabulary.ParseSource(value); }
        catch (ArgumentException) { return WikiSource.Manual; }
    }

    private static IReadOnlyList<string> NormalizeTags(IReadOnlyList<string>? tags)
    {
        if (tags is null)
            return [];

        var normalized = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in tags)
        {
            var tag = raw.Trim();
            if (tag.Length == 0 || tag.Length > WikiLimits.MaxTagLength)
                continue;
            if (seen.Add(tag))
                normalized.Add(tag);
            if (normalized.Count >= WikiLimits.MaxTags)
                break;
        }
        return normalized;
    }

    private static string? NormalizeOptional(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>Truncates the provenance note to <see cref="WikiLimits.MaxSourceContextLength"/>
    /// (Phase 10D-2a — the handler-carried source_context is capped, never rejected:
    /// provenance must not fail the entry creation).</summary>
    private static string? TruncateSourceContext(string? value)
    {
        var trimmed = NormalizeOptional(value);
        if (trimmed is null || trimmed.Length <= WikiLimits.MaxSourceContextLength)
            return trimmed;
        return string.Concat(trimmed.AsSpan(0, WikiLimits.MaxSourceContextLength), "…");
    }

    private static void CheckLength(string? value, int max, string field)
    {
        if (value is not null && value.Length > max)
            throw new ArgumentException($"{field} must be at most {max} characters");
    }

    private static DateTimeOffset? ParseTimestamp(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? null
            : DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind, out var parsed)
                ? parsed
                : null;

    private async Task<WikiInboxRow> TryMirrorInboxAsync(WikiInboxProposal proposal, string relativePath, CancellationToken ct)
    {
        var row = ToInboxRow(proposal, relativePath);
        try
        {
            await _repository.UpsertInboxAsync(row, ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "inbox self-heal mirror failed for {Id}", proposal.Id);
        }
        return row;
    }

    private static WikiInboxRow ToInboxRow(WikiInboxProposal proposal, string relativePath) => new(
        proposal.Id,
        proposal.Title,
        relativePath,
        proposal.Source,
        proposal.SourceContext,
        proposal.Confidence,
        proposal.CreatedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
        proposal.UpdatedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture));

    private string ToVaultRelative(string fullPath) =>
        Path.GetRelativePath(_vault.RootPath, fullPath).Replace(Path.DirectorySeparatorChar, '/');

    private async Task<string?> HashOfAsync(string vaultPath, CancellationToken ct)
    {
        try
        {
            return await _vault.CurrentHashAsync(vaultPath, ct);
        }
        catch (Storage.Vault.VaultException)
        {
            return null;
        }
    }

    private void Publish(string kind, string id, string? title = null) =>
        _events.Publish(new ServerEvent(
            "wiki-updated", new WikiUpdatedPayload(kind, id, title), DateTimeOffset.UtcNow));
}
