namespace Eva.Backend.Abstractions;

/// <summary>An executable proposal shown on a todo ("ok, please do this"), §6.8.</summary>
public sealed record ActionProposal(
    string Id,
    string HandlerId,
    string Title,
    string? Body = null,
    IReadOnlyDictionary<string, string>? Context = null);

/// <summary>Result of executing an action proposal.</summary>
public sealed record ActionOutcome(bool Success, string? ResultText = null, string? Error = null);

/// <summary>Executable proposal handler. v1 ids: jira.create_issue, wiki.create_entry, todo.create,
/// todo.schedule_reminder, mail.draft, teams.draft, text.copy, url.open (§6.8).</summary>
public interface IActionHandler
{
    string Id { get; }
    Task<ActionOutcome> ExecuteAsync(ActionProposal proposal, CancellationToken ct = default);
}
