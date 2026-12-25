using System.Globalization;
using Eva.Backend.Api;
using Eva.Backend.Services.State;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Storage.Vault;
using Eva.Backend.Services.Vision;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Worklog;

/// <summary>One pipeline observation: window context + classification (stage 0 or 1).</summary>
/// <param name="WindowTitle">Foreground window title (null on degraded sessions).</param>
/// <param name="ProcessName">Foreground process name (null on degraded sessions).</param>
/// <param name="Source">stage0 (rule engine) or stage1 (VLM), §6.7.</param>
/// <param name="Project">Classification project (nullable).</param>
/// <param name="Task">Classification task (nullable).</param>
/// <param name="Activity">Classification activity (nullable).</param>
/// <param name="Confidence">1.0 for unambiguous rule matches; the model value for stage 1.</param>
public sealed record WorklogObservation(
    string? WindowTitle,
    string? ProcessName,
    string Source,
    string? Project,
    string? Task,
    string? Activity,
    double? Confidence);

/// <summary>
/// Runtime worklog session state (§6.1): the currently-open worklog entry.
///
/// Wave 2b (CR 2026-12-25): the §5.4 recording toggle is RETIRED — the toggle-driven
/// segment transitions (<c>OnRecordingToggledAsync</c>, break/work segments, the
/// <c>recording-state</c> SSE event) are GONE. The pipeline is interim always-on:
/// ticks write/extend/close ENTRIES only; no segments are written anymore (the
/// segments endpoint keeps serving historical rows). Wave 3 introduces the real
/// segment model — interaction/inactivity/idle-capture kinds derived from the
/// activity stream, not a user toggle.
///
/// Dedupe (§6.1): an observation whose window context (title+process) equals the open
/// entry's context does NOT create a new entry — it extends the open entry's span
/// (ended_at = tick time). A changed context closes the open entry and opens a new one.
/// The entry's opening classification stays authoritative for its whole span (an
/// extension never re-classifies), keeping spans stable for review.
///
/// All state transitions are serialized (one semaphore) because ticks (background)
/// and user edits (PATCH) race by design — the edit path runs its whole
/// read-validate-write cycle under the SAME gate, so a tick can never interleave a
/// stale vault write between an edit's read and write. SSE: every entry
/// create/extend/close/edit publishes on the hub (<c>worklog-updated</c>).
/// </summary>
public sealed class WorklogSessionService
{
    private readonly WorklogVaultService _vault;
    private readonly EvaEventHub _events;
    private readonly WorklogRepository _repository;
    private readonly Func<DateTimeOffset> _clock;
    private readonly ILogger<WorklogSessionService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>§6.1 Wave 3a: manual entry adds are app interactions — they reset the
    /// idle-capture interaction clock (optional test seam; production DI supplies it).</summary>
    private readonly AppInteractionClock? _interactionClock;

    private WorklogEntryRecord? _openEntry;

    public WorklogSessionService(
        WorklogVaultService vault,
        EvaEventHub events,
        WorklogRepository repository,
        Func<DateTimeOffset>? clock = null,
        ILogger<WorklogSessionService>? logger = null,
        AppInteractionClock? interactionClock = null)
    {
        _vault = vault;
        _events = events;
        _repository = repository;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _logger = logger ?? NullLogger<WorklogSessionService>.Instance;
        _interactionClock = interactionClock;
    }

    /// <summary>The currently-open entry (null when none is open). Tests/single-threaded reads.</summary>
    public WorklogEntryRecord? OpenEntry => _openEntry;

    // -- pipeline observations ---------------------------------------------------------

    /// <summary>
    /// Feeds one tick observation into the session: extend the open entry on an
    /// unchanged context, otherwise close it and open a new one. Persists vault-first,
    /// mirrors the cache, publishes <c>worklog-updated</c>.
    /// </summary>
    public async Task ObserveAsync(WorklogObservation observation, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var now = _clock();

            if (_openEntry is not null && SameContext(_openEntry, observation))
            {
                // Dedupe (§6.1): same window context → no new entry, extend the span.
                _openEntry.EndedAt = now;
                await _vault.UpdateEntryAsync(_openEntry, ct);
                PublishWorklog("extended", _openEntry.Id);
                return;
            }

            if (_openEntry is not null)
            {
                // Context changed → close the open entry, then open a new one. The
                // durable write goes FIRST; the in-memory state only follows a
                // successful vault write — if it throws, the entry stays open and
                // the next tick converges (review m6).
                var closed = _openEntry with { EndedAt = now };
                await _vault.UpdateEntryAsync(closed, ct);
                _openEntry = null;
                PublishWorklog("closed", closed.Id);
            }

            var entry = new WorklogEntryRecord
            {
                Id = Guid.NewGuid().ToString("N"),
                StartedAt = now,
                Project = observation.Project,
                Task = observation.Task,
                Activity = observation.Activity,
                Source = observation.Source,
                WindowTitle = observation.WindowTitle,
                ProcessName = observation.ProcessName,
                Confidence = observation.Confidence,
            };
            await _vault.AppendEntryAsync(entry, ct: ct);
            _openEntry = entry; // in-memory state follows the durable write (m6)
            PublishWorklog("created", entry.Id);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// User review/edit (PATCH, §6.7 user-owned partition) — the WHOLE edit runs under
    /// the same gate as ticks (review M1): cache-read → validate → vault-write
    /// → keep the open entry in sync → publish <c>worklog-updated</c>("edited"). The
    /// serialization is what makes the edit race-free: a concurrent tick can never
    /// interleave a stale vault write between the read and the write, and the
    /// in-memory open entry always converges on the edited state, so a later span
    /// extension/close never reverts user-owned fields.
    ///
    /// On a cache miss the vault is consulted via a bounded scan and the cache row
    /// self-heals (review m9) — a tolerated mirror failure must not 404 a real entry.
    /// </summary>
    /// <returns>The updated row, or null when the entry exists neither in cache nor vault.</returns>
    public async Task<WorklogEntryRow?> EditEntryAsync(
        string id, WorklogEntryPatchDto patch, CancellationToken ct = default)
    {
        ValidatePatch(patch);

        await _gate.WaitAsync(ct);
        try
        {
            var record = await FindForEditAsync(id, ct);
            if (record is null)
                return null;

            var activity = record.Activity;
            if (patch.Activity is not null)
            {
                activity = patch.Activity.Trim().ToLowerInvariant();
                if (!VisionPrompts.Activities.Contains(activity, StringComparer.Ordinal))
                    throw new ArgumentException(
                        $"activity must be one of: {string.Join(", ", VisionPrompts.Activities)}");
            }

            // §6.1 Jira ticket (Wave 3a): trimmed Jira-key shape, ≤ 32 chars —
            // garbage throws (the endpoint surfaces 400); empty/whitespace clears.
            var jiraTicket = WorklogTicketValidation.Normalize(patch.JiraTicket);

            var updated = record with
            {
                Project = patch.Project ?? record.Project,
                Task = patch.Task ?? record.Task,
                Activity = activity,
                Notes = patch.Notes ?? record.Notes,
                JiraTicket = patch.JiraTicket is null ? record.JiraTicket : jiraTicket,
            };

            // Vault first, cache mirror after (§6.7) — UpdateEntryAsync mirrors internally.
            await _vault.UpdateEntryAsync(updated, ct);

            if (_openEntry is not null && string.Equals(_openEntry.Id, id, StringComparison.Ordinal))
                _openEntry = updated; // keep the in-memory open entry in sync with the edit

            PublishWorklog("edited", id);
            _logger.LogInformation("worklog entry {Id} edited by user", id);
            return updated.ToRow();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Manual entry creation (§6.1 "Add to worklog", Wave 3a): a user-written entry of
    /// kind <c>manual</c>. Runs under the SAME gate as ticks/edits (one serialized
    /// writer per daily file), validates text (required, capped) + jiraTicket (Jira-key
    /// shape), writes vault-first, mirrors the cache and publishes
    /// <c>worklog-updated</c>("created"). The project is deliberately NOT inferred from
    /// the foreground window — the user writes about their work, not about the window
    /// in front of them (the widget fires this while the user is in Eva itself).
    /// </summary>
    public async Task<WorklogEntryRow> AddManualEntryAsync(
        WorklogEntryCreateDto dto, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(dto.Text))
            throw new ArgumentException("text is required");
        if (dto.Text.Length > WorklogEntryPatchDto.MaxFieldLength)
            throw new ArgumentException(
                $"text must be at most {WorklogEntryPatchDto.MaxFieldLength} characters");
        var jiraTicket = WorklogTicketValidation.Normalize(dto.JiraTicket);

        var entry = new WorklogEntryRecord
        {
            Id = Guid.NewGuid().ToString("N"),
            StartedAt = _clock(),
            Task = dto.Text.Trim(),
            Source = WorklogEntryRecord.KindManual,
            Kind = WorklogEntryRecord.KindManual,
            JiraTicket = jiraTicket,
        };

        await _gate.WaitAsync(ct);
        try
        {
            await _vault.AppendEntryAsync(entry, ct: ct);

            // §6.1 Wave 3a (lead decision): a manual add is an app interaction — it
            // resets the idle-capture clock (the entry itself is the record; logging a
            // SEPARATE interaction entry would double-count the same action).
            _interactionClock?.Touch();

            PublishWorklog("created", entry.Id);
            _logger.LogInformation("manual worklog entry {Id} added by user", entry.Id);
            return entry.ToRow();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Cache read with vault fallback (review m9): the cache row is the fast path, but
    /// after a tolerated mirror failure the entry may exist ONLY in the vault — the
    /// bounded scan finds it there and self-heals the cache row (m9).
    /// </summary>
    private async Task<WorklogEntryRecord?> FindForEditAsync(string id, CancellationToken ct)
    {
        var cached = await _repository.GetAsync(id, ct);
        if (cached is not null)
            return ToRecord(cached);

        return await _vault.FindEntryInVaultAsync(id, ct);
    }

    private static WorklogEntryRecord ToRecord(WorklogEntryRow row) => new()
    {
        Id = row.Id,
        StartedAt = ParseTimestamp(row.StartedAt),
        EndedAt = row.EndedAt is null ? null : ParseTimestamp(row.EndedAt),
        Project = row.Project,
        Task = row.Task,
        Activity = row.Activity,
        Source = row.Source,
        WindowTitle = row.WindowTitle,
        ProcessName = row.ProcessName,
        Confidence = row.Confidence,
        Notes = row.Notes,
        // v10 (Wave 3a, §6.1): kind/jiraTicket/capturePath survive the cache round-trip
        // (the repository's tolerant read already defaults a legacy NULL kind to
        // "activity" — NormalizeKind here is belt-and-braces for direct constructions).
        Kind = WorklogEntryRecord.NormalizeKind(row.Kind),
        JiraTicket = row.JiraTicket,
        CapturePath = row.CapturePath,
    };

    private static DateTimeOffset ParseTimestamp(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    /// <summary>
    /// Patch shape validation (review m4): user-owned text fields are capped — every
    /// span extension re-serializes and rewrites the whole daily JSONL (§6.7), so a
    /// multi-MB notes field would degrade the 60 s tick loop.
    /// </summary>
    private static void ValidatePatch(WorklogEntryPatchDto patch)
    {
        CheckFieldLength(patch.Project, "project");
        CheckFieldLength(patch.Task, "task");
        CheckFieldLength(patch.Notes, "notes");
    }

    private static void CheckFieldLength(string? value, string field)
    {
        if (value is not null && value.Length > WorklogEntryPatchDto.MaxFieldLength)
            throw new ArgumentException(
                $"{field} must be at most {WorklogEntryPatchDto.MaxFieldLength} characters");
    }

    // -- helpers -----------------------------------------------------------------------

    private static bool SameContext(WorklogEntryRecord entry, WorklogObservation observation) =>
        string.Equals(entry.WindowTitle, observation.WindowTitle, StringComparison.Ordinal) &&
        string.Equals(entry.ProcessName, observation.ProcessName, StringComparison.Ordinal);

    private void PublishWorklog(string action, string id) =>
        _events.Publish(new ServerEvent(
            "worklog-updated", new WorklogUpdatedPayload(action, id), DateTimeOffset.UtcNow));

    /// <summary>Payload of the <c>worklog-updated</c> SSE event.</summary>
    public sealed record WorklogUpdatedPayload(string Action, string Id);
}
