using Eva.Backend.Services.Embeddings;
using Eva.Backend.Services.Storage;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Wiki;

/// <summary>
/// The rebuild pass (§6.8 scheduler pattern: BackgroundService + PeriodicTimer,
/// host-kill-safe): after a cache wipe/rebuild — or after an identity invalidation, or
/// after a write-path embed failure — accepted entries sit in <c>wiki_entries</c> with
/// their embedding columns at the no-vector defaults. This pass re-embeds them in
/// BOUNDED batches (newest-updated first, <c>maxEntriesPerTick</c> per tick, deterministic
/// id tie-break) so a big corpus converges over consecutive ticks without ever blocking
/// startup or a search request. Search stays functional throughout (FTS-only until the
/// vectors land — hybrid search simply has nothing to add yet).
///
/// Inert when <c>wiki:embeddings:enabled</c> is false (§13 — the service stops
/// immediately; nothing spawns). One pass at a time (PeriodicTimer semantics — a slow
/// pass delays the next tick, it never overlaps).
/// </summary>
public sealed class WikiEmbeddingRebuildService : BackgroundService
{
    private readonly WikiEmbeddingService _embeddings;
    private readonly WikiRepository _repository;
    private readonly EmbeddingOptions _options;
    private readonly ILogger<WikiEmbeddingRebuildService> _logger;

    public WikiEmbeddingRebuildService(
        WikiEmbeddingService embeddings,
        WikiRepository repository,
        EmbeddingOptions options,
        ILogger<WikiEmbeddingRebuildService>? logger = null)
    {
        _embeddings = embeddings ?? throw new ArgumentNullException(nameof(embeddings));
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? NullLogger<WikiEmbeddingRebuildService>.Instance;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
        {
            _logger.LogInformation("Wiki embedding rebuild pass: disabled — idle (§13)");
            return;
        }

        // Never compete with startup reconciliation/rebuild for the write lock.
        if (_options.StartDelaySeconds > 0)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(_options.StartDelaySeconds), stoppingToken); }
            catch (OperationCanceledException) { return; }
        }

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(1, _options.TickSeconds)));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunPassAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return; // host shutting down
            }
            catch (Exception ex)
            {
                // A failed pass must never kill the loop — the next tick retries.
                _logger.LogWarning(ex, "wiki embedding rebuild pass failed — retrying on the next tick");
            }

            try { await timer.WaitForNextTickAsync(stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>One pass: identity gate → bounded batch of missing vectors. Exposed
    /// (internal) so tests can drive a single pass deterministically.</summary>
    public async Task<int> RunPassAsync(CancellationToken ct = default)
    {
        var invalidated = await _embeddings.EnsureCurrentIdentityAsync(ct);

        var rows = await _repository.GetUnembeddedAsync(_options.MaxEntriesPerTick, ct);
        if (rows.Count == 0)
        {
            if (invalidated)
                _logger.LogInformation("wiki embedding rebuild: identity gate cleared stale vectors — no unembedded rows left");
            return 0;
        }

        var embedded = 0;
        var failed = 0;
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var ok = await _embeddings.TryEmbedEntryAsync(
                    row.Id, row.Title, row.Tags, row.Body, ct);
                if (ok) embedded++; else failed++;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                failed++;
                _logger.LogWarning(ex, "wiki embedding rebuild: entry {Id} failed — skipped", row.Id);
            }
        }

        _logger.LogInformation(
            "wiki embedding rebuild pass: {Embedded}/{Total} embedded ({Failed} failed, identity gate {Gate})",
            embedded, rows.Count, failed, invalidated ? "invalidated" : "stable");
        return embedded;
    }
}
