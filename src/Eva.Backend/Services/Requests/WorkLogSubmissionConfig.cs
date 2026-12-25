using System.Globalization;

namespace Eva.Backend.Services.Requests;

/// <summary>
/// The Wave-6 settings of the built-in daily collector (<c>requests/WorkLogSubmission/
/// config.json</c> → <c>settings</c>, §6.10 WorkLogSubmission): the local hour the
/// daily request opens at (default 18:00), the action-02 report target
/// (<c>wiki</c> | <c>easystep</c>, default <c>wiki</c>) and the attachment size cap
/// (default 25 — the §6.10 limit; this collector files no attachments itself, the cap
/// rides the config for uniformity with the graph configs). Invalid values degrade to
/// the documented defaults — the config is user-owned, a typo must never wedge the
/// daily submission.
/// </summary>
public sealed record WorkLogSubmissionConfig
{
    /// <summary>The default local hour (18:00 — §6.10 "configurable hour, default 18:00 local").</summary>
    public static readonly TimeSpan DefaultHour = new(18, 0, 0);

    /// <summary>The default action-02 target (§16: "EasyStep or Wiki report").</summary>
    public const string DefaultReportTarget = "wiki";

    /// <summary>The legal action-02 targets (lowercase canonical).</summary>
    public static readonly IReadOnlyList<string> ReportTargets = ["wiki", "easystep"];

    public TimeSpan Hour { get; init; } = DefaultHour;
    public string ReportTarget { get; init; } = DefaultReportTarget;
    public int MaxAttachmentMb { get; init; } = RequestAttachments.DefaultMaxAttachmentMb;

    /// <summary>Reads the settings with the documented default degradation (an absent/
    /// unparseable <c>hour</c> → <see cref="DefaultHour"/>, an unknown <c>reportTarget</c>
    /// → <see cref="DefaultReportTarget"/>; the attachment cap goes through the shared
    /// <see cref="RequestAttachments.ParseMaxAttachmentMb"/> reader).</summary>
    public static WorkLogSubmissionConfig FromSettings(IReadOnlyDictionary<string, string> settings)
    {
        var hour = DefaultHour;
        if (settings.TryGetValue("hour", out var rawHour) && !string.IsNullOrWhiteSpace(rawHour) &&
            TimeSpan.TryParse(rawHour.Trim(), CultureInfo.InvariantCulture, out var parsedHour) &&
            parsedHour >= TimeSpan.Zero && parsedHour < TimeSpan.FromHours(24))
        {
            hour = parsedHour;
        }

        var target = DefaultReportTarget;
        if (settings.TryGetValue("reportTarget", out var rawTarget) && !string.IsNullOrWhiteSpace(rawTarget))
        {
            var candidate = rawTarget.Trim().ToLowerInvariant();
            if (ReportTargets.Contains(candidate, StringComparer.Ordinal))
                target = candidate;
        }

        return new WorkLogSubmissionConfig
        {
            Hour = hour,
            ReportTarget = target,
            MaxAttachmentMb = RequestAttachments.ParseMaxAttachmentMb(settings),
        };
    }
}

/// <summary>
/// One pass result of the built-in daily collector (§6.10 WorkLogSubmission). The
/// <see cref="Reason"/> is the honest outcome vocabulary — the loop logs it and moves
/// on; only <c>created</c> carries a <see cref="RequestId"/>.
/// </summary>
/// <param name="Reason"><c>created</c> | <c>not-due</c> | <c>already-collected</c> |
/// <c>no-config</c> | <c>no-entries</c> | <c>failed</c>.</param>
/// <param name="RequestId">The born-proposed request id (only when <c>created</c>).</param>
/// <param name="Detail">Human-readable context (diagnostics/tests).</param>
/// <param name="CleanedByLlm">True when the proposal.md cleanup leg answered (false =
/// the deterministic fallback — the worklog text itself).</param>
public sealed record WorkLogSubmissionOutcome(
    string Reason,
    string? RequestId = null,
    string? Detail = null,
    bool CleanedByLlm = false)
{
    public const string Created = "created";
    public const string NotDue = "not-due";
    public const string AlreadyCollected = "already-collected";
    public const string NoConfig = "no-config";
    public const string NoEntries = "no-entries";
    public const string Failed = "failed";
}

/// <summary>
/// The <c>worklog</c> adapter (§6.10 registry resolution) — Wave 6's built-in daily
/// collector. Its role in the GENERIC engine is a NO-OP marker: the daily collection
/// + born-proposed filing run in <see cref="WorkLogSubmissionCollectorService"/>,
/// because <see cref="RequestCollectorService"/> files via <c>CreateAsync</c>
/// (requested status, 01-Requests pointer, allocated sequence) — which cannot carry a
/// born-proposed request (02 pointer, the FIXED sequence 00000, proposal + two
/// deterministic actions, §16 row 1092). Registering the adapter keeps the seeded
/// config valid + resolvable (no "adapter not registered yet" warning at poll cadence)
/// and makes <c>"adapter": "worklog"</c> a legal config value.
/// </summary>
public sealed class WorkLogSubmissionAdapter : IRequestCollector
{
    public string AdapterId => WorkLogSubmissionCollectorService.AdapterId;

    public Task<CollectedRequests> CollectAsync(TaskTypeConfig config, CancellationToken ct = default) =>
        Task.FromResult(CollectedRequests.Empty);
}
