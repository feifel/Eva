using System.Threading.Channels;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.State;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Worklog;

/// <summary>
/// The §6.1 interaction logger (Wave 3a, CR 2026-12-25): files `interaction` entries
/// for every logged user action with Eva (chat sends, request transitions, todo/wiki
/// edits, captures, settings changes, …). Binding contract — NEVER throws, NEVER
/// blocks the caller:
///
/// <list type="bullet">
///   <item><see cref="LogAsync"/> touches the interaction clock and enqueues to a
///     BOUNDED channel (TryWrite — a full queue drops with a warning, never blocks);
///     it returns a completed task without doing any I/O.</item>
///   <item>A background drain (the hosted-service loop) does the real work per item:
///     reads the current foreground context, resolves the project via the stage-0 rule
///     engine WHEN UNAMBIGUOUS (§6.1), appends the entry vault-first
///     (commit:false — §6.7 batched commits; the daily rollover / sync endpoint /
///     shutdown flush commit the tree) and publishes <c>worklog-updated</c>.</item>
///   <item>Every failure collapses to a log line — an interaction log must never be
///     able to break the action that triggered it.</item>
/// </list>
///
/// Entry shape: <c>kind = interaction</c> (the parameter keeps the door open for other
/// point-in-time kinds — unknown values fall back to "interaction" with a warning),
/// <c>task = description</c> (one line, capped), <c>source = kind</c>, plus the
/// window/process context and the rule-engine project when unambiguous.
/// </summary>
public sealed class WorklogInteractionLogger : BackgroundService
{
    /// <summary>Queue capacity — 128 queued interactions is far beyond any realistic
    /// burst; overflow drops (logged) instead of blocking the user action.</summary>
    public const int QueueCapacity = 128;

    /// <summary>Descriptions are capped (the entry's Task field stays JSONL-compact
    /// and the WorkLog tab stays readable); longer text is cut with an ellipsis.</summary>
    public const int MaxDescriptionLength = 1024;

    /// <summary>Bounded vault flush on shutdown (§6.7 shutdown boundary).</summary>
    private static readonly TimeSpan ShutdownFlushBudget = TimeSpan.FromSeconds(2);

    private readonly WorklogVaultService _vault;
    private readonly EvaEventHub _events;
    private readonly IForegroundWindowProvider _foreground;
    private readonly WorklogRuleEngine _rules;
    private readonly AppInteractionClock _interactionClock;
    private readonly Func<DateTimeOffset> _clock;
    private readonly ILogger<WorklogInteractionLogger> _logger;

    /// <summary>The queue tuple carries the ACTION timestamp (<c>At</c>): the entry's
    /// StartedAt is the moment of the action (caller side), NOT the moment the drain
    /// happens — under a queue backlog the timestamps must not drift (review m2).</summary>
    private readonly Channel<(string Kind, string Description, DateTimeOffset At)> _queue =
        Channel.CreateBounded<(string Kind, string Description, DateTimeOffset At)>(new BoundedChannelOptions(QueueCapacity)
        {
            FullMode = BoundedChannelFullMode.DropWrite, // never block the caller
            SingleReader = true,
            SingleWriter = false,
        });

    private volatile bool _processing;

    public WorklogInteractionLogger(
        WorklogVaultService vault,
        EvaEventHub events,
        IForegroundWindowProvider foreground,
        WorklogOptions options,
        AppInteractionClock interactionClock,
        Func<DateTimeOffset>? clock = null,
        ILogger<WorklogInteractionLogger>? logger = null)
    {
        _vault = vault;
        _events = events;
        _foreground = foreground;
        _rules = new WorklogRuleEngine(options);
        _interactionClock = interactionClock;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _logger = logger ?? NullLogger<WorklogInteractionLogger>.Instance;
    }

    /// <summary>Queued-but-unprocessed items (tests/diagnostics).</summary>
    public int PendingCount => _queue.Reader.Count;

    /// <summary>
    /// Files an interaction entry — fire-and-forget: touches the clock, enqueues and
    /// returns. NEVER throws, NEVER blocks (bounded queue, drop-on-full).
    /// </summary>
    /// <param name="kind">The §6.1 entry kind (hooks pass
    /// <see cref="WorklogEntryRecord.KindInteraction"/>; unknown values fall back to
    /// it with a warning).</param>
    /// <param name="description">The short human description (one line, capped).</param>
    public Task LogAsync(string kind, string description, CancellationToken ct = default)
    {
        try
        {
            _interactionClock.Touch();

            var normalized = WorklogEntryRecord.AllKinds.Contains(kind, StringComparer.Ordinal)
                ? kind
                : WorklogEntryRecord.KindInteraction;
            if (!string.Equals(normalized, kind, StringComparison.Ordinal))
                _logger.LogWarning(
                    "interaction logger received unknown kind '{Kind}' — filing as '{Fallback}'",
                    kind, WorklogEntryRecord.KindInteraction);

            // The action timestamp is captured HERE (caller side — the same moment the
            // clock is touched); the drain never re-stamps StartedAt (review m2).
            var at = _clock();
            if (!_queue.Writer.TryWrite((normalized, description ?? string.Empty, at)))
                _logger.LogWarning(
                    "interaction log queue full ({Capacity}) — dropped: {Kind} {Description}",
                    QueueCapacity, normalized, Truncate(description));
        }
        catch (Exception ex)
        {
            // The contract is absolute: a logging failure must never reach the caller.
            _logger.LogWarning(ex, "interaction log enqueue failed — entry dropped");
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Test seam: waits (bounded) until the queue is drained and no entry is in
    /// flight. True when idle was reached within <paramref name="timeout"/>.
    /// </summary>
    public async Task<bool> WaitForIdleAsync(TimeSpan timeout)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        while (started.Elapsed < timeout && (_queue.Reader.Count > 0 || _processing))
            await Task.Delay(20);
        return _queue.Reader.Count == 0 && !_processing;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // The drain loop reads WITHOUT the stopping token: at shutdown StopAsync
        // completes the WRITER, this loop finishes the already-queued items and only
        // then ends — a queued interaction is never silently abandoned. The host's
        // shutdown timeout bounds the whole thing.
        try
        {
            await foreach (var (kind, description, at) in _queue.Reader.ReadAllAsync(CancellationToken.None))
            {
                _processing = true;
                try
                {
                    await ProcessAsync(kind, description, at, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex,
                        "interaction entry failed ({Kind}: {Description}) — dropped, the caller is unaffected",
                        kind, Truncate(description));
                }
                finally
                {
                    _processing = false;
                }
            }
        }
        catch (Exception ex)
        {
            // ReadAllAsync only faults if the channel writer faulted — log and end.
            _logger.LogWarning(ex, "interaction logger drain loop stopped unexpectedly");
        }
    }

    /// <summary>
    /// Graceful shutdown: complete the channel so the drain finishes the QUEUED items
    /// (bounded by the host's shutdown timeout via base.StopAsync), then flush the
    /// vault (§6.7 shutdown boundary — the same commit the daily rollover/sync endpoint
    /// performs; idempotent when the tree is already clean). Bounded so a slow vault
    /// can never stall the host drain.
    /// </summary>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _queue.Writer.TryComplete();
        await base.StopAsync(cancellationToken);

        using var flushCts = new CancellationTokenSource(ShutdownFlushBudget);
        try
        {
            await _vault.SyncAsync(flushCts.Token);
        }
        catch (OperationCanceledException)
        {
            // bounded budget exhausted — the entries stay uncommitted (survive on disk)
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "interaction logger shutdown flush failed — pending entries survive uncommitted in the vault");
        }
    }

    // -- helpers ---------------------------------------------------------------------------

    private async Task ProcessAsync(string kind, string description, DateTimeOffset at, CancellationToken ct)
    {
        // Foreground context + rule-engine project WHEN UNAMBIGUOUS (§6.1) — read at
        // DRAIN time (the honest best-effort: the window at write time, not at action
        // time). The entry's StartedAt is the ACTION timestamp carried in the tuple
        // (review m2), so a backlog never drifts the time attribution.
        string? title = null;
        string? process = null;
        string? project = null;
        try
        {
            var window = _foreground.Read();
            title = window?.Title;
            process = window?.ProcessName;
            if (title is not null)
                project = _rules.Match(title, process)?.Project;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "foreground context unavailable while filing an interaction entry");
        }

        var entry = new WorklogEntryRecord
        {
            Id = Guid.NewGuid().ToString("N"),
            StartedAt = at,
            Kind = kind,
            Source = kind,
            Task = Truncate(description),
            Project = project,
            WindowTitle = title,
            ProcessName = process,
        };

        await _vault.AppendEntryAsync(entry, ct: ct);
        _events.Publish(new ServerEvent(
            "worklog-updated",
            new WorklogSessionService.WorklogUpdatedPayload("created", entry.Id),
            DateTimeOffset.UtcNow));
        _logger.LogDebug("interaction entry {Id} filed ({Kind}: {Description})",
            entry.Id, kind, Truncate(description));
    }

    /// <summary>One line, capped — descriptions never carry newlines into the JSONL
    /// Task field or the export cells.</summary>
    public static string Truncate(string? description)
    {
        if (string.IsNullOrEmpty(description))
            return string.Empty;
        var oneLine = description.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ').Trim();
        return oneLine.Length <= MaxDescriptionLength
            ? oneLine
            : oneLine[..(MaxDescriptionLength - 1)] + "…";
    }
}
