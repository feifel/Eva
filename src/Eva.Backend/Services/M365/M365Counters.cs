using System.Globalization;
using System.Text.Json.Nodes;
using Eva.Backend.Abstractions;

namespace Eva.Backend.Services.M365;

/// <summary>A counter whose increments became todos of the category <see cref="ICounterProvider.Id"/> (§16).
/// SUPERSEDED (Phase 10E-c): the counter-todo bridge is unwired in production — the mail/teams
/// tiles are pipeline backlog counts (<see cref="Counters.RequestBacklogCounterService"/>) and
/// increments no longer create todos. Kept for the counter tests and the historical semantics.</summary>
public interface ICategorisedCounter : ICounterProvider;

/// <summary>
/// Common rules of the Graph counters: no call without opt-in and sign-in (unknown value,
/// stale), and a pause after a failure. Only numbers leave this class.
/// </summary>
public abstract class M365CounterBase(
    string id, M365Options options, IM365Auth auth, bool feature, Func<DateTimeOffset>? clock = null)
    : ICategorisedCounter
{
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private DateTimeOffset _retryAt;
    private int _failures;
    private string? _account;

    public string Id => id;

    public async Task<CounterValue> GetAsync(CancellationToken ct = default)
    {
        var unknown = new CounterValue(id, null, _clock(), Stale: true);
        if (!options.Enabled || !options.Configured || !options.BackgroundPolling || !feature ||
            !auth.Supported || await auth.GetAccountAsync(ct) is not { } account)
            return unknown;

        // Another account (or a new test token) starts without the old pause.
        if (account.UserId != _account)
            (_account, _retryAt, _failures) = (account.UserId, default, 0);
        if (_clock() < _retryAt)
            throw new M365GraphException("Waiting before the next Microsoft Graph attempt.");
        try
        {
            var count = await CountAsync(account, ct);
            _failures = 0;
            // Signed out or another token while counting: the number belongs to nobody.
            if ((await auth.GetAccountAsync(ct))?.UserId != account.UserId)
                return unknown;
            return new CounterValue(id, count, _clock(), Stale: false, Source: "m365:" + account.UserId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // 5, 10, 20, 40, 60 min; a longer Retry-After wins.
            var pause = TimeSpan.FromMinutes(Math.Min(60, 5 * Math.Pow(2, Math.Min(_failures++, 4))));
            if (ex is M365GraphException { RetryAfter: { } after } && after > pause)
                pause = after;
            _retryAt = _clock() + pause;
            throw;
        }
    }

    protected abstract Task<int> CountAsync(M365Account account, CancellationToken ct);
}

/// <summary>
/// Unread e-mails in the Inbox: the folder's <c>unreadItemCount</c> (Mail.ReadBasic).
///
/// SUPERSEDED as a TILE source (Phase 10E-c, §5.6/§16): the <c>mail</c> tile counts the
/// Mails task type's <c>01-Requests</c> backlog — this class is no longer registered as
/// an <c>ICounterProvider</c>. The Graph query stays the proven basis of the graph
/// collector's mail adapter (10E-b) and of the counter tests.
/// </summary>
public sealed class M365MailCounter(
    M365Options options, IM365Auth auth, GraphClient graph, Func<DateTimeOffset>? clock = null)
    : M365CounterBase("mail", options, auth, options.MailCounter, clock)
{
    protected override async Task<int> CountAsync(M365Account account, CancellationToken ct)
    {
        var inbox = await graph.GetAsync("v1.0/me/mailFolders/inbox?$select=unreadItemCount",
            [M365Options.MailCounterScope], ct);
        return inbox["unreadItemCount"]?.GetValue<int>()
            ?? throw new M365GraphException("Microsoft Graph returned no unread count.");
    }
}

/// <summary>
/// Unread Teams <em>chat</em> messages from others (§16). Only the 50 most recent chats and
/// 50 messages per chat are examined; Graph offers no unread state for channel posts.
/// Message content is read into memory for the comparison and dropped.
///
/// SUPERSEDED as a TILE source (Phase 10E-c, §5.6/§16): the <c>teams</c> tile counts the
/// Teams task type's <c>01-Requests</c> backlog — this class is no longer registered as
/// an <c>ICounterProvider</c>. The query stays the proven basis of the graph collector's
/// Teams adapter (10E-b) and of the counter tests.
/// </summary>
public sealed class M365TeamsCounter(
    M365Options options, IM365Auth auth, GraphClient graph, Func<DateTimeOffset>? clock = null)
    : M365CounterBase("teams", options, auth, options.TeamsCounter, clock)
{
    protected override async Task<int> CountAsync(M365Account account, CancellationToken ct)
    {
        string[] scopes = [M365Options.TeamsCounterScope];
        var me = account.UserId;
        // The temporary token mode does not know the user; own messages must not count.
        if (me.StartsWith(GraphExplorerTokenAuth.AccountPrefix, StringComparison.Ordinal))
            me = (await graph.GetAsync("v1.0/me?$select=id", ["User.Read"], ct))["id"]?.GetValue<string>() ?? me;
        var chats = await graph.GetAsync(
            "v1.0/me/chats?$expand=lastMessagePreview&$orderby=lastMessagePreview/createdDateTime desc&$top=50",
            scopes, ct);

        var unread = 0;
        foreach (var chat in (chats["value"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var read = Date(chat["viewpoint"]?["lastMessageReadDateTime"]) ?? DateTimeOffset.MinValue;
            var latest = Date(chat["lastMessagePreview"]?["createdDateTime"]);
            if (latest is null || latest <= read || chat["viewpoint"]?["isHidden"]?.GetValue<bool>() == true ||
                chat["id"]?.GetValue<string>() is not { } chatId)
                continue;

            var path = $"v1.0/me/chats/{Uri.EscapeDataString(chatId)}/messages?$top=50&$orderby=createdDateTime desc";
            var messages = await graph.GetAsync(path, scopes, ct);
            unread += (messages["value"] as JsonArray ?? []).OfType<JsonObject>().Count(m =>
                m["messageType"]?.GetValue<string>() == "message" &&
                m["deletedDateTime"] is null &&
                Date(m["createdDateTime"]) > read &&
                m["from"]?["user"]?["id"]?.GetValue<string>() != me);
        }
        return unread;
    }

    private static DateTimeOffset? Date(JsonNode? node) =>
        DateTimeOffset.TryParse(node?.GetValue<string>(), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var value) ? value : null;
}
