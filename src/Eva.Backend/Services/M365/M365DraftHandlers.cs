using Eva.Backend.Abstractions;
using Eva.Backend.Services.Actions;
using Eva.Backend.Services.Todos;

namespace Eva.Backend.Services.M365;

internal static class DraftInput
{
    /// <summary>Recipients from context <c>to</c> (comma/semicolon separated); null when one is no address.</summary>
    public static IReadOnlyList<string>? Recipients(ActionProposal proposal)
    {
        if (proposal.Context is null || !TodoActionContext.TryGet(proposal.Context, "to", out var raw))
            return [];
        var list = raw.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return list.All(a => System.Net.Mail.MailAddress.TryCreate(a, out var parsed) && parsed.Address == a)
            ? list
            : null;
    }
}

/// <summary>
/// <c>mail.draft</c> (§6.8): creates a message in the Drafts folder. Eva has no send call
/// and requests no <c>Mail.Send</c> permission.
/// </summary>
public sealed class MailDraftActionHandler(M365Options options, GraphClient graph) : IActionHandler
{
    public string Id => ActionHandlerIds.MailDraft;

    public async Task<ActionOutcome> ExecuteAsync(ActionProposal proposal, CancellationToken ct = default)
    {
        if (!options.Offers(Id))
            return new ActionOutcome(false,
                Error: "mail.draft is off: configure Microsoft 365 and set m365:features:mailDraft");
        if (DraftInput.Recipients(proposal) is not { } to)
            return new ActionOutcome(false, Error: "mail.draft: context 'to' must contain e-mail addresses");

        try
        {
            await graph.PostAsync("v1.0/me/messages", new
            {
                subject = proposal.Title,
                body = new { contentType = "Text", content = proposal.Body ?? "" },
                toRecipients = to.Select(a => new { emailAddress = new { address = a } }),
            }, [M365Options.MailDraftScope], ct);
            return new ActionOutcome(true, ResultText: "Draft saved in Outlook Drafts (not sent).");
        }
        catch (Exception ex) when (ex is M365AuthException or M365GraphException)
        {
            return new ActionOutcome(false, Error: ex.Message);
        }
    }
}

/// <summary>
/// <c>teams.draft</c> (§6.8/§16): Graph has no Teams draft, so this opens a chat deep link
/// with the text prefilled — the user presses Send. No Graph call, no permission.
/// </summary>
public sealed class TeamsDraftActionHandler(M365Options options, IUrlOpener opener) : IActionHandler
{
    /// <summary>
    /// The maximum prefilled message length. PUBLIC because the executor's execution-time
    /// body fallback (§6.8/§6.10) references it as this handler's total-proposal-body
    /// cap — the handler validates <c>proposal.Body</c> (the bridge feeds it the WHOLE
    /// payload), so a single source of the number keeps the fallback from ever causing
    /// a validation failure the action would not have had.
    /// </summary>
    public const int MaxMessageLength = 1000;

    public string Id => ActionHandlerIds.TeamsDraft;

    public async Task<ActionOutcome> ExecuteAsync(ActionProposal proposal, CancellationToken ct = default)
    {
        if (!options.Offers(Id))
            return new ActionOutcome(false, Error: "teams.draft is off: enable and configure Microsoft 365");
        if (DraftInput.Recipients(proposal) is not { Count: > 0 } to)
            return new ActionOutcome(false, Error: "teams.draft needs context 'to' with e-mail addresses");
        var message = string.IsNullOrWhiteSpace(proposal.Body) ? proposal.Title : proposal.Body.Trim();
        if (message.Length > MaxMessageLength)
            return new ActionOutcome(false, Error: $"teams.draft text exceeds {MaxMessageLength} characters");

        var url = "https://teams.microsoft.com/l/chat/0/0?users=" + string.Join(",", to.Select(Uri.EscapeDataString)) +
                  "&message=" + Uri.EscapeDataString(message);
        var opened = await opener.OpenAsync(url, ct);
        return opened.Success
            ? new ActionOutcome(true, ResultText: "Teams opened with the text prefilled (not sent).")
            : new ActionOutcome(false, Error: "could not open Teams");
    }
}
