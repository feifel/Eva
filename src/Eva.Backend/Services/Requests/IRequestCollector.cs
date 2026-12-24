namespace Eva.Backend.Services.Requests;

/// <summary>
/// One raw attachment of a collected item (Phase 10E-b, §6.10 "Attachments"): the
/// ORIGINAL name (sanitized + collision-resolved by <see cref="RequestAttachments"/>
/// at write time) and the bytes — inbound, already downloaded by the adapter and
/// held in RAM for the duration of the pass (the §6.1 RAM-only rule stays scoped to
/// screen captures/microphone; attachments are vault data, §15 risk 14). The
/// collector service writes them into the request's data folder AFTER the request
/// exists (one batched commit per request — never per file).
/// </summary>
public sealed record CollectedAttachment(string OriginalName, ReadOnlyMemory<byte> Content);

/// <summary>
/// One NEW item an adapter collected (§6.10/SPECS2 §5.1) — the raw material the
/// collector files as a request. <see cref="ExternalId"/> is the flat namespaced
/// dedup key (<c>graph:inbox:&lt;msgId&gt;</c>, <c>manual:&lt;uuid&gt;</c>, …) identifying
/// the specific EVENT (§6.10): the same event must never become two requests, so the
/// collector filters items whose externalId is already in <c>Data/.seen.json</c>.
///
/// Shape notes for the adapters (10E-b graph, Phase 11 JIRA): everything beyond
/// ExternalId/Subject is optional — the pipeline fills the gaps honestly
/// (source.kind falls back to the config's adapter name, source.reference to the
/// externalId, participants empty, received time to the collector's clock). An
/// adapter NEVER pre-builds a <see cref="RequestRecord"/>: id allocation, the data
/// folder and the log trail belong to the pipeline/store, not to the adapter.
/// <see cref="Attachments"/> rides along for adapters that downloaded inbound files
/// (10E-b graph mail) — null/empty is the common case (no attachment side effects).
/// </summary>
public sealed record CollectedRequest(
    string ExternalId,
    string Subject,
    string? Body = null,
    string? SenderName = null,
    string? SourceUrl = null,
    DateTimeOffset? Timestamp = null,
    string? SourceKind = null,
    IReadOnlyList<CollectedAttachment>? Attachments = null);

/// <summary>
/// One adapter pass result — the new items for the collector to file. Empty is the
/// common case (nothing new at this poll); <see cref="Empty"/> is reused for it.
/// </summary>
public sealed record CollectedRequests
{
    public static readonly CollectedRequests Empty = new() { Items = [] };

    public IReadOnlyList<CollectedRequest> Items { get; init; } = [];
}

/// <summary>
/// A collection adapter (§6.10/SPECS2 §5.1, §7): "adapters are implemented once and
/// parameterized by config — a new Jira project or monitored channel is a new
/// config.json, never new code". One implementation per engine (<c>graph</c>,
/// <c>jira</c>, <c>gitlab</c>, <c>manual</c>, <c>custom</c>), resolved by
/// <see cref="AdapterId"/> through <see cref="RequestCollectorRegistry"/>.
///
/// Binding rules:
/// <list type="bullet">
///   <item>The adapter returns RAW new items — the .seen.json dedup filter, the
///     request creation (one commit each, via <see cref="RequestPipelineService"/>)
///     and the log trail are the COLLECTOR's job, never the adapter's.</item>
///   <item>Secrets never ride the config (§6.10/§6.9) — an adapter resolves its
///     credentials through <c>ISecretStore</c> by named reference.</item>
///   <item>An adapter that fails throws — the collector service catches per type
///     (log + next cycle); a broken adapter never sinks the scan pass.</item>
/// </list>
/// </summary>
public interface IRequestCollector
{
    /// <summary>Must match the config.json <c>"adapter"</c> value.</summary>
    string AdapterId { get; }

    /// <summary>Returns new items (externalId-deduped) for the collector to file.</summary>
    Task<CollectedRequests> CollectAsync(TaskTypeConfig config, CancellationToken ct = default);
}

/// <summary>
/// The <c>manual</c> adapter (§6.10) — a NO-OP poller. Manual intake is not polled:
/// it stays the <c>POST /api/requests</c> path (<see cref="RequestPipelineService.CreateAsync"/>),
/// which already allocates <c>manual:&lt;uuid&gt;</c> externalIds. The adapter exists
/// so a config with <c>"adapter": "manual"</c> is valid and polls without error spam
/// (it simply never has anything to collect).
/// </summary>
public sealed class ManualRequestCollector : IRequestCollector
{
    public string AdapterId => "manual";

    public Task<CollectedRequests> CollectAsync(TaskTypeConfig config, CancellationToken ct = default) =>
        Task.FromResult(CollectedRequests.Empty);
}
