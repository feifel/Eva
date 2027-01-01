using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Eva.Backend.Services.M365;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Requests;

/// <summary>
/// The graph collector CANNOT collect right now — M365 disabled, not signed in, or
/// sign-in/consent lost mid-call. A DISTINCT exception type (10E-b lead decision) so
/// the collector service can tell "temporarily unavailable" from "broken adapter" and
/// throttle its logging accordingly (state-based: once per transition + at most once
/// per hour per task type) — an adapter that is merely unavailable must not crash the
/// scan pass and must not spam the log at poll cadence (§6.10: "invalid configs are
/// logged and skipped — the rest of the system keeps running"). Wave 7a: the class
/// gained the shared <see cref="CollectorUnavailableException"/> base so the service's
/// throttle covers the JIRA/GitLab adapters' unavailable states with ONE catch.
/// </summary>
public sealed class GraphCollectorUnavailableException(string message, Exception? inner = null)
    : CollectorUnavailableException(message, inner);

/// <summary>The graph adapter's collection kind — <c>settings.kind</c> (REQUIRED, §6.10).</summary>
public enum GraphCollectorKind
{
    Mail,
    Teams,
}

/// <summary>
/// The graph adapter's config contract (§6.10 adapter settings): <c>kind</c> is the
/// REQUIRED discriminator (<c>mail</c>/<c>teams</c> — missing/invalid makes the config
/// invalid: the collector logs it and skips, the system keeps running);
/// <c>maxAttachmentMb</c> is the per-task-type attachment size limit (default 25, §6.10
/// / §15 risk 14); and <c>maxAgeDays</c> (MAIL kind only) is the received-date window —
/// only mail received within the last N days is collected (default 21 = 3 weeks,
/// <c>0</c> = unlimited, invalid → default + warning; Teams is unaffected — its chat
/// freshness is the read point, not an age window). Query bounds mirror the M365
/// counters' proven windows (50 chats, 50 messages per chat; a generous single page of
/// unread inbox mail) — documented follow-up: <c>@odata.nextLink</c> pagination if real
/// unread volumes demand it.
/// </summary>
public static class GraphCollectorSettings
{
    public const string KindKey = "kind";
    public const string MaxAttachmentMbKey = "maxAttachmentMb";
    public const string MaxAgeDaysKey = "maxAgeDays";

    /// <summary>The mail received-date window default (21 days = 3 weeks; §6.10).</summary>
    public const int DefaultMaxAgeDays = 21;

    /// <summary>Unread inbox mail page per poll (single page; newest first — the
    /// .seen.json dedup guarantees exactly-once filing regardless of order).</summary>
    public const int MailPageSize = 100;

    /// <summary>Chats examined per poll (the M365TeamsCounter window).</summary>
    public const int ChatScanLimit = 50;

    /// <summary>Messages examined per chat (the M365TeamsCounter window).</summary>
    public const int MessagesPerChat = 50;

    /// <summary>Parses the REQUIRED <c>settings.kind</c> (case-insensitive; only
    /// <c>mail</c> and <c>teams</c> are valid).</summary>
    public static bool TryParseKind(string? raw, out GraphCollectorKind kind)
    {
        switch ((raw ?? string.Empty).Trim().ToLowerInvariant())
        {
            case "mail":
                kind = GraphCollectorKind.Mail;
                return true;
            case "teams":
                kind = GraphCollectorKind.Teams;
                return true;
            default:
                kind = default;
                return false;
        }
    }

    /// <summary>Resolves <c>settings.maxAgeDays</c> — the MAIL received-date window
    /// (§6.10): <c>0</c> = unlimited (no date filter). Missing/blank → the 21-day
    /// default WITHOUT a warning (nothing misconfigured). Present but unparseable or
    /// negative → the default WITH <c>false</c> (the caller logs the warning — the
    /// GitLab <c>ageDays</c> precedent, review N5: an invalid value is never silent).
    /// Values above 36500 are clamped by the caller to a ~100-year window (an absurd
    /// value would overflow <see cref="DateTimeOffset.AddDays(int)"/>; beyond that
    /// the window is unlimited in practice). The durable shape is a STRING —
    /// <see cref="TaskTypeConfig"/> only keeps string values (the
    /// <c>maxAttachmentMb</c> precedent).</summary>
    public static bool TryParseMaxAgeDays(IReadOnlyDictionary<string, string>? settings, out int maxAgeDays)
    {
        maxAgeDays = DefaultMaxAgeDays;
        if (settings is null || !settings.TryGetValue(MaxAgeDaysKey, out var raw) ||
            string.IsNullOrWhiteSpace(raw))
            return true; // missing/blank → default, not a config error
        if (!int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var days) ||
            days < 0)
            return false; // invalid → caller warns, default applies
        maxAgeDays = days;
        return true;
    }
}

/// <summary>
/// The <c>graph</c> collection adapter (§6.10/SPECS2 §5.1, Phase 10E-b) — one engine,
/// parameterized by <c>config.json</c>: <c>settings.kind</c> selects the Graph query
/// (unread Inbox mails / unread Teams chat messages), <c>settings.maxAgeDays</c>
/// (MAIL only) narrows the inbox query to a received-date window (default 21 days,
/// 0 = unlimited — <see cref="GraphCollectorSettings"/>), the M365 counters
/// (<see cref="M365MailCounter"/>/<see cref="M365TeamsCounter"/>) are the proven query
/// patterns. Per item the adapter returns RAW <see cref="CollectedRequest"/> data
/// (namespaced externalIds <c>graph:inbox:&lt;msgId&gt;</c> /
/// <c>graph:chat:&lt;chatId&gt;:&lt;messageId&gt;</c>, received time, sender, link) —
/// dedup (.seen.json), filing and the commit trail are the COLLECTOR's job, never the
/// adapter's (§6.10). Inbound mail attachments are downloaded per item and ride the
/// item as <see cref="CollectedAttachment"/>s; the collector service writes them into
/// the request's data folder after filing (ONE batched commit per request —
/// §6.10 attachments / §15 risk 14). Teams attachments are NOT collected in v1
/// (documented decision — the chat-message attachment flow needs the dedicated
/// per-message endpoint + download, deferred with the outbound executor work).
///
/// <para><b>Availability discipline:</b> no M365 sign-in (Linux dev box, missing
/// consent, signed out) never crashes the scan and never spams: the adapter throws
/// <see cref="GraphCollectorUnavailableException"/> (M365 disabled / no account /
/// auth exception during a call) and the collector service throttles THAT log
/// (once per transition + hourly per type). Transient Graph errors (5xx, slow) keep
/// the regular per-poll failure logging — the adapter's own backoff is the next
/// cycle's retry (.seen.json makes it a no-op once filed).</para>
///
/// <para><b>Full mail bodies (2027-01-01):</b> the mail <c>$select</c> carries
/// <c>body</c> — Graph returns the FULL body inline in the list response (no
/// per-message extra call). <see cref="MailBodyFormatter"/> converts it for
/// <c>request.md</c>: html → Markdown (ReverseMarkdown, CommonMark flavor — pure
/// Markdown only: the request view renders with HTML disabled) with an Outlook
/// quoted-history strip + blank-line collapse + the 64 KB domain cap (marker shared
/// with the collector service — never double-marked); text rides as-is; a conversion
/// failure keeps the item's <c>bodyPreview</c> and is logged as ONE warning per
/// poll; a missing/empty body keeps <c>bodyPreview</c> (today's behavior). Body
/// availability under <see cref="M365Options.MailCounterScope"/> (the Mail.ReadBasic
/// family) AND the response size under Mail.ReadBasic at top=100 are real-Graph
/// verification items for the Windows boundary (§14) — the preview fallback makes
/// a trimmed/omitted body harmless either way.
/// <b>Documented trade-off</b> (same class as the attachment-before-dedup note
/// above): unread mail re-delivers its body on every poll until a human reads it —
/// bounded by <see cref="GraphCollectorSettings.MailPageSize"/> × the poll interval;
/// the .seen.json dedup stays authoritative.</para>
///
/// <para><b>Page-level failure mode (documented, no behavior change this wave):</b>
/// a page of <see cref="GraphCollectorSettings.MailPageSize"/> (100) full HTML bodies
/// is a multi-MB response, and <see cref="GraphClient"/> enforces a 60 s body
/// deadline — ONE pathological mail can make the WHOLE poll fail: zero mails file
/// that poll and the same page is retried until the mail ages out of the
/// maxAgeDays window. Per-item degradation (fall back to the preview for an
/// oversized/missing full body) is a follow-up candidate, not implemented.</para>
///
/// <para><b>Secrets:</b> none in the config (§6.10/§6.9) — credentials come from
/// <see cref="IM365Auth"/> (MSAL token cache / temporary token mode), the token
/// never leaves <see cref="GraphClient"/>.</para>
/// </summary>
public sealed class GraphRequestCollector : IRequestCollector
{
    private readonly M365Options _options;
    private readonly IM365Auth _auth;
    private readonly GraphClient _graph;
    private readonly ILogger<GraphRequestCollector> _logger;
    private readonly Func<string, string>? _mailBodyConverter;

    /// <param name="mailBodyConverter">TEST seam — replaces the built-in
    /// ReverseMarkdown HTML→Markdown conversion of mail bodies (see
    /// <see cref="MailBodyFormatter"/>); production passes <c>null</c>.</param>
    public GraphRequestCollector(
        M365Options options,
        IM365Auth auth,
        GraphClient graph,
        ILogger<GraphRequestCollector>? logger = null,
        Func<string, string>? mailBodyConverter = null)
    {
        _options = options;
        _auth = auth;
        _graph = graph;
        _logger = logger ?? NullLogger<GraphRequestCollector>.Instance;
        // TEST seam: replaces the built-in ReverseMarkdown conversion for mail
        // bodies (deterministic preview-fallback coverage — the converter does not
        // throw on ordinary strings). Production never sets it.
        _mailBodyConverter = mailBodyConverter;
    }

    /// <summary>Must match the config.json <c>"adapter"</c> value.</summary>
    public string AdapterId => "graph";

    public async Task<CollectedRequests> CollectAsync(TaskTypeConfig config, CancellationToken ct = default)
    {
        // settings.kind is REQUIRED — missing/invalid makes the config invalid:
        // logged + skipped, the system keeps running (§6.10).
        var kindRaw = config.Settings.TryGetValue(GraphCollectorSettings.KindKey, out var value) ? value : null;
        if (!GraphCollectorSettings.TryParseKind(kindRaw, out var kind))
        {
            _logger.LogWarning(
                "graph collector: task type '{TaskType}' has no valid settings.kind ('mail' or 'teams') " +
                "— config skipped (add a settings block with kind mail or teams to fix)",
                config.TaskType);
            return CollectedRequests.Empty;
        }

        if (!_options.Enabled)
            throw new GraphCollectorUnavailableException(
                "Microsoft 365 is disabled (m365:enabled) — the graph collector is idle");

        var account = await _auth.GetAccountAsync(ct)
            ?? throw new GraphCollectorUnavailableException(
                "not signed in to Microsoft 365 — sign in to collect graph items");

        try
        {
            return kind == GraphCollectorKind.Mail
                ? await CollectMailAsync(config, ct)
                : await CollectTeamsAsync(account, ct);
        }
        catch (M365AuthException ex)
        {
            // Sign-in/consent lost mid-call — the same unavailable class (the service
            // throttles its log); the message is GraphClient's safe-to-show text.
            throw new GraphCollectorUnavailableException(ex.Message, ex);
        }
    }

    // -- mail -------------------------------------------------------------------------------------------

    private async Task<CollectedRequests> CollectMailAsync(TaskTypeConfig config, CancellationToken ct)
    {
        // settings.maxAgeDays — the received-date window (MAIL kind only, §6.10):
        // 0 = unlimited (no date filter); missing/invalid → the 21-day default
        // (invalid warns — the GitLab ageDays precedent, review N5).
        var maxAgeDays = GraphCollectorSettings.DefaultMaxAgeDays;
        if (!GraphCollectorSettings.TryParseMaxAgeDays(config.Settings, out maxAgeDays))
        {
            var raw = config.Settings.TryGetValue(GraphCollectorSettings.MaxAgeDaysKey, out var value)
                ? value.Trim()
                : "?";
            // Throttled like the GitLab ageDays warning (ConfigWarningGate, Wave-7a
            // discipline): the config stays invalid until the user fixes it — once
            // per task type + at most hourly, never at poll cadence.
            if (ConfigWarningGate.ShouldLog($"graph:{config.TaskType}:maxagedays", DateTimeOffset.UtcNow))
                _logger.LogWarning(
                    "graph collector: task type '{TaskType}' — settings.maxAgeDays '{Raw}' is invalid " +
                    "(non-negative integer expected, 0 = unlimited) — using the default {Default} days",
                    config.TaskType, raw, GraphCollectorSettings.DefaultMaxAgeDays);
        }

        // Unread Inbox messages — the M365MailCounter pattern (Mail.ReadBasic scope)
        // but per item: id/subject/preview/sender/time/link. Newest first; one page.
        // The date window narrows the unread set (receivedDateTime is UTC in Graph):
        // `$filter=isRead eq false and receivedDateTime ge <cutoff>`.
        // `body` rides the LIST query ($select) — Graph returns the FULL body inline
        // (no per-message extra call). Scope note: the call runs under
        // M365Options.MailCounterScope (the Mail.ReadBasic family — the counters'
        // proven scope); whether Graph returns the full body under that scope — and
        // the RESPONSE SIZE under Mail.ReadBasic at top=100 (a page of full HTML
        // bodies is multi-MB; one pathological mail can fail the WHOLE poll — see
        // the class doc's "Page-level failure mode") — are real-Graph verification
        // items for the Windows boundary (§14). If the service trims or omits the
        // body, the preview fallback keeps today's behavior (a missing body never
        // fails a mail).
        var filter = "isRead eq false";
        string? cutoffText = null;
        if (maxAgeDays > 0)
        {
            // Overflow guard: a window beyond ~100 years is unlimited in practice
            // (DateTimeOffset.AddDays would throw on absurd values).
            var cutoff = DateTimeOffset.UtcNow.AddDays(-Math.Min(maxAgeDays, 36_500));
            cutoffText = cutoff.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
            filter += " and receivedDateTime ge " + cutoffText;
        }

        if (cutoffText is null)
            _logger.LogDebug(
                "graph collector: collecting mail with NO date filter (maxAgeDays=0 — unlimited)");
        else
            _logger.LogDebug(
                "graph collector: collecting mail received since {Cutoff} (maxAgeDays={MaxAgeDays})",
                cutoffText, maxAgeDays);

        var query = "v1.0/me/mailFolders/inbox/messages" +
            "?$filter=" + filter +
            "&$select=id,subject,body,bodyPreview,from,receivedDateTime,webLink,internetMessageId" +
            "&$orderby=receivedDateTime desc" +
            "&$top=" + GraphCollectorSettings.MailPageSize.ToString(CultureInfo.InvariantCulture);
        var root = await _graph.GetAsync(query, [M365Options.MailCounterScope], ct);

        var items = new List<CollectedRequest>();
        var bodyConversionFailures = 0;
        foreach (var message in (root["value"] as JsonArray ?? []).OfType<JsonObject>())
        {
            ct.ThrowIfCancellationRequested();
            var id = NodeString(message["id"]);
            var subject = NodeString(message["subject"]);
            if (string.IsNullOrWhiteSpace(id))
            {
                // No id — fall back to the RFC 5322 message id when present (a rare
                // Graph shape); still unidentifiable → skip honestly.
                id = NodeString(message["internetMessageId"]);
                if (string.IsNullOrWhiteSpace(id))
                    continue;
            }
            if (string.IsNullOrWhiteSpace(subject))
                continue; // the service would skip a subject-less item anyway

            // Full-body fetch (2027-01-01): the converted text (html → Markdown via
            // ReverseMarkdown + quoted-history strip + cap) goes into the request;
            // a conversion failure or a missing body falls back to this item's
            // bodyPreview. Failures are COUNTED here and logged once after the
            // loop — never per item (poll-cadence discipline, 10E-b).
            var bodyFormat = MailBodyFormatter.Format(
                NodeString(message["body"]?["contentType"]),
                NodeString(message["body"]?["content"]),
                NodeString(message["bodyPreview"]),
                _mailBodyConverter);
            if (bodyFormat.ConversionFailed)
                bodyConversionFailures++;

            // Review 10E-MINOR-2 (documented trade-off): the attachment LIST call
            // runs per unread message BEFORE the collector's .seen.json dedup — the
            // service only learns the known externalIds AFTER this adapter returned,
            // so an already-filed mail re-reports its attachments on every poll (the
            // unread filter keeps re-delivering it until a human reads the mail).
            // Bounded by MailPageSize (one page) and the poll interval; the
            // alternative seams (a seen-hint provider the adapter consults per item,
            // or a post-dedup fetch callback) would add an adapter↔service cycle and
            // a wrong-hint failure mode (a false "seen" hint silently loses an
            // attachment) that is WORSE than the bounded re-download. The service's
            // dedup stays authoritative — a hint would be an optimization only.
            // The FULL BODY re-delivers the same way until the mail is read — same
            // class, same bounds (class doc).
            var attachments = await CollectMailAttachmentsAsync(id, ct);
            items.Add(new CollectedRequest(
                ExternalId: $"graph:inbox:{id}",
                Subject: subject,
                Body: bodyFormat.Body,
                SenderName: FormatMailSender(message["from"]?["emailAddress"]),
                SourceUrl: NodeString(message["webLink"]),
                Timestamp: ParseGraphDate(NodeString(message["receivedDateTime"])),
                SourceKind: "graph:mail",
                Attachments: attachments));
        }

        if (bodyConversionFailures > 0)
            _logger.LogWarning(
                "graph collector: {Failed} inbox mail body/bodies could not be converted to Markdown " +
                "— {Failed} mail(s) carry their bodyPreview instead (ONE warning per poll, never per item)",
                bodyConversionFailures, bodyConversionFailures);

        _logger.LogDebug("graph collector: {Count} unread inbox mail(s) collected", items.Count);
        return new CollectedRequests { Items = items };
    }

    /// <summary>
    /// Formats the sender as "Name &lt;address&gt;" (address alone when no name,
    /// null when neither). Attachment DOWNLOADS are best-effort: a broken attachment
    /// endpoint logs a warning and the mail still files WITHOUT them (the item itself
    /// is the priority; contents are never logged). An AUTH exception is the
    /// exception — sign-in/consent lost propagates (wrapped as unavailable above),
    /// because filing the mail without its attachments would strand them forever
    /// (.seen.json marks the event seen).
    /// </summary>
    private async Task<IReadOnlyList<CollectedAttachment>?> CollectMailAttachmentsAsync(
        string messageId, CancellationToken ct)
    {
        JsonNode root;
        try
        {
            root = await _graph.GetAsync(
                $"v1.0/me/messages/{Uri.EscapeDataString(messageId)}/attachments",
                [M365Options.MailCounterScope], ct);
        }
        catch (M365AuthException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex,
                "graph collector: attachments of inbox message '{MessageId}' could not be listed " +
                "— filing the mail without them", messageId);
            return null;
        }

        var attachments = new List<CollectedAttachment>();
        foreach (var attachment in (root["value"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var type = NodeString(attachment["@odata.type"]);
            if (type is null || !type.EndsWith("fileAttachment", StringComparison.Ordinal))
                continue; // v1: file attachments only (item/message attachments etc.)
            var name = NodeString(attachment["name"]) ?? "attachment";
            var contentBase64 = NodeString(attachment["contentBytes"]);
            if (string.IsNullOrEmpty(contentBase64))
                continue;
            byte[] content;
            try
            {
                content = Convert.FromBase64String(contentBase64);
            }
            catch (FormatException)
            {
                _logger.LogWarning(
                    "graph collector: attachment '{Name}' of message '{MessageId}' has unreadable " +
                    "content — skipped (contents are never logged)", name, messageId);
                continue;
            }
            attachments.Add(new CollectedAttachment(name, content));
        }

        return attachments.Count == 0 ? null : attachments;
    }

    private static string? FormatMailSender(JsonNode? emailAddress)
    {
        var name = NodeString(emailAddress?["name"]);
        var address = NodeString(emailAddress?["address"]);
        if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(address))
            return $"{name} <{address}>";
        return !string.IsNullOrWhiteSpace(name) ? name : address;
    }

    // -- teams ------------------------------------------------------------------------------------------

    private async Task<CollectedRequests> CollectTeamsAsync(M365Account account, CancellationToken ct)
    {
        string[] scopes = [M365Options.TeamsCounterScope];
        var me = account.UserId;
        // The temporary token mode does not know the user; own messages must not collect.
        if (me.StartsWith(GraphExplorerTokenAuth.AccountPrefix, StringComparison.Ordinal))
            me = (await _graph.GetAsync("v1.0/me?$select=id", ["User.Read"], ct))["id"]?.GetValue<string>() ?? me;

        var chats = await _graph.GetAsync(
            "v1.0/me/chats?$expand=lastMessagePreview&$orderby=lastMessagePreview/createdDateTime desc&$top=" +
            GraphCollectorSettings.ChatScanLimit.ToString(CultureInfo.InvariantCulture),
            scopes, ct);

        var items = new List<CollectedRequest>();
        foreach (var chat in (chats["value"] as JsonArray ?? []).OfType<JsonObject>())
        {
            ct.ThrowIfCancellationRequested();
            var read = ParseGraphDate(NodeString(chat["viewpoint"]?["lastMessageReadDateTime"]))
                       ?? DateTimeOffset.MinValue;
            var latest = ParseGraphDate(NodeString(chat["lastMessagePreview"]?["createdDateTime"]));
            if (latest is null || latest <= read ||
                chat["viewpoint"]?["isHidden"]?.GetValue<bool>() == true ||
                NodeString(chat["id"]) is not { } chatId)
                continue;

            var messages = await _graph.GetAsync(
                $"v1.0/me/chats/{Uri.EscapeDataString(chatId)}/messages?$top=" +
                GraphCollectorSettings.MessagesPerChat.ToString(CultureInfo.InvariantCulture) +
                "&$orderby=createdDateTime desc",
                scopes, ct);

            foreach (var message in (messages["value"] as JsonArray ?? []).OfType<JsonObject>())
            {
                ct.ThrowIfCancellationRequested();
                if (NodeString(message["messageType"]) != "message" ||
                    message["deletedDateTime"] is not null ||
                    ParseGraphDate(NodeString(message["createdDateTime"])) is not { } created ||
                    created <= read ||
                    NodeString(message["from"]?["user"]?["id"]) == me)
                    continue;

                if (NodeString(message["id"]) is not { } messageId)
                    continue;

                // Chat messages carry no subject — the (tag-stripped) body is the only
                // human content; the preview line is the subject, the full text the body.
                var body = NodeString(message["body"]?["content"]);
                if (NodeString(message["body"]?["contentType"]) == "html")
                    body = StripHtmlTags(body);
                var preview = RequestText.OneLine(body);
                if (string.IsNullOrWhiteSpace(preview))
                    continue;

                items.Add(new CollectedRequest(
                    ExternalId: $"graph:chat:{chatId}:{messageId}",
                    Subject: TruncatePreview(preview),
                    Body: body?.Trim(),
                    SenderName: NodeString(message["from"]?["user"]?["displayName"])
                                ?? NodeString(message["from"]?["user"]?["id"]),
                    // Graph exposes no web link for chat messages — v1 leaves it null
                    // (the pipeline fills the gap honestly; the externalId is the key).
                    SourceUrl: null,
                    Timestamp: created,
                    SourceKind: "graph:chat",
                    Attachments: null)); // Teams attachments: v1 skips (class doc).
            }
        }

        _logger.LogDebug("graph collector: {Count} unread Teams chat message(s) collected", items.Count);
        return new CollectedRequests { Items = items };
    }

    // -- helpers ------------------------------------------------------------------------------------------------

    /// <summary>Reads a JSON node as a string when it IS one (numbers/objects → null —
    /// no exception; the counters' GetValue&lt;T&gt; pattern is for shapes Graph
    /// guarantees, this adapter also tolerates edited/corrupt answers).</summary>
    private static string? NodeString(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static DateTimeOffset? ParseGraphDate(string? raw) =>
        !string.IsNullOrWhiteSpace(raw) &&
        DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : null;

    private static string TruncatePreview(string preview) =>
        preview.Length <= 200 ? preview : preview[..197] + "...";

    /// <summary>Light v1 HTML strip for chat messages (tags → spaces, entities left
    /// as-is — readability, not fidelity; the body is a preview, not a render target).</summary>
    private static string? StripHtmlTags(string? html)
    {
        if (string.IsNullOrEmpty(html))
            return html;
        var sb = new StringBuilder(html.Length);
        var inTag = false;
        foreach (var ch in html)
        {
            if (ch == '<') { inTag = true; continue; }
            if (ch == '>') { inTag = false; sb.Append(' '); continue; }
            if (!inTag) sb.Append(ch);
        }
        return sb.ToString();
    }
}

/// <summary>
/// Config-gated FAKE for the graph collector (Phase 10E-b, §13 MockProvider
/// discipline + the <c>requests:e2e</c>/E2E-gate pattern): deterministic canned
/// Graph answers — 3 unread inbox mails (one with a small file attachment as the
/// attachment basis supply) + 1 unread Teams chat message (plus a self-message and
/// a pre-read message that must NOT collect) — served through a fake
/// <see cref="IM365Auth"/> + <see cref="HttpMessageHandler"/>. Nothing leaves the
/// machine, no sign-in needed, stable externalIds the harness can assert on.
///
/// <para>Wired ONLY when <c>requests:collectors:graphFake:enabled=true</c>
/// (<see cref="RequestOptions.GraphFakeEnabled"/>, Program.cs DI swaps the real
/// auth/client for these). DEFAULT OFF — production always uses the real
/// <see cref="M365Options"/>/<see cref="GraphClient"/>. Real Graph traffic is
/// verified on Windows (Phase 10/11 boundary); this seam exists for xUnit + the
/// EvaApiFactory host + the QA harness.</para>
/// </summary>
public static class GraphCollectorFake
{
    /// <summary>The fake token every fake call carries (never logged anywhere).</summary>
    public const string Token = "fake-collector-token";

    /// <summary>The fake signed-in user (no test-token prefix — the Teams self-lookup
    /// is skipped; the self-message in the canned data uses this id).</summary>
    public const string AccountId = "fake-user";

    /// <summary>Stable externalIds of the canned items (harness assertions).</summary>
    public const string MailFirstExternalId = "graph:inbox:msg-1001";
    public const string MailWithAttachmentExternalId = "graph:inbox:msg-1002";
    public const string MailThirdExternalId = "graph:inbox:msg-1003";
    public const string TeamsMessageExternalId = "graph:chat:19:fakechat1@thread.tacv2:19:msg_fake_1";

    /// <summary>The canned attachment (msg-1002) — name + decoded content.</summary>
    public const string AttachmentName = "invoice-4711.txt";
    public static readonly byte[] AttachmentContent =
        "Eva fake attachment — invoice 4711.\n"u8.ToArray();

    private static readonly string AttachmentBase64 = Convert.ToBase64String(AttachmentContent);

    /// <summary>A fake signed-in account (the collector's availability gate passes).</summary>
    public static M365Options FakeM365Options() => new(
        Enabled: true,
        TenantId: "fake.onmicrosoft.com",
        ClientId: Guid.Empty.ToString(),
        MailCounter: true,
        TeamsCounter: true);

    /// <summary>Fake auth: always supported, always signed in as <see cref="AccountId"/>.</summary>
    public sealed class Auth : IM365Auth
    {
        public bool Supported => true;
        public List<string> Scopes { get; } = [];

        public Task<M365Account?> GetAccountAsync(CancellationToken ct = default) =>
            Task.FromResult<M365Account?>(new M365Account(AccountId, "Fake Collector User"));

        public Task<string> GetTokenAsync(IReadOnlyList<string> scopes, CancellationToken ct = default)
        {
            Scopes.AddRange(scopes);
            return Task.FromResult(Token);
        }

        public Task SignInAsync(IReadOnlyList<string> scopes, CancellationToken ct = default) => Task.CompletedTask;
        public Task SignOutAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    /// <summary>
    /// The canned Graph answers, routed by URL (the M365Tests.FakeGraph pattern — but
    /// host-agnostic, since the DI seam constructs its own GraphClient). Records every
    /// call for assertions; answers are deterministic (no clock dependence). NOT sealed:
    /// tests subclass it to reroute individual endpoints (failure-path coverage —
    /// e.g. a 500 on the attachments list, a 401 everywhere).
    /// </summary>
    public class Handler : HttpMessageHandler
    {
        /// <summary>Every request path the collector called (unescaped, for assertions).</summary>
        public List<string> Calls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = Uri.UnescapeDataString(request.RequestUri!.PathAndQuery);
            Calls.Add(url);

            var (status, body) = Route(url, request);
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }

        private static (HttpStatusCode, string) Route(string url, HttpRequestMessage request)
        {
            if (request.Method != HttpMethod.Get)
                return (HttpStatusCode.MethodNotAllowed, """{"error":{"message":"fake: GET only"}}""");

            if (url.Contains("mailFolders/inbox/messages", StringComparison.Ordinal))
                return (HttpStatusCode.OK, MailListJson);

            var attachmentMarker = "/attachments";
            var attachmentIndex = url.IndexOf(attachmentMarker, StringComparison.Ordinal);
            if (attachmentIndex >= 0)
            {
                // …/messages/<id>/attachments — only msg-1002 carries one in v1.
                var before = url[..attachmentIndex];
                var messageId = before[(before.LastIndexOf('/') + 1)..];
                return messageId == "msg-1002"
                    ? (HttpStatusCode.OK, AttachmentListJson)
                    : (HttpStatusCode.OK, """{"value":[]}""");
            }

            if (url.Contains("/chats?", StringComparison.Ordinal) ||
                url.EndsWith("/chats", StringComparison.Ordinal))
                return (HttpStatusCode.OK, ChatListJson);

            if (url.Contains("/messages", StringComparison.Ordinal) && url.Contains("/chats/", StringComparison.Ordinal))
                return (HttpStatusCode.OK, ChatMessagesJson);

            if (url.Contains("me?", StringComparison.Ordinal) && url.Contains("$select=id", StringComparison.Ordinal))
                return (HttpStatusCode.OK, $$"""{"id":"{{AccountId}}"}""");

            return (HttpStatusCode.NotFound, """{"error":{"message":"fake: unknown route"}}""");
        }

        // -- canned data (stable externalIds; see the constants above) ------------------------------------

        private const string MailListJson = """
        {"value":[
          {"id":"msg-1003",
           "subject":"Team offsite photos",
           "bodyPreview":"Look at the photos from the offsite!",
           "from":{"emailAddress":{"name":"Carol Colleague","address":"carol@contoso.example"}},
           "receivedDateTime":"2026-12-24T07:45:00Z",
           "webLink":"https://localhost/mail/msg-1003",
           "internetMessageId":"<msg-1003@contoso.example>",
           "isRead":false},
          {"id":"msg-1002",
           "subject":"Invoice 4711 received",
           "bodyPreview":"The invoice for December is attached.",
           "from":{"emailAddress":{"name":"Billing Bot","address":"billing@contoso.example"}},
           "receivedDateTime":"2026-12-23T09:30:00Z",
           "webLink":"https://localhost/mail/msg-1002",
           "internetMessageId":"<msg-1002@contoso.example>",
           "isRead":false},
          {"id":"msg-1001",
           "subject":"Quarterly review prep",
           "bodyPreview":"Please review the Q1 numbers before Friday.",
           "body":{"contentType":"html","content":"<h2>Quarterly review</h2><p>Please review the <a href=\"https://localhost/numbers\">Q1 numbers</a> before Friday.</p><ul><li>Revenue</li><li>Costs</li></ul><div><div>From: Alice Manager<br>Sent: Friday, December 19, 2026 8:00 AM<br>To: Bob Colleague<br>Subject: Q1 prep<br><br>The old thread continues here.</div></div>"},
           "from":{"emailAddress":{"name":"Alice Manager","address":"alice@contoso.example"}},
           "receivedDateTime":"2026-12-23T08:15:00Z",
           "webLink":"https://localhost/mail/msg-1001",
           "internetMessageId":"<msg-1001@contoso.example>",
           "isRead":false}
        ]}
        """;

        private static readonly string AttachmentListJson = $$"""
        {"value":[
          {"@odata.type":"#microsoft.graph.fileAttachment",
           "name":"{{AttachmentName}}",
           "size":{{AttachmentContent.Length}},
           "contentBytes":"{{AttachmentBase64}}"}
        ]}
        """;

        private const string ChatListJson = """
        {"value":[
          {"id":"19:fakechat1@thread.tacv2",
           "viewpoint":{"lastMessageReadDateTime":"2026-12-23T00:00:00Z","isHidden":false},
           "lastMessagePreview":{"createdDateTime":"2026-12-24T08:05:00Z"}}
        ]}
        """;

        private const string ChatMessagesJson = """
        {"value":[
          {"id":"19:msg_fake_1",
           "messageType":"message",
           "createdDateTime":"2026-12-24T08:05:00Z",
           "from":{"user":{"id":"fake-other","displayName":"Dana Dev"}},
           "body":{"contentType":"text","content":"Hey — can you review the pipeline bug when you get a chance?"}},
          {"id":"19:msg_fake_self",
           "messageType":"message",
           "createdDateTime":"2026-12-24T08:06:00Z",
           "from":{"user":{"id":"fake-user","displayName":"Fake Collector User"}},
           "body":{"contentType":"text","content":"My own message — must not collect."}},
          {"id":"19:msg_fake_old",
           "messageType":"message",
           "createdDateTime":"2026-12-22T23:00:00Z",
           "from":{"user":{"id":"fake-other","displayName":"Dana Dev"}},
           "body":{"contentType":"text","content":"Before the read point — must not collect."}},
          {"id":"19:msg_fake_sys",
           "messageType":"systemEventMessage",
           "createdDateTime":"2026-12-24T08:07:00Z",
           "from":null,
           "body":{"contentType":"text","content":"System event — must not collect."}}
        ]}
        """;
    }

    /// <summary>
    /// Builds the fake <see cref="GraphClient"/> the DI seam (and tests) use: fake
    /// auth + canned handler, nothing leaves the machine.
    /// </summary>
    public static GraphClient CreateFakeGraphClient(Handler handler) =>
        new(new Auth(), handler);
}
