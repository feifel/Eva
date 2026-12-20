// Sample file for golden-screenshot fixture 09 (Eva Phase 0 spike).
// A minimal worklog entry model — stands in for Eva.Backend product code.
namespace Eva.Worklog;

public sealed record WorklogEntry
{
    public required DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset? EndedAt { get; init; }
    public string? Project { get; init; }
    public string? Task { get; init; }
    public Activity Activity { get; init; }
    public float Confidence { get; init; }
    public string Summary { get; init; } = "";

    public bool IsOpen => EndedAt is null;
}

public enum Activity
{
    Coding,
    Meeting,
    Writing,
    Email,
    Browsing,
    Design,
    Other,
}

public static class WorklogEntryFactory
{
    public static WorklogEntry FromVlmResult(string json) =>
        new()
        {
            StartedAt = DateTimeOffset.UtcNow,
            Activity = Activity.Other,
            Confidence = 0.5f,
            Summary = json,
        };
}