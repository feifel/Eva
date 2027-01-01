using System.Globalization;
using System.Net;
using System.Text;
using Eva.Backend.Services.M365;
using Eva.Backend.Services.Requests;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Eva.Tests;

/// <summary>
/// Phase 10E-b — the graph collector adapter + the attachment write-out of the
/// collector service: the config-gated canned fake maps every field (mail + Teams),
/// the REQUIRED <c>settings.kind</c> gate (missing/invalid → logged skip), the
/// availability discipline (<see cref="GraphCollectorUnavailableException"/> → the
/// service's hourly/state-based log throttle — never poll-cadence spam, never a crash
/// — and the short-retry due-gate fix: retries after <c>UnavailableRetryDelay</c>,
/// never the full poll interval),
/// and the fake-seam END-TO-END through the real <see cref="RequestCollectorService"/>
/// (01-Requests pointers, .seen.json dedup, the inbound attachment landing in the
/// data folder + the request.md reference + the batched commit). Production code
/// paths (real vault, real pipeline) with the canned Graph seam — no models, no cloud
/// (§13 MockProvider discipline).
/// </summary>
public sealed class RequestGraphCollectorTests : IDisposable
{
    private readonly RequestTestRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private static TaskTypeConfig MailConfig => new("Mails", "graph", null,
        new Dictionary<string, string> { ["kind"] = "mail" });

    private static TaskTypeConfig TeamsConfig => new("Teams", "graph", null,
        new Dictionary<string, string> { ["kind"] = "teams" });

    private static GraphRequestCollector NewFakeGraphCollector(ILogger<GraphRequestCollector>? logger = null) =>
        new(GraphCollectorFake.FakeM365Options(), new GraphCollectorFake.Auth(),
            GraphCollectorFake.CreateFakeGraphClient(new GraphCollectorFake.Handler()), logger);

    // -- the full-body fetch ($select=body) + the failure discipline --------------------------------------

    [Fact]
    public async Task MailKind_SelectCarriesBody_ForTheFullBodyFetch()
    {
        // `body` rides the LIST query (Graph returns the full body inline — no
        // per-message extra call); bodyPreview STAYS selected (the fallback).
        var handler = new GraphCollectorFake.Handler();
        var collector = new GraphRequestCollector(GraphCollectorFake.FakeM365Options(),
            new GraphCollectorFake.Auth(), GraphCollectorFake.CreateFakeGraphClient(handler));

        await collector.CollectAsync(MailConfig);

        var query = InboxQuery(handler);
        Assert.NotNull(query);
        const string selectMarker = "$select=";
        var selectIndex = query!.IndexOf(selectMarker, StringComparison.Ordinal);
        Assert.True(selectIndex >= 0, $"no $select in the query: {query}");
        var rest = query[(selectIndex + selectMarker.Length)..];
        var amp = rest.IndexOf('&', StringComparison.Ordinal);
        var fields = (amp < 0 ? rest : rest[..amp]).Split(',', StringSplitOptions.None);
        Assert.Contains("body", fields);
        Assert.Contains("bodyPreview", fields);
    }

    [Fact]
    public async Task MailKind_ConversionFailure_KeepsPreview_AndWarnsOncePerPoll()
    {
        // Two html mails, both conversions fail (the test seam forces it — the real
        // converter does not throw on ordinary strings): BOTH keep their bodyPreview
        // and the poll logs exactly ONE warning (counted, never per item).
        var mailList = """
        {"value":[
          {"id":"msg-fail-1","subject":"First","bodyPreview":"preview one",
           "body":{"contentType":"html","content":"<p>one</p>"},"isRead":false},
          {"id":"msg-fail-2","subject":"Second","bodyPreview":"preview two",
           "body":{"contentType":"html","content":"<p>two</p>"},"isRead":false}
        ]}
        """;
        var spy = new LogSpy();
        var collector = new GraphRequestCollector(
            GraphCollectorFake.FakeM365Options(), new GraphCollectorFake.Auth(),
            new GraphClient(new GraphCollectorFake.Auth(),
                new CustomMailListHandler(mailList)),
            spy,
            mailBodyConverter: _ => throw new InvalidOperationException("converter exploded"));

        var result = await collector.CollectAsync(MailConfig);

        Assert.Equal(2, result.Items.Count);
        Assert.Equal("preview one", result.Items.Single(i => i.ExternalId == "graph:inbox:msg-fail-1").Body);
        Assert.Equal("preview two", result.Items.Single(i => i.ExternalId == "graph:inbox:msg-fail-2").Body);
        Assert.Single(spy.Warnings, w => w.Contains("could not be converted", StringComparison.Ordinal));
        Assert.Contains("2", spy.Warnings.Single(w => w.Contains("could not be converted", StringComparison.Ordinal)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task MailKind_ConversionSuccess_ProducesNoWarning()
    {
        // The healthy path: html bodies convert, NO warning at all.
        var mailList = """
        {"value":[
          {"id":"msg-ok","subject":"Ok","bodyPreview":"stub",
           "body":{"contentType":"html","content":"<p>full <strong>body</strong></p>"},"isRead":false}
        ]}
        """;
        var spy = new LogSpy();
        var collector = new GraphRequestCollector(
            GraphCollectorFake.FakeM365Options(), new GraphCollectorFake.Auth(),
            new GraphClient(new GraphCollectorFake.Auth(), new CustomMailListHandler(mailList)), spy);

        var result = await collector.CollectAsync(MailConfig);

        Assert.Contains("full **body**", result.Items.Single().Body, StringComparison.Ordinal);
        Assert.Empty(spy.Warnings);
    }

    // -- settings.kind parsing (REQUIRED discriminator, §6.10) ----------------------------------------

    [Theory]
    [InlineData("mail", true)]
    [InlineData("teams", true)]
    [InlineData(" MAIL ", true)] // trimmed + case-insensitive
    [InlineData("Teams", true)]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("calendar", false)]
    [InlineData("mail-attachment", false)]
    public void TryParseKind(string? raw, bool expectedParsed)
    {
        Assert.Equal(expectedParsed, GraphCollectorSettings.TryParseKind(raw, out _));
    }

    // -- canned mapping: mail (field-for-field) ----------------------------------------------------------

    [Fact]
    public async Task MailKind_MapsEveryCannedField()
    {
        var handler = new GraphCollectorFake.Handler();
        var collector = new GraphRequestCollector(GraphCollectorFake.FakeM365Options(),
            new GraphCollectorFake.Auth(), GraphCollectorFake.CreateFakeGraphClient(handler));

        var result = await collector.CollectAsync(MailConfig);

        Assert.Equal(3, result.Items.Count);

        var first = result.Items.Single(i => i.ExternalId == GraphCollectorFake.MailFirstExternalId);
        Assert.Equal("Quarterly review prep", first.Subject);
        // Full-body fetch (2027-01-01): the canned HTML body converts to Markdown —
        // heading, link and list survive; the Outlook quoted history (header block)
        // is stripped; no raw HTML leaks (the request view renders with HTML
        // disabled and would escape it into literal text).
        Assert.Contains("Quarterly review", first.Body, StringComparison.Ordinal);
        Assert.Contains("[Q1 numbers](https://localhost/numbers)", first.Body!, StringComparison.Ordinal);
        Assert.Contains("Revenue", first.Body!, StringComparison.Ordinal);
        Assert.DoesNotContain("Alice Manager", first.Body!, StringComparison.Ordinal);
        Assert.DoesNotContain("The old thread continues here.", first.Body!, StringComparison.Ordinal);
        Assert.DoesNotContain("<", first.Body!, StringComparison.Ordinal);
        Assert.Equal("Alice Manager <alice@contoso.example>", first.SenderName);
        Assert.Equal("https://localhost/mail/msg-1001", first.SourceUrl);
        Assert.Equal(new DateTimeOffset(2026, 12, 23, 8, 15, 0, TimeSpan.Zero), first.Timestamp);
        Assert.Equal("graph:mail", first.SourceKind);
        Assert.Null(first.Attachments); // no attachment on this message

        var withAttachment = result.Items.Single(
            i => i.ExternalId == GraphCollectorFake.MailWithAttachmentExternalId);
        Assert.Equal("Invoice 4711 received", withAttachment.Subject);
        // No `body` in the canned data → the bodyPreview fallback (today's behavior).
        Assert.Equal("The invoice for December is attached.", withAttachment.Body);
        var attachment = Assert.Single(withAttachment.Attachments!);
        Assert.Equal(GraphCollectorFake.AttachmentName, attachment.OriginalName);
        Assert.Equal(GraphCollectorFake.AttachmentContent, attachment.Content.ToArray());

        var third = result.Items.Single(i => i.ExternalId == GraphCollectorFake.MailThirdExternalId);
        Assert.Equal("Look at the photos from the offsite!", third.Body); // no body → preview fallback
        Assert.Equal("Carol Colleague <carol@contoso.example>", third.SenderName);
        Assert.Equal(new DateTimeOffset(2026, 12, 24, 7, 45, 0, TimeSpan.Zero), third.Timestamp);

        // The unread-inbox query ran once + the attachments endpoint per message.
        Assert.Single(handler.Calls, c => c.Contains("mailFolders/inbox/messages", StringComparison.Ordinal));
        Assert.Equal(3, handler.Calls.Count(c => c.Contains("/attachments", StringComparison.Ordinal)));
    }

    // -- canned mapping: Teams (self/old/system filtered) ---------------------------------------------------

    [Fact]
    public async Task TeamsKind_MapsTheCannedMessage_AndFiltersSelfOldAndSystem()
    {
        var collector = NewFakeGraphCollector();

        var result = await collector.CollectAsync(TeamsConfig);

        // The canned chat carries 4 messages — exactly ONE may collect (the unread
        // message from another user; self/pre-read/system-event are filtered).
        var item = Assert.Single(result.Items);
        Assert.Equal(GraphCollectorFake.TeamsMessageExternalId, item.ExternalId);
        Assert.Equal("Hey — can you review the pipeline bug when you get a chance?", item.Subject);
        Assert.Equal("Hey — can you review the pipeline bug when you get a chance?", item.Body);
        Assert.Equal("Dana Dev", item.SenderName);
        Assert.Null(item.SourceUrl); // Graph exposes no web link for chat messages (v1)
        Assert.Equal(new DateTimeOffset(2026, 12, 24, 8, 5, 0, TimeSpan.Zero), item.Timestamp);
        Assert.Equal("graph:chat", item.SourceKind);
        Assert.Null(item.Attachments); // Teams attachments: v1 skips (documented)
    }

    // -- the kind gate (missing/invalid → logged skip, system keeps running) -----------------------------

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("calendar")]
    [InlineData("mail-attachment")]
    public async Task Kind_MissingOrInvalid_LogsWarningAndSkips(string? kind)
    {
        var spy = new LogSpy();
        var collector = NewFakeGraphCollector(spy);
        var settings = kind is null
            ? new Dictionary<string, string>()
            : new Dictionary<string, string> { ["kind"] = kind };

        var result = await collector.CollectAsync(
            new TaskTypeConfig("Mails", "graph", null, settings));

        Assert.Empty(result.Items);
        Assert.Contains(spy.Warnings,
            w => w.Contains("settings.kind", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Kind_IsValidatedBeforeAvailability_TheGateOrderIsDocumented()
    {
        // An INVALID kind is a config problem (skip); a VALID kind with M365 off is an
        // availability problem (throw) — the order matters for the harness's
        // expectations (a misconfigured type never even reaches the M365 check).
        var disabled = new M365Options(Enabled: false);
        var collector = new GraphRequestCollector(disabled, new GraphCollectorFake.Auth(),
            GraphCollectorFake.CreateFakeGraphClient(new GraphCollectorFake.Handler()));

        var invalidKind = await collector.CollectAsync(new TaskTypeConfig(
            "Mails", "graph", null, new Dictionary<string, string> { ["kind"] = "nope" }));
        Assert.Empty(invalidKind.Items); // skip, no throw

        await Assert.ThrowsAsync<GraphCollectorUnavailableException>(
            () => collector.CollectAsync(MailConfig)); // valid kind → availability throw
    }

    // -- availability: the distinguishable exception --------------------------------------------------------

    [Fact]
    public async Task M365Disabled_ThrowsUnavailable()
    {
        var collector = new GraphRequestCollector(new M365Options(Enabled: false),
            new GraphCollectorFake.Auth(),
            GraphCollectorFake.CreateFakeGraphClient(new GraphCollectorFake.Handler()));

        var ex = await Assert.ThrowsAsync<GraphCollectorUnavailableException>(
            () => collector.CollectAsync(MailConfig));
        Assert.Contains("disabled", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task NotSignedIn_ThrowsUnavailable()
    {
        var collector = new GraphRequestCollector(GraphCollectorFake.FakeM365Options(),
            new SignedOutAuth(),
            GraphCollectorFake.CreateFakeGraphClient(new GraphCollectorFake.Handler()));

        var ex = await Assert.ThrowsAsync<GraphCollectorUnavailableException>(
            () => collector.CollectAsync(MailConfig));
        Assert.Contains("not signed in", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AuthRefusalMidCall_WrapsAsUnavailable()
    {
        // Sign-in/consent lost DURING a call (401) — GraphClient throws M365AuthException;
        // the adapter must wrap it (the service throttles that class, not raw exceptions).
        var collector = new GraphRequestCollector(GraphCollectorFake.FakeM365Options(),
            new GraphCollectorFake.Auth(),
            new GraphClient(new GraphCollectorFake.Auth(), new RefusingHandler()));

        await Assert.ThrowsAsync<GraphCollectorUnavailableException>(
            () => collector.CollectAsync(MailConfig));
    }

    [Fact]
    public async Task AttachmentListFailure_IsBestEffort_TheMailStillCollects()
    {
        // A broken attachments endpoint (5xx) must NOT strand the mail: it files
        // WITHOUT the attachments + a warning (contents never logged). An AUTH failure
        // is the exception — that propagates (tested above).
        var spy = new LogSpy();
        var collector = new GraphRequestCollector(GraphCollectorFake.FakeM365Options(),
            new GraphCollectorFake.Auth(),
            GraphCollectorFake.CreateFakeGraphClient(new BrokenAttachmentHandler()), spy);

        var result = await collector.CollectAsync(MailConfig);

        Assert.Equal(3, result.Items.Count);
        Assert.All(result.Items, i => Assert.Null(i.Attachments));
        Assert.Contains(spy.Warnings,
            w => w.Contains("could not be listed", StringComparison.Ordinal));
        Assert.DoesNotContain("contentBytes", string.Join('\n', spy.Warnings), StringComparison.Ordinal);
    }

    // -- the service's unavailable-log throttle (injected clock + logger spy) ------------------------------

    [Fact]
    public async Task Unavailable_ThrottledToHourlyPerType_NeverAtPollCadence_NeverCrashes()
    {
        await WriteConfigAsync("Mails",
            """{"taskType":"Mails","adapter":"graph","pollIntervalMinutes":10,"settings":{"kind":"mail"}}""");
        var spy = new LogSpy();
        var collector = new GraphRequestCollector(new M365Options(Enabled: false),
            new GraphCollectorFake.Auth(),
            GraphCollectorFake.CreateFakeGraphClient(new GraphCollectorFake.Handler()), spy);
        var service = new RequestCollectorService(_rig.Vault, _rig.Service,
            new RequestCollectorRegistry([collector]), _rig.Store, clock: () => _rig.Now, logger: spy);

        // First unavailability logs at once…
        var first = await service.CollectScanAsync();
        Assert.Equal(1, first.TypesPolled);
        Assert.Equal(0, first.Created);
        Assert.Single(spy.Warnings, w => w.Contains("unavailable", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(spy.Warnings,
            w => w.Contains("Microsoft 365 is disabled", StringComparison.Ordinal));

        // …every poll until an hour passes adds NOTHING (a 10-min cadence would spam
        // 6×/hour — the throttle is the 10E-b discipline).
        for (var tick = 0; tick < 5; tick++)
        {
            _rig.Now = _rig.Now.AddMinutes(10);
            var scan = await service.CollectScanAsync();
            Assert.Equal(1, scan.TypesPolled); // retried at the poll cadence…
            Assert.Equal(0, scan.Created);     // …nothing filed, nothing crashed
        }
        Assert.Single(spy.Warnings); // only the first unavailable warning so far

        // After the hour the state is re-announced (still no crash, nothing filed).
        _rig.Now = _rig.Now.AddMinutes(11); // 61 min since the first log
        var later = await service.CollectScanAsync();
        Assert.Equal(1, later.TypesPolled);
        Assert.Equal(0, later.Created);
        Assert.Equal(2, spy.Warnings.Count);
    }

    [Fact]
    public async Task Unavailable_RecoveryClearsTheThrottle_NextUnavailableLogsAtOnce()
    {
        await WriteConfigAsync("Mails",
            """{"taskType":"Mails","adapter":"graph","pollIntervalMinutes":10}""");
        var spy = new LogSpy();
        var adapter = new SwitchableGraphAdapter();
        var service = new RequestCollectorService(_rig.Vault, _rig.Service,
            new RequestCollectorRegistry([adapter]), _rig.Store, clock: () => _rig.Now, logger: spy);

        await service.CollectScanAsync(); // T0 — unavailable → log #1
        _rig.Now = _rig.Now.AddMinutes(10);
        await service.CollectScanAsync(); // unavailable — throttled, NO log
        Assert.Equal(1, CountUnavailableLogs(spy));

        adapter.Unavailable = false;
        _rig.Now = _rig.Now.AddMinutes(10); // past the poll interval — due again
        var recovered = await service.CollectScanAsync(); // success — state cleared
        Assert.Equal(1, recovered.Created);

        adapter.Unavailable = true;
        _rig.Now = _rig.Now.AddMinutes(10); // 30 min after log #1 — inside the hour…
        await service.CollectScanAsync();   // …but the recovery CLEARED it → logs at once
        Assert.Equal(2, CountUnavailableLogs(spy));
    }

    // -- unavailable short-retry (due-gate fix, 2027-01-01) --------------------------------------------------

    private RequestCollectorService NewCollectorService(
        IRequestCollector adapter, LogSpy? logger = null) =>
        new(_rig.Vault, _rig.Service,
            new RequestCollectorRegistry([adapter]), _rig.Store,
            clock: () => _rig.Now, logger: logger);

    [Fact]
    public async Task Unavailable_ShortRetry_NextAttemptAfterTheDelay_NotThePollInterval()
    {
        // The due-gate fix: the stamp set BEFORE the attempt used to hold an
        // unavailable type for the FULL poll interval — a RAM-only token pasted
        // 1 s after a scan waited up to 60 min. The unavailable catch now rolls
        // the stamp back: the next attempt lands UnavailableRetryDelay (60 s)
        // after the attempt, NOT after the 60-min poll interval.
        Assert.Equal(TimeSpan.FromSeconds(60), RequestCollectorService.UnavailableRetryDelay);

        await WriteConfigAsync("Mails",
            """{"taskType":"Mails","adapter":"graph","pollIntervalMinutes":60,"settings":{"kind":"mail"}}""");
        var spy = new LogSpy();
        var adapter = new SwitchableGraphAdapter(); // unavailable by default
        var service = NewCollectorService(adapter, spy);

        var first = await service.CollectScanAsync(); // T0 — unavailable → log #1
        Assert.Equal(1, first.TypesPolled);
        Assert.Equal(1, adapter.Polls);

        // 59 s later: inside the short retry delay → NOT due (the old code would
        // also not retry here — the fix shows at the 60 s boundary below).
        _rig.Now = _rig.Now.AddSeconds(59);
        var early = await service.CollectScanAsync();
        Assert.Equal(0, early.TypesPolled);
        Assert.Equal(1, adapter.Polls);

        // Exactly 60 s after the attempt: due again — the short retry, not the
        // 60-min poll. The hourly log throttle still holds (no second warning).
        _rig.Now = _rig.Now.AddSeconds(1);
        var retry = await service.CollectScanAsync();
        Assert.Equal(1, retry.TypesPolled);
        Assert.Equal(2, adapter.Polls);
        Assert.Equal(1, CountUnavailableLogs(spy));
    }

    [Fact]
    public async Task Unavailable_Recovery_PicksUpItems_AfterTheShortRetry_NotThePollInterval()
    {
        // The recovery the user experiences: paste the RAM-only token 5 s after the
        // failed scan → the next attempt (60 s after the attempt) collects AND files.
        await WriteConfigAsync("Mails",
            """{"taskType":"Mails","adapter":"graph","pollIntervalMinutes":60,"settings":{"kind":"mail"}}""");
        var adapter = new SwitchableGraphAdapter();
        var service = NewCollectorService(adapter);

        await service.CollectScanAsync(); // T0 — unavailable
        Assert.Equal(0, await CountRequestsAsync("Mails"));

        adapter.Unavailable = false; // the user pastes the token…
        _rig.Now = _rig.Now.AddSeconds(30); // …30 s later (inside the retry delay)

        var waiting = await service.CollectScanAsync();
        Assert.Equal(0, waiting.TypesPolled); // not due yet — no wasted attempt
        Assert.Equal(1, adapter.Polls);
        Assert.Equal(0, await CountRequestsAsync("Mails"));

        // T0+60 s: due → the item files (the old code waited until T0+60 min).
        _rig.Now = _rig.Now.AddSeconds(30);
        var recovered = await service.CollectScanAsync();
        Assert.Equal(1, recovered.TypesPolled);
        Assert.Equal(1, recovered.Created);
        Assert.Equal(1, await CountRequestsAsync("Mails"));
    }

    [Fact]
    public async Task Unavailable_RetryCadence_LogThrottleStaysHourly_CountsWarningsNotAttempts()
    {
        // The retry cadence is now 60 s — the hourly throttle must keep counting
        // WARNINGS, not attempts: 60 attempts inside one hour → exactly ONE warning.
        await WriteConfigAsync("Mails",
            """{"taskType":"Mails","adapter":"graph","pollIntervalMinutes":1,"settings":{"kind":"mail"}}""");
        var spy = new LogSpy();
        var adapter = new SwitchableGraphAdapter();
        var service = NewCollectorService(adapter, spy);

        await service.CollectScanAsync(); // T0 — log #1
        Assert.Equal(1, CountUnavailableLogs(spy));

        // 59 more attempts at the 60 s retry delay (the parser's 1-min floor == the
        // delay — the documented no-op edge): all unavailable, all throttled.
        for (var i = 0; i < 59; i++)
        {
            _rig.Now = _rig.Now.AddSeconds(60);
            await service.CollectScanAsync();
        }
        Assert.Equal(60, adapter.Polls);
        Assert.Equal(1, CountUnavailableLogs(spy)); // warnings, not attempts

        // One hour after log #1 the state is re-announced (T0+3600 s).
        _rig.Now = _rig.Now.AddSeconds(60);
        var later = await service.CollectScanAsync();
        Assert.Equal(1, later.TypesPolled);
        Assert.Equal(61, adapter.Polls);
        Assert.Equal(2, CountUnavailableLogs(spy));
    }

    [Fact]
    public async Task GenericAdapterFailure_KeepsThePollCadence_UnchangedContract()
    {
        // A GENERIC exception is not a user-restorable state — it keeps the FULL
        // poll interval (pins the unchanged contract; only the unavailable path
        // got the short retry).
        await WriteConfigAsync("Notes", """{"taskType":"Notes","adapter":"custom"}""");
        var spy = new LogSpy();
        var adapter = new AlwaysThrowingAdapter("custom",
            () => new InvalidOperationException("transient"));
        var service = NewCollectorService(adapter, spy);

        await service.CollectScanAsync(); // T0 — generic failure
        Assert.Equal(1, adapter.Polls);
        Assert.Contains(spy.Warnings,
            w => w.Contains("next cycle retries", StringComparison.Ordinal));

        // 59 s later: NOT due — the short retry does NOT apply to generic failures.
        _rig.Now = _rig.Now.AddSeconds(59);
        var early = await service.CollectScanAsync();
        Assert.Equal(0, early.TypesPolled);
        Assert.Equal(1, adapter.Polls);

        // 60 min after the attempt (T0+59 s + 59 min 01 s = exactly 60 min): due at
        // the poll cadence — the generic path waits the FULL interval.
        _rig.Now = _rig.Now.AddMinutes(59).AddSeconds(1);
        var retry = await service.CollectScanAsync();
        Assert.Equal(1, retry.TypesPolled);
        Assert.Equal(2, adapter.Polls);
    }

    [Fact]
    public async Task Scan_UnavailableGraphType_DoesNotSinkTheOtherTypes()
    {
        await WriteConfigAsync("Mails",
            """{"taskType":"Mails","adapter":"graph","settings":{"kind":"mail"}}""");
        await WriteConfigAsync("Notes", """{"taskType":"Notes","adapter":"custom"}""");
        var graph = new GraphRequestCollector(new M365Options(Enabled: false),
            new GraphCollectorFake.Auth(),
            GraphCollectorFake.CreateFakeGraphClient(new GraphCollectorFake.Handler()));
        var custom = new InlineCollector("custom",
            _ => new CollectedRequests { Items = [new CollectedRequest("custom:evt:1", "Notes work")] });
        var service = new RequestCollectorService(_rig.Vault, _rig.Service,
            new RequestCollectorRegistry([graph, custom]), _rig.Store, clock: () => _rig.Now);

        var summary = await service.CollectScanAsync();

        Assert.Equal(2, summary.TypesScanned);
        Assert.Equal(2, summary.TypesPolled);
        Assert.Equal(1, summary.Created); // the healthy type still files
        Assert.Equal(1, await CountRequestsAsync("Notes"));
        Assert.Equal(0, await CountRequestsAsync("Mails"));
    }

    // -- fake-seam END-TO-END through the real RequestCollectorService ------------------------------------

    [Fact]
    public async Task FakeSeam_EndToEnd_MailsFiled_PointersSeenIndexAttachmentAndBatchedCommit()
    {
        await WriteConfigAsync("Mails",
            """{"taskType":"Mails","adapter":"graph","pollIntervalMinutes":60,"settings":{"kind":"mail","maxAttachmentMb":"25"}}""");
        var service = new RequestCollectorService(_rig.Vault, _rig.Service,
            new RequestCollectorRegistry([NewFakeGraphCollector()]), _rig.Store, clock: () => _rig.Now);

        // -- first pass: everything files -----------------------------------------------------------------
        var first = await service.CollectScanAsync();
        Assert.Equal(1, first.TypesScanned);
        Assert.Equal(1, first.TypesPolled);
        Assert.Equal(3, first.ItemsCollected);
        Assert.Equal(3, first.Created);

        // 01-Requests pointers: one per filed request (the collector's backlog —
        // the pointer workflow lives under requests/<Type>/Workflow/<stage>/).
        var pointers = Directory.GetFiles(Path.Combine(
            _rig.Root, "requests", "Mails", "Workflow", RequestVaultStore.RequestedFolder));
        Assert.Equal(3, pointers.Length);

        // .seen.json: all three externalIds → valid request ids.
        var seen = await ReadSeenAsync("Mails");
        Assert.Equal(3, seen.Count);
        foreach (var externalId in new[]
                 {
                     GraphCollectorFake.MailFirstExternalId,
                     GraphCollectorFake.MailWithAttachmentExternalId,
                     GraphCollectorFake.MailThirdExternalId,
                 })
        {
            Assert.True(seen.ContainsKey(externalId));
            Assert.True(RequestIds.IsValid(seen[externalId].RequestId));
        }

        // The attachment request: the file lands in the data folder, byte-identical…
        var attachmentRequestId = seen[GraphCollectorFake.MailWithAttachmentExternalId].RequestId;
        var detail = await _rig.Service.GetAsync("Mails", attachmentRequestId, CancellationToken.None);
        Assert.NotNull(detail);
        var dataPath = detail!.Request.DataPath;
        var attachmentFile = Path.Combine(_rig.Root, dataPath, "attachments",
            GraphCollectorFake.AttachmentName);
        Assert.True(File.Exists(attachmentFile));
        Assert.Equal(GraphCollectorFake.AttachmentContent, await File.ReadAllBytesAsync(attachmentFile));

        // …and request.md references it relatively (self-contained folder, §6.10).
        var markdown = await File.ReadAllTextAsync(Path.Combine(_rig.Root, dataPath, "request.md"));
        Assert.Contains("## Attachments", markdown, StringComparison.Ordinal);
        Assert.Contains("- file: invoice-4711.txt — attachments/invoice-4711.txt",
            markdown, StringComparison.Ordinal);

        // ONE batched commit per request — "requests: attachments for <id>", never per file.
        var log = await _rig.Vault.Git.LogOnelineAsync(50);
        Assert.Contains(log, line => line.Contains(
            $"requests: attachments for {attachmentRequestId}", StringComparison.Ordinal));

        // -- second pass (past the poll interval): the SAME events — dedup, zero new ---------------------
        _rig.Now = _rig.Now.AddMinutes(61);
        var second = await service.CollectScanAsync();
        Assert.Equal(3, second.ItemsCollected); // the adapter reports them again…
        Assert.Equal(0, second.Created);        // …but dedup filters every one
        Assert.Equal(3, await CountRequestsAsync("Mails"));
        Assert.Equal(3, (await ReadSeenAsync("Mails")).Count);
    }

    [Fact]
    public async Task FakeSeam_TeamsKind_FilesTheCannedChatMessage()
    {
        await WriteConfigAsync("Teams",
            """{"taskType":"Teams","adapter":"graph","pollIntervalMinutes":10,"settings":{"kind":"teams","maxAttachmentMb":"25"}}""");
        var service = new RequestCollectorService(_rig.Vault, _rig.Service,
            new RequestCollectorRegistry([NewFakeGraphCollector()]), _rig.Store, clock: () => _rig.Now);

        var scan = await service.CollectScanAsync();

        Assert.Equal(1, scan.ItemsCollected); // self/old/system filtered by the adapter
        Assert.Equal(1, scan.Created);
        var row = Assert.Single(
            await _rig.Service.ListAsync("Teams", null, null, 0, 10, CancellationToken.None));
        Assert.Equal(GraphCollectorFake.TeamsMessageExternalId, row.ExternalId);

        var detail = await _rig.Service.GetAsync("Teams", row.Id, CancellationToken.None);
        Assert.NotNull(detail);
        Assert.Equal("Hey — can you review the pipeline bug when you get a chance?",
            detail!.Request.Subject);
        Assert.Equal(new[] { "Dana Dev" }, detail.Request.Participants); // sender → participants
        Assert.Equal("graph:chat", detail.Request.Source.Kind);
        Assert.Null(detail.Request.Source.Url);
    }

    // -- the config gate (RequestOptions bind) -----------------------------------------------------------------

    [Fact]
    public void GraphFake_BindsTheConfigGate()
    {
        var enabled = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["requests:collectors:graphFake:enabled"] = "true",
            })
            .Build();
        Assert.True(RequestOptions.Bind(enabled).GraphFakeEnabled);

        // DEFAULT OFF — an absent key never fakes (production stays real).
        Assert.False(RequestOptions.Bind(new ConfigurationBuilder().Build()).GraphFakeEnabled);

        // Only an explicit "true" enables it — "false"/garbage stay off.
        var disabled = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["requests:collectors:graphFake:enabled"] = "false",
            })
            .Build();
        Assert.False(RequestOptions.Bind(disabled).GraphFakeEnabled);

        var garbage = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["requests:collectors:graphFake:enabled"] = "yes-please",
            })
            .Build();
        Assert.False(RequestOptions.Bind(garbage).GraphFakeEnabled);
    }

    // -- settings.maxAgeDays: the MAIL received-date window (§6.10) --------------------------------------

    [Theory]
    [InlineData(null, 21, true)]   // missing → default, NOT an error (no warning)
    [InlineData("", 21, true)]     // blank → default, not an error
    [InlineData("0", 0, true)]     // 0 = unlimited
    [InlineData("7", 7, true)]
    [InlineData(" 21 ", 21, true)] // trimmed (the maxAttachmentMb precedent)
    [InlineData("365", 365, true)]
    [InlineData("abc", 21, false)] // unparseable → default + caller warning
    [InlineData("-3", 21, false)]  // negative → invalid → default + caller warning
    public void TryParseMaxAgeDays(string? raw, int expectedDays, bool expectedValid)
    {
        var settings = raw is null
            ? null
            : new Dictionary<string, string> { [GraphCollectorSettings.MaxAgeDaysKey] = raw };

        var valid = GraphCollectorSettings.TryParseMaxAgeDays(settings, out var days);

        Assert.Equal(expectedValid, valid);
        Assert.Equal(expectedDays, days);
    }

    /// <summary>The unread-inbox call's URL (the only call that carries the $filter).</summary>
    private static string? InboxQuery(GraphCollectorFake.Handler handler) =>
        handler.Calls.FirstOrDefault(
            c => c.Contains("mailFolders/inbox/messages", StringComparison.Ordinal));

    /// <summary>Extracts the cutoff after <c>receivedDateTime ge</c> from a query.</summary>
    private static string ExtractCutoff(string query)
    {
        const string marker = "receivedDateTime ge ";
        var index = query.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(index >= 0, $"no receivedDateTime window in the query: {query}");
        var rest = query[(index + marker.Length)..];
        var end = rest.IndexOf('&', StringComparison.Ordinal);
        return end < 0 ? rest : rest[..end];
    }

    /// <summary>Asserts the cutoff is (UTC now − days), truncation-tolerant (whole seconds).</summary>
    private static void AssertCutoffNear(DateTimeOffset before, DateTimeOffset after, DateTimeOffset cutoff, int days)
    {
        // The format truncates to whole seconds — the cutoff may sit up to 1 s before
        // the exact instant; the upper bound is the "after" snapshot.
        Assert.InRange(cutoff, before.AddDays(-days).AddSeconds(-1), after.AddDays(-days));
    }

    [Fact]
    public async Task MailKind_DefaultWindow_FiltersToTheLast21Days()
    {
        var handler = new GraphCollectorFake.Handler();
        var collector = new GraphRequestCollector(GraphCollectorFake.FakeM365Options(),
            new GraphCollectorFake.Auth(), GraphCollectorFake.CreateFakeGraphClient(handler));

        var before = DateTimeOffset.UtcNow;
        var result = await collector.CollectAsync(MailConfig); // no maxAgeDays setting
        var after = DateTimeOffset.UtcNow;

        Assert.Equal(3, result.Items.Count); // the canned data still maps
        var query = InboxQuery(handler);
        Assert.NotNull(query);
        var cutoff = DateTimeOffset.Parse(ExtractCutoff(query!), CultureInfo.InvariantCulture);
        AssertCutoffNear(before, after, cutoff, GraphCollectorSettings.DefaultMaxAgeDays);
    }

    [Fact]
    public async Task MailKind_CustomMaxAgeDays_IsReflectedInTheFilter()
    {
        var handler = new GraphCollectorFake.Handler();
        var collector = new GraphRequestCollector(GraphCollectorFake.FakeM365Options(),
            new GraphCollectorFake.Auth(), GraphCollectorFake.CreateFakeGraphClient(handler));
        var config = new TaskTypeConfig("Mails", "graph", null,
            new Dictionary<string, string> { ["kind"] = "mail", ["maxAgeDays"] = "7" });

        var before = DateTimeOffset.UtcNow;
        await collector.CollectAsync(config);
        var after = DateTimeOffset.UtcNow;

        var cutoff = DateTimeOffset.Parse(ExtractCutoff(InboxQuery(handler)!), CultureInfo.InvariantCulture);
        AssertCutoffNear(before, after, cutoff, 7);
    }

    [Fact]
    public async Task MailKind_ZeroMeansUnlimited_NoDateFilterInTheQuery()
    {
        var handler = new GraphCollectorFake.Handler();
        var collector = new GraphRequestCollector(GraphCollectorFake.FakeM365Options(),
            new GraphCollectorFake.Auth(), GraphCollectorFake.CreateFakeGraphClient(handler));
        var config = new TaskTypeConfig("Mails", "graph", null,
            new Dictionary<string, string> { ["kind"] = "mail", ["maxAgeDays"] = "0" });

        var result = await collector.CollectAsync(config);

        Assert.Equal(3, result.Items.Count);
        var query = InboxQuery(handler);
        Assert.NotNull(query);
        Assert.DoesNotContain("receivedDateTime ge", query, StringComparison.Ordinal);
        Assert.Contains("$filter=isRead eq false", query, StringComparison.Ordinal); // the base filter stays
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("-3")]
    public async Task MailKind_InvalidMaxAgeDays_DefaultsTo21_AndWarns(string raw)
    {
        ConfigWarningGate.ResetForTests(); // the warning is gate-throttled per task type
        var handler = new GraphCollectorFake.Handler();
        var spy = new LogSpy();
        var collector = new GraphRequestCollector(GraphCollectorFake.FakeM365Options(),
            new GraphCollectorFake.Auth(), GraphCollectorFake.CreateFakeGraphClient(handler), spy);
        var config = new TaskTypeConfig("Mails", "graph", null,
            new Dictionary<string, string> { ["kind"] = "mail", ["maxAgeDays"] = raw });

        var before = DateTimeOffset.UtcNow;
        await collector.CollectAsync(config);
        var after = DateTimeOffset.UtcNow;

        var cutoff = DateTimeOffset.Parse(ExtractCutoff(InboxQuery(handler)!), CultureInfo.InvariantCulture);
        AssertCutoffNear(before, after, cutoff, GraphCollectorSettings.DefaultMaxAgeDays);
        Assert.Contains(spy.Warnings, w => w.Contains("maxAgeDays", StringComparison.Ordinal));
    }

    [Fact]
    public async Task MailKind_InvalidMaxAgeDays_WarningIsThrottled_NotAtPollCadence()
    {
        // M1 (review): the invalid-value warning rides the ConfigWarningGate
        // discipline (the GitLab ageDays precedent) — once per task type + at most
        // hourly, NEVER at poll cadence. Three polls with the same bad config →
        // exactly one warning line.
        ConfigWarningGate.ResetForTests();
        var spy = new LogSpy();
        var collector = NewFakeGraphCollector(spy);
        var config = new TaskTypeConfig("Mails", "graph", null,
            new Dictionary<string, string> { ["kind"] = "mail", ["maxAgeDays"] = "abc" });

        await collector.CollectAsync(config);
        await collector.CollectAsync(config); // poll 2 — throttled
        await collector.CollectAsync(config); // poll 3 — throttled

        Assert.Single(spy.Warnings, w => w.Contains("maxAgeDays", StringComparison.Ordinal));
    }

    [Fact]
    public async Task MailKind_AbsurdMaxAgeDays_ClampsToThe100YearWindow_WithoutThrowing()
    {
        // N1 (review): the 36500-day clamp is load-bearing (DateTimeOffset.AddDays
        // would overflow on absurd values) — "40000" must file a cutoff ~100 years
        // back, NOT 40000 days (and must not throw).
        var handler = new GraphCollectorFake.Handler();
        var collector = new GraphRequestCollector(GraphCollectorFake.FakeM365Options(),
            new GraphCollectorFake.Auth(), GraphCollectorFake.CreateFakeGraphClient(handler));
        var config = new TaskTypeConfig("Mails", "graph", null,
            new Dictionary<string, string> { ["kind"] = "mail", ["maxAgeDays"] = "40000" });

        var before = DateTimeOffset.UtcNow;
        await collector.CollectAsync(config); // no throw
        var after = DateTimeOffset.UtcNow;

        var cutoff = DateTimeOffset.Parse(ExtractCutoff(InboxQuery(handler)!), CultureInfo.InvariantCulture);
        AssertCutoffNear(before, after, cutoff, 36_500);
    }

    [Fact]
    public async Task TeamsKind_IsUnaffected_NoDateFilterOnAnyChatQuery()
    {
        var handler = new GraphCollectorFake.Handler();
        var collector = new GraphRequestCollector(GraphCollectorFake.FakeM365Options(),
            new GraphCollectorFake.Auth(), GraphCollectorFake.CreateFakeGraphClient(handler));
        var config = new TaskTypeConfig("Teams", "graph", null,
            new Dictionary<string, string> { ["kind"] = "teams", ["maxAgeDays"] = "7" });

        var result = await collector.CollectAsync(config);

        var item = Assert.Single(result.Items); // the canned chat message still maps
        Assert.Equal(GraphCollectorFake.TeamsMessageExternalId, item.ExternalId);
        Assert.DoesNotContain(handler.Calls,
            c => c.Contains("receivedDateTime", StringComparison.Ordinal));
    }

    // -- helpers ------------------------------------------------------------------------------------------------

    private async Task WriteConfigAsync(string taskType, string json) =>
        await _rig.Vault.WriteRecordAsync(
            $"requests/{taskType}/config.json", json + "\n",
            commitMessage: "test: write collector config",
            expectedHash: null, commit: false, CancellationToken.None);

    private async Task<Dictionary<string, SeenEntry>> ReadSeenAsync(string taskType)
    {
        var raw = await _rig.Vault.ReadRecordAsync(RequestSeenIndex.FilePath(taskType), CancellationToken.None);
        Assert.NotNull(raw);
        var parsed = RequestSeenIndex.Parse(raw!);
        Assert.NotNull(parsed);
        return parsed!.ToDictionary(e => e.Key, e => e.Value, StringComparer.Ordinal);
    }

    private async Task<int> CountRequestsAsync(string taskType) =>
        (await _rig.Service.ListAsync(taskType, null, null, 0, 200, CancellationToken.None)).Count;

    private static int CountUnavailableLogs(LogSpy spy) =>
        spy.Warnings.Count(w => w.Contains("unavailable", StringComparison.OrdinalIgnoreCase));

    /// <summary>Collects warning-level log lines for the throttle assertions.</summary>
    private sealed class LogSpy : ILogger<GraphRequestCollector>, ILogger<RequestCollectorService>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning)
                Warnings.Add(formatter(state, exception));
        }
    }

    /// <summary>An auth that reports "no signed-in account" (the not-signed-in path).</summary>
    private sealed class SignedOutAuth : IM365Auth
    {
        public bool Supported => true;
        public Task<M365Account?> GetAccountAsync(CancellationToken ct = default) =>
            Task.FromResult<M365Account?>(null);
        public Task<string> GetTokenAsync(IReadOnlyList<string> scopes, CancellationToken ct = default) =>
            throw new M365AuthException("not signed in");
        public Task SignInAsync(IReadOnlyList<string> scopes, CancellationToken ct = default) =>
            Task.CompletedTask;
        public Task SignOutAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    /// <summary>Refuses EVERY call with 401 — sign-in/consent lost mid-call.</summary>
    private sealed class RefusingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent("""{"error":{"message":"sign-in lost"}}""",
                    Encoding.UTF8, "application/json"),
            });
    }

    /// <summary>Canned answers, but the attachments endpoint 500s (best-effort path).</summary>
    private sealed class BrokenAttachmentHandler : GraphCollectorFake.Handler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = Uri.UnescapeDataString(request.RequestUri!.PathAndQuery);
            if (url.Contains("/attachments", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
                {
                    Content = new StringContent("""{"error":{"message":"boom"}}""",
                        Encoding.UTF8, "application/json"),
                });
            return base.SendAsync(request, ct);
        }
    }

    /// <summary>Serves a CUSTOM mail-list JSON (the full-body-fetch fixtures need
    /// bodies the canned data does not carry) + empty attachment lists.</summary>
    private sealed class CustomMailListHandler(string mailListJson) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = Uri.UnescapeDataString(request.RequestUri!.PathAndQuery);
            var (status, body) = url.Contains("mailFolders/inbox/messages", StringComparison.Ordinal)
                ? (HttpStatusCode.OK, mailListJson)
                : url.Contains("/attachments", StringComparison.Ordinal)
                    ? (HttpStatusCode.OK, """{"value":[]}""")
                    : (HttpStatusCode.NotFound, """{"error":{"message":"unused route"}}""");
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }

    /// <summary>Graph adapter whose availability the test flips (throttle-recovery test).</summary>
    private sealed class SwitchableGraphAdapter : IRequestCollector
    {
        public string AdapterId => "graph";
        public bool Unavailable { get; set; } = true;
        public int Polls { get; private set; }

        public Task<CollectedRequests> CollectAsync(TaskTypeConfig config, CancellationToken ct = default)
        {
            Polls++;
            if (Unavailable)
                return Task.FromException<CollectedRequests>(
                    new GraphCollectorUnavailableException("fake: consent lost"));
            return Task.FromResult(new CollectedRequests
            {
                Items = [new CollectedRequest($"graph:inbox:evt-{Polls}", "Recovered")],
            });
        }
    }

    /// <summary>Adapter whose EVERY poll throws the same GENERIC failure — the
    /// poll-cadence contract test (the short retry applies ONLY to
    /// <see cref="CollectorUnavailableException"/>).</summary>
    private sealed class AlwaysThrowingAdapter(string adapterId, Func<Exception> factory)
        : IRequestCollector
    {
        public string AdapterId { get; } = adapterId;
        public int Polls { get; private set; }

        public Task<CollectedRequests> CollectAsync(TaskTypeConfig config, CancellationToken ct = default)
        {
            Polls++;
            return Task.FromException<CollectedRequests>(factory());
        }
    }

    /// <summary>Trivial fixed-output adapter (the "rest keeps running" test).</summary>
    private sealed class InlineCollector(string adapterId, Func<TaskTypeConfig, CollectedRequests> provider)
        : IRequestCollector
    {
        public string AdapterId { get; } = adapterId;

        public Task<CollectedRequests> CollectAsync(TaskTypeConfig config, CancellationToken ct = default) =>
            Task.FromResult(provider(config));
    }
}

/// <summary>
/// The graph fake's DI seam (Program.cs) through the REAL host fixture: with
/// <c>requests:collectors:graphFake:enabled=true</c> the host's <c>graph</c> collector
/// is the canned seam (xUnit/harness can drive the whole collector path without sign-in);
/// without it the REAL adapter stays wired (no canned data ever leaks into production
/// config). Shared hermetic host — collection "eva-api".
/// </summary>
[Collection("eva-api")]
public sealed class RequestGraphFakeDiTests(EvaApiFactory factory)
{
    [Fact]
    public async Task GraphFakeEnabled_DiWiresTheCannedCollector()
    {
        await using var host = factory.WithWebHostBuilder(b =>
            b.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["requests:collectors:graphFake:enabled"] = "true",
                })));

        var graph = Assert.Single(host.Services.GetServices<IRequestCollector>(),
            c => c.AdapterId == "graph");

        // The DI-built adapter answers through the canned seam — no sign-in, no
        // network, stable externalIds (the harness's assertion surface).
        var items = await graph.CollectAsync(new TaskTypeConfig("Mails", "graph", null,
            new Dictionary<string, string> { ["kind"] = "mail" }));

        Assert.Equal(3, items.Items.Count);
        Assert.Contains(items.Items,
            i => i.ExternalId == GraphCollectorFake.MailWithAttachmentExternalId);
        Assert.NotNull(items.Items
            .Single(i => i.ExternalId == GraphCollectorFake.MailWithAttachmentExternalId).Attachments);
    }

    [Fact]
    public async Task GraphFake_Disabled_KeepsTheRealAdapter_NoCannedDataLeaks()
    {
        await using var host = factory.WithWebHostBuilder(_ => { });

        var graph = Assert.Single(host.Services.GetServices<IRequestCollector>(),
            c => c.AdapterId == "graph");

        // Real adapter: M365 is OFF in the test env → the availability exception,
        // NEVER the canned data.
        await Assert.ThrowsAsync<GraphCollectorUnavailableException>(
            () => graph.CollectAsync(new TaskTypeConfig("Mails", "graph", null,
                new Dictionary<string, string> { ["kind"] = "mail" })));
    }
}
