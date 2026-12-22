using System.Text.Json;
using System.Text.Json.Serialization;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Embeddings;
using Eva.Backend.Services.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Wiki;

/// <summary>
/// The wiki embedding lifecycle (§6.7 contract, Phase 6 Unit 2):
///
/// <list type="bullet">
///   <item><b>Write path</b> — after every accepted-entry mutation (manual create, edit,
///     inbox approve) the entry's deterministic document string (§6.7 text prep) is
///     embedded as a PASSAGE and stored (BLOB + model + dims + content hash) in
///     <c>wiki_entries</c>. <b>Embedding failure NEVER fails the user mutation</b>: the
///     error is logged, the row's embedding columns are reset to 'none'/0 (so the row
///     never claims a vector it does not have) and the rebuild pass retries. The embed
///     call is bounded (<c>writeTimeoutSeconds</c>, the Phase-5 bounded-inline pattern).</item>
///   <item><b>Idempotence</b> — the stored <c>embedding_hash</c> (SHA-256 of the
///     document string) + <c>embedding_model</c> decide the skip: unchanged document AND
///     unchanged provider identity ⇒ no re-embed (a context-toggle-only edit, a re-mirror
///     of the same content). A provider/model change forces a re-embed even when the
///     content is identical (§6.7 never mixes).</item>
///   <item><b>Index identity (§6.7)</b> — the active provider identity (ModelId,
///     Revision, GgufSha256, Dimensions) is stored in the <c>settings</c> table under
///     <see cref="IdentitySettingsKey"/> (JSON). When it is missing or differs from the
///     current provider identity, ALL stored vectors are cleared (full rebuild via the
///     background pass) — old and new vectors never mix.</item>
/// </list>
///
/// Constructed ONLY when <c>wiki:embeddings:enabled</c> is true (see
/// <see cref="EmbeddingProviderFactory"/>) — when disabled nothing here exists and
/// search stays <c>searchMode:"fts"</c>.
/// </summary>
public sealed class WikiEmbeddingService
{
    /// <summary>The <c>settings</c>-table key holding the active index identity JSON.</summary>
    public const string IdentitySettingsKey = "wiki_embeddings_identity";

    private static readonly JsonSerializerOptions IdentityJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly WikiRepository _repository;
    private readonly SettingsRepository _settings;
    private readonly IEmbeddingProvider _provider;
    private readonly EmbeddingOptions _options;
    private readonly ILogger<WikiEmbeddingService> _logger;

    public WikiEmbeddingService(
        WikiRepository repository,
        SettingsRepository settings,
        IEmbeddingProvider provider,
        EmbeddingOptions options,
        ILogger<WikiEmbeddingService>? logger = null)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? NullLogger<WikiEmbeddingService>.Instance;
    }

    /// <summary>The selected provider (hybrid search embeds queries through it).</summary>
    public IEmbeddingProvider Provider => _provider;

    /// <summary>The current provider identity (§6.7 index identity).</summary>
    public EmbeddingProviderInfo CurrentIdentity => _provider.Info;

    // -- write path -----------------------------------------------------------------------------

    /// <summary>
    /// Embeds one accepted entry (PASSAGE kind) and stores the vector — the mutation
    /// path's embed leg. Returns true when a NEW vector was stored, false when the embed
    /// was skipped (content + identity unchanged) or failed (logged; the row's embedding
    /// columns were reset so the rebuild pass retries). NEVER throws — an embedding
    /// failure must never fail the user mutation (§6.7 honest degradation).
    /// </summary>
    public async Task<bool> TryEmbedAsync(WikiEntry entry, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return await EmbedCoreAsync(entry.Id, entry.Title, entry.Tags, entry.Body, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Row-shaped variant for the rebuild pass (tags arrive as the frontmatter string —
    /// parsed with the same <see cref="WikiVocabulary.ParseTags"/> the write path's
    /// serialization uses, so both paths derive the SAME document string for the same
    /// entry). Same semantics as <see cref="TryEmbedAsync"/>.
    /// </summary>
    public async Task<bool> TryEmbedEntryAsync(
        string id, string? title, string? tagsRaw, string? body, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        return await EmbedCoreAsync(
                id, title ?? string.Empty, WikiVocabulary.ParseTags(tagsRaw), body, ct)
            .ConfigureAwait(false);
    }

    private async Task<bool> EmbedCoreAsync(
        string id, string title, IReadOnlyList<string> tags, string? body, CancellationToken ct)
    {
        try
        {
            // Identity gate FIRST (§6.7): the vector we are about to store must belong
            // to the recorded identity — a provider switch between mutations invalidates
            // every older vector before any new one lands.
            await EnsureCurrentIdentityAsync(ct).ConfigureAwait(false);

            var document = EmbeddingDocument.Build(
                title, tags, body, _options.MaxDocumentChars);
            var hash = EmbeddingDocument.Hash(document);
            var info = _provider.Info;

            // Idempotence: unchanged document + unchanged identity ⇒ nothing to do.
            var meta = await _repository.GetEmbeddingMetaAsync(id, ct).ConfigureAwait(false);
            if (meta is not null &&
                meta.Model == info.ModelId &&
                meta.Dimensions == info.Dimensions &&
                string.Equals(meta.Hash, hash, StringComparison.Ordinal))
            {
                return false;
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(_options.WriteTimeoutSeconds));

            EmbeddingResult result;
            try
            {
                result = await _provider
                    .EmbedAsync(new EmbeddingRequest(document, EmbeddingKind.Passage), cts.Token)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex,
                    "embedding failed for wiki entry {Id} — mutation stays green, the rebuild pass retries", id);
                await ResetEmbeddingAsync(id, ct).ConfigureAwait(false);
                return false;
            }
            catch (OperationCanceledException)
            {
                _logger.LogWarning(
                    "embedding timed out/cancelled after {Seconds}s for wiki entry {Id} — mutation stays green, the rebuild pass retries",
                    _options.WriteTimeoutSeconds, id);
                await ResetEmbeddingAsync(id, ct).ConfigureAwait(false);
                return false;
            }

            // Defensive: the provider contract guarantees the dimension, but the stored
            // vector must match what the identity claims (§6.7).
            if (result.Vector.Length != info.Dimensions)
            {
                _logger.LogWarning(
                    "embedding for wiki entry {Id} returned {Dimensions} dims (identity claims {Expected}) — skipped",
                    id, result.Vector.Length, info.Dimensions);
                await ResetEmbeddingAsync(id, ct).ConfigureAwait(false);
                return false;
            }

            await _repository.SetEmbeddingAsync(
                    id, EmbeddingVectors.ToBlob(result.Vector), info.ModelId, info.Dimensions, hash, ct)
                .ConfigureAwait(false);

            _logger.LogInformation(
                "wiki entry {Id} embedded ({ModelId}, {Dimensions}D, hash {Hash})",
                id, info.ModelId, info.Dimensions, hash[..12]);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Storage-side failure (DB locked, corrupt BLOB read, …) — the mutation is
            // already durable; the vector is best-effort.
            _logger.LogWarning(ex, "embedding bookkeeping failed for wiki entry {Id} — rebuild pass retries", id);
            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>Best-effort reset of one row's embedding columns (embed-failure path).</summary>
    private async Task ResetEmbeddingAsync(string id, CancellationToken ct)
    {
        try
        {
            await _repository.ClearEmbeddingAsync(id, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "embedding reset failed for wiki entry {Id}", id);
        }
    }

    // -- search leg (§6.7 hybrid query side) ------------------------------------------------------

    /// <summary>
    /// Embeds a search query (Kind.Query — the <c>query: </c> prefix lives in the
    /// provider) for the hybrid-search leg. Bounded like the write path; returns the
    /// vector, or NULL on any failure (timeout, provider error, dimension mismatch) —
    /// the caller then degrades to FTS-only, never a 500. Never throws (except caller
    /// cancellation).
    /// </summary>
    public async Task<float[]?> TryEmbedQueryAsync(string query, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(_options.WriteTimeoutSeconds));

            var result = await _provider
                .EmbedAsync(new EmbeddingRequest(query, EmbeddingKind.Query), cts.Token)
                .ConfigureAwait(false);

            if (result.Vector.Length != _provider.Info.Dimensions)
            {
                _logger.LogWarning(
                    "query embedding returned {Dimensions} dims (identity claims {Expected}) — hybrid leg skipped",
                    result.Vector.Length, _provider.Info.Dimensions);
                return null;
            }
            return result.Vector;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // the REQUEST is cancelled — propagate (the endpoint maps it to a cancel)
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "query embedding failed — hybrid leg skipped, FTS-only results");
            return null;
        }
    }

    // -- index identity (§6.7) -------------------------------------------------------------------------

    /// <summary>The stored index identity (null when none is recorded or the value is
    /// corrupt — corrupt counts as "unknown", which invalidates).</summary>
    public async Task<EmbeddingProviderInfo?> GetStoredIdentityAsync(CancellationToken ct = default)
    {
        var raw = await _settings.GetAsync(IdentitySettingsKey, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        try
        {
            var identity = JsonSerializer.Deserialize<EmbeddingProviderInfo>(raw, IdentityJsonOptions);
            return identity is null ||
                   string.IsNullOrWhiteSpace(identity.ModelId) ||
                   identity.Dimensions <= 0
                ? null
                : identity;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Startup/rebuild gate for the embedding legs: compares the stored index identity
    /// with the current provider identity (§6.7 — model ID, exact revision, GGUF
    /// SHA-256, dimensions). Equal → nothing to do. Missing/corrupt/DIFFERENT → ALL
    /// stored vectors are cleared (full re-embed via the background pass; old and new
    /// vectors never mix) and the new identity is recorded.
    /// </summary>
    /// <returns>True when stored vectors were invalidated (identity mismatch).</returns>
    public async Task<bool> EnsureCurrentIdentityAsync(CancellationToken ct = default)
    {
        var current = _provider.Info;
        var stored = await GetStoredIdentityAsync(ct).ConfigureAwait(false);

        if (stored is not null && stored.Equals(current))
            return false; // same identity — vectors stay valid

        var cleared = await _repository.ClearAllEmbeddingsAsync(ct).ConfigureAwait(false);
        await _settings.UpsertAsync(
                IdentitySettingsKey,
                JsonSerializer.Serialize(current, IdentityJsonOptions),
                ct)
            .ConfigureAwait(false);

        if (stored is null)
            _logger.LogInformation(
                "wiki embedding identity recorded: {ModelId}@{Revision} ({Dimensions}D, sha {Sha})",
                current.ModelId, current.Revision, current.Dimensions,
                current.GgufSha256.Length > 12 ? current.GgufSha256[..12] : current.GgufSha256);
        else
            _logger.LogInformation(
                "wiki embedding identity changed ({Old} → {New}) — {Cleared} stored vector(s) invalidated, full re-embed required (§6.7)",
                Describe(stored), Describe(current), cleared);

        return cleared > 0 || stored is not null;
    }

    private static string Describe(EmbeddingProviderInfo identity) =>
        $"{identity.ModelId}@{identity.Revision} ({identity.Dimensions}D)";
}
