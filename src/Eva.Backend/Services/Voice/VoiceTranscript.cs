using System.Text.Json;
using System.Text.Json.Serialization;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Storage.Vault;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Voice;

/// <summary>
/// One STT transcript of the Audio→TODO pipeline (§5.4/§6.5): the captured window and
/// its transcription — NEVER the audio itself (§6.1: audio is RAM-only, the transcript
/// text is the durable artifact). Persisted as one JSONL line in the daily vault file
/// <c>voice/transcripts/YYYY-MM-DD.jsonl</c> (UTC date of <see cref="StartedAt"/>),
/// mirrored into the rebuildable <c>transcripts</c> cache table.
/// </summary>
public sealed record VoiceTranscript(
    string Id,
    DateTimeOffset StartedAt,
    DateTimeOffset EndedAt,
    string Language,
    string Text)
{
    /// <summary>
    /// JSONL serialization shared by transcript lines — snake_case, nulls omitted, the
    /// SAME policy as the worklog JSONL (WorklogJson.Options) so one parser family
    /// covers every append-oriented vault record.
    /// </summary>
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Vault-relative path of this transcript's daily JSONL file.</summary>
    [JsonIgnore]
    public string VaultRelativePath => TranscriptVaultService.TranscriptFilePath(StartedAt);
}

/// <summary>
/// Durable transcript persistence (§6.7): appends to <c>voice/transcripts/YYYY-MM-DD.jsonl</c>,
/// vault-first with batched commits — the same discipline as <c>WorklogVaultService</c>:
/// <list type="bullet">
///   <item>every append is an atomic whole-file rewrite (temp file + rename via
///     <see cref="VaultStore"/>) carrying the read-time hash as <c>expectedHash</c>, so
///     an external writer between read and rename surfaces as a bounded retry — never a
///     silent clobber (§6.7);</item>
///   <item>writes use <c>commit: false</c> — transcripts stream continuously while
///     recording, so the Git commit is deferred to a batch boundary (<see cref="SyncAsync"/>:
///     explicit sync, graceful shutdown, startup reconciliation);</item>
///   <item>the cache mirror happens AFTER the durable write — a mirror failure never
///     invalidates the vault; it is logged and the cache rebuilds on reconciliation.</item>
/// </list>
/// </summary>
public sealed class TranscriptVaultService
{
    /// <summary>Bounded re-read attempts when an external writer changed the daily file mid-rewrite.</summary>
    public const int MaxConflictRetries = 3;

    private readonly VaultStore _vault;
    private readonly VoiceTodoRepository _repository;
    private readonly ILogger<TranscriptVaultService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public TranscriptVaultService(
        VaultStore vault,
        VoiceTodoRepository repository,
        ILogger<TranscriptVaultService>? logger = null)
    {
        _vault = vault;
        _repository = repository;
        _logger = logger ?? NullLogger<TranscriptVaultService>.Instance;
    }

    /// <summary>Daily transcript file path (vault-relative, UTC date of the window start).</summary>
    public static string TranscriptFilePath(DateTimeOffset startedAt) =>
        $"voice/transcripts/{startedAt.UtcDateTime:yyyy-MM-dd}.jsonl";

    /// <summary>Appends one transcript line to its daily file, then mirrors it to the cache.</summary>
    public async Task AppendAsync(VoiceTranscript transcript, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(transcript);
        if (string.IsNullOrWhiteSpace(transcript.Text))
            throw new ArgumentException("transcript text is required", nameof(transcript));

        await _gate.WaitAsync(ct);
        try
        {
            var serialized = JsonSerializer.Serialize(transcript, VoiceTranscript.JsonOptions);
            await RewriteDailyFileAsync(transcript.VaultRelativePath, lines => lines.Add(serialized), ct);
            await MirrorAsync(transcript, ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Explicit batched vault commit (§6.7) — the sync endpoint / graceful shutdown /
    /// startup reconciliation call this. Commits ALL pending durable changes; returns the
    /// new commit id, or null when the tree was already clean.
    /// </summary>
    public Task<string?> SyncAsync(CancellationToken ct = default) =>
        _vault.CommitPendingAsync("voice: commit pending durable changes", ct);

    /// <summary>
    /// Read-modify-write of the daily file WITH external-change detection — the same
    /// bounded-retry discipline as WorklogVaultService.RewriteDailyFileAsync.
    /// </summary>
    private async Task RewriteDailyFileAsync(
        string relativePath, Action<List<string>> modify, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            var (lines, expectedHash) = await ReadLinesWithHashAsync(relativePath, ct);
            modify(lines);

            var content = lines.Count == 0 ? string.Empty : string.Join('\n', lines) + "\n";
            // commit=false — the Git commit is deferred to a batch boundary (§6.7).
            var result = await _vault.WriteRecordAsync(
                relativePath, content, "voice: pending transcript changes",
                expectedHash: expectedHash, commit: false, ct: ct);

            if (result.Status != VaultWriteStatus.Conflict)
                return; // Written / Unchanged — the durable file holds our line.

            if (attempt >= MaxConflictRetries)
                throw new VaultException(
                    $"transcript file '{relativePath}' changed externally {attempt}x during append — " +
                    "refusing to clobber the external change (retry the operation)");

            _logger.LogWarning(
                "transcript file {Path} changed externally mid-append — re-reading (attempt {Attempt}/{Max})",
                relativePath, attempt, MaxConflictRetries);
        }
    }

    private async Task<(List<string> Lines, string? Hash)> ReadLinesWithHashAsync(
        string relativePath, CancellationToken ct)
    {
        var full = _vault.Resolve(relativePath);
        if (!File.Exists(full))
            return ([], null);

        var text = await File.ReadAllTextAsync(full, ct);
        var lines = new List<string>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (!string.IsNullOrWhiteSpace(line))
                lines.Add(line);
        }
        return (lines, RecordHashing.Compute(text));
    }

    /// <summary>Cache mirror AFTER the durable write — failure never invalidates the vault (§6.7).</summary>
    private async Task MirrorAsync(VoiceTranscript transcript, CancellationToken ct)
    {
        try
        {
            await _repository.UpsertTranscriptAsync(new TranscriptRow(
                transcript.Id,
                transcript.StartedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                transcript.EndedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                transcript.Language,
                transcript.Text,
                DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                ExtractedAt: null,
                transcript.VaultRelativePath), ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "cache mirror failed for transcript {Id} — vault stays authoritative, cache rebuilds on reconciliation",
                transcript.Id);
        }
    }
}
