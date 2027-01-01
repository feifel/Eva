using System.Text;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Actions;
using Eva.Backend.Services.M365;
using Eva.Backend.Services.Requests;
using Eva.Backend.Services.Todos;
using Microsoft.Extensions.Logging;

namespace Eva.Tests;

/// <summary>
/// Execution-time body fallback (§6.8/§6.10): an EMPTY body-like skill field (schema
/// type <c>textarea</c>/<c>markdown</c>) resolves the sibling <c>request.md</c>'s
/// <c>## Body</c> section at execution time — in the executor's handler bridge, so
/// BOTH execution paths (the 03-scanner and the direct chat/reminder execution) get
/// it. Pins the contract: the fallback fires on empty/missing/whitespace-only values,
/// FILLED values ride the byte-identical payload path, the injected value survives the
/// handler's own validation (schema <c>maxLength</c> + per-handler body caps + the
/// whole-body exact fit for <c>teams.draft</c>), a missing/body-less request.md degrades
/// honestly (field stays empty + throttled warning), and every injection is audited as
/// an <c>action.body_resolved</c> log event. Hermetic rig style — no models, no
/// processes (§13).
/// </summary>
public sealed class RequestActionBodyFallbackTests : IDisposable
{
    private const string MailBody = "The full mail body.\n\nWith a second paragraph.";
    private readonly RequestTestRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private RequestExecutorService BuildExecutor(IActionHandler handler, CollectingLogger? logger = null) =>
        new(_rig.Store, _rig.Service, _rig.Discovery,
            new ActionHandlerRegistry([handler]),
            clock: () => _rig.Now, delay: (_, _) => Task.CompletedTask,
            logger: (ILogger<RequestExecutorService>?)logger);

    /// <summary>A request with <paramref name="body"/> + one proposed/approved action.</summary>
    private async Task<RequestRecord> ProposeAndApproveAsync(
        string skill, string payload, string? body = MailBody)
    {
        await _rig.Seeder.SeedDefaultsAsync(); // built-in skill contracts (idempotent)
        var record = await _rig.CreateAsync("Mails", "Document this", body);
        await _rig.Service.ProposeAsync("Mails", record.Id,
            [new ProposeActionInput(skill, "do it", payload)]);
        await _rig.Service.ApproveAsync("Mails", record.Id, null);
        return record;
    }

    /// <summary>Writes a test skill; <paramref name="fieldSchemaYaml"/> null = NO schema
    /// section (the free-form/payload-only shape — the fallback must stay silent).</summary>
    private async Task WriteSkillAsync(string name, string implementedBy, string? fieldSchemaYaml)
    {
        var schemaSection = fieldSchemaYaml is null
            ? string.Empty
            : "\n## Field schema\n```yaml\n" + fieldSchemaYaml + "\n```\n";
        await _rig.Vault.WriteRecordAsync($"skills/{name}/Skill.md", $"""
            ---
            name: {name}
            purpose: test skill for the body-fallback tests
            whenToUse: tests
            taskTypes: [*]
            implementedBy: {implementedBy}
            ---

            # Skill: {name}

            ## Input contract
            none

            ## Validation rules
            none

            ## Safety
            none
            {schemaSection}
            """, "skills: write body-fallback test skill");
    }

    // -- the fallback fires: empty / missing / whitespace-only -------------------------------

    [Fact]
    public async Task EmptyBodyField_ResolvesFromRequestMd_TodoEndToEnd_LogsEvent()
    {
        var record = await ProposeAndApproveAsync(
            "todo.create", "title: Follow up\nbody: \"\"");

        // The REAL todo.create handler through the rig's production registry.
        var completed = await _rig.Executor.ExecuteRequestAsync("Mails", record.Id);
        var diagAction = await _rig.Store.ReadActionAsync(record.DataPath, "action-01");
        Assert.True(completed.Status == RequestStatus.Completed,
            $"request status {completed.Status} — handler outcome: {diagAction?.Result}");

        var todos = await _rig.Facade.ListAsync(null, null, null, null, default);
        var todo = Assert.Single(todos);
        Assert.Equal(MailBody, todo.Body); // the request.md body IS the todo body

        // The audit trail: action.body_resolved (actor executor) with the field + the
        // UTF-8 byte count — and it rides BEFORE the terminal event.
        var log = await _rig.Store.ReadLogAsync(record.DataPath);
        var evt = Assert.Single(log, e => e.Event == "action.body_resolved");
        Assert.Equal("executor", evt.Actor);
        Assert.Equal("action-01", evt.Action);
        Assert.Equal($"field=body bytes={Encoding.UTF8.GetByteCount(MailBody)}", evt.Detail);
        Assert.True(log.ToList().FindIndex(e => e.Event == "action.body_resolved") <
                    log.ToList().FindIndex(e => e.Event == "action.executed"));

        // The persisted action file KEEPS the user's payload (the empty field) — the
        // resolution is execution-time only (single source: request.md, never stale).
        var action = await _rig.Store.ReadActionAsync(record.DataPath, "action-01");
        Assert.Contains("body: \"\"", action!.Payload, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MissingBodyKey_ResolvesFromRequestMd_HandlerReceivesIt_ActionFileUntouched()
    {
        await WriteSkillAsync("BodyCapture", ActionHandlerIds.WikiCreateEntry,
            """
            - key: "title"
              label: "Title"
              type: "text"
              required: true
            - key: "body"
              label: "Body"
              type: "markdown"
            """);
        var handler = new CapturingHandler(ActionHandlerIds.WikiCreateEntry);
        var executor = BuildExecutor(handler);

        // The payload carries NO body key at all ("missing" case).
        var record = await ProposeAndApproveAsync("BodyCapture", "title: Document this");
        await executor.ExecuteRequestAsync("Mails", record.Id);

        var last = handler.Last!;
        Assert.Equal(MailBody, last.Context!["body"]);
        // The bridged payload carries the resolved value (escaped flat-YAML form).
        Assert.Contains(RequestActionPayload.Line("body", MailBody), last.Body!,
            StringComparison.Ordinal);
        // …while the PERSISTED action file is untouched (no rewrite at execution).
        var action = await _rig.Store.ReadActionAsync(record.DataPath, "action-01");
        Assert.Equal("title: Document this", action!.Payload, ignoreCase: false);
    }

    [Fact]
    public async Task WhitespaceOnlyBodyField_Fires()
    {
        var handler = new CapturingHandler(ActionHandlerIds.WikiCreateEntry);
        await WriteSkillAsync("BodyCapture", ActionHandlerIds.WikiCreateEntry,
            """
            - key: "body"
              label: "Body"
              type: "markdown"
            """);
        var executor = BuildExecutor(handler);

        var record = await ProposeAndApproveAsync("BodyCapture", "body: \"   \"\ntitle: Doc");
        await executor.ExecuteRequestAsync("Mails", record.Id);

        Assert.Equal(MailBody, handler.Last!.Context!["body"]);
    }

    // -- a FILLED value is never overwritten (byte-identical payload path) ---------------------

    [Fact]
    public async Task FilledBodyField_RidesUntouched_ByteIdenticalPayload_NoLogEvent()
    {
        var handler = new CapturingHandler(ActionHandlerIds.WikiCreateEntry);
        await WriteSkillAsync("BodyCapture", ActionHandlerIds.WikiCreateEntry,
            """
            - key: "title"
              label: "Title"
              type: "text"
              required: true
            - key: "body"
              label: "Body"
              type: "markdown"
            """);
        var executor = BuildExecutor(handler);

        var record = await ProposeAndApproveAsync("BodyCapture",
            "title: Doc\nbody: the user's own text");
        await executor.ExecuteRequestAsync("Mails", record.Id);

        // The handler receives the user's value — NOT the request body.
        var last = handler.Last!;
        Assert.Equal("the user's own text", last.Context!["body"]);
        // …and the payload path is BYTE-IDENTICAL: the bridge handed over the exact
        // persisted payload (no rebuild, no re-quoting) when the fallback did not fire.
        var action = await _rig.Store.ReadActionAsync(record.DataPath, "action-01");
        Assert.Equal(action!.Payload, last.Body);
        // No injection → no audit event.
        var log = await _rig.Store.ReadLogAsync(record.DataPath);
        Assert.DoesNotContain(log, e => e.Event == "action.body_resolved");
    }

    // -- caps & honesty: the injected value survives the handler's own validation --------------

    [Fact]
    public async Task OversizeBody_SchemaMaxLength_TruncatedWithMarkerInsideTheLimit()
    {
        await WriteSkillAsync("BodyCapture", ActionHandlerIds.WikiCreateEntry,
            """
            - key: "body"
              label: "Body"
              type: "markdown"
              maxLength: 60
            """);
        var handler = new CapturingHandler(ActionHandlerIds.WikiCreateEntry);
        var executor = BuildExecutor(handler);

        var bigBody = new string('x', 5000);
        var record = await ProposeAndApproveAsync("BodyCapture", "body: \"\"", bigBody);
        await executor.ExecuteRequestAsync("Mails", record.Id);

        var injected = handler.Last!.Context!["body"];
        Assert.Equal(60, injected.Length); // inside the schema cap…
        Assert.EndsWith(RequestLimits.BodyTruncationMarker, injected, StringComparison.Ordinal); // …with the explicit marker
        Assert.StartsWith(new string('x', 40), injected, StringComparison.Ordinal);
        var log = await _rig.Store.ReadLogAsync(record.DataPath);
        var evt = Assert.Single(log, e => e.Event == "action.body_resolved");
        Assert.Contains("truncated", evt.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OversizeBody_HandlerBodyCap_TruncatedWithMarkerInsideTheLimit()
    {
        // todo.create's handler bounds its body at TodoLimits.MaxActionBodyLength (8 KB) —
        // the fallback must cap BELOW that so the handler never fails on the injection.
        await WriteSkillAsync("BodyCapture", ActionHandlerIds.TodoCreate,
            """
            - key: "body"
              label: "Body"
              type: "textarea"
            """);
        var handler = new CapturingHandler(ActionHandlerIds.TodoCreate);
        var executor = BuildExecutor(handler);

        var bigBody = new string('y', 20000);
        var record = await ProposeAndApproveAsync("BodyCapture", "body: \"\"", bigBody);
        await executor.ExecuteRequestAsync("Mails", record.Id);

        var injected = handler.Last!.Context!["body"];
        Assert.Equal(TodoLimits.MaxActionBodyLength, injected.Length);
        Assert.EndsWith(RequestLimits.BodyTruncationMarker, injected, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MissingRequestMd_FieldStaysEmpty_HonestOutcome_ThrottledWarning()
    {
        var handler = new CapturingHandler(ActionHandlerIds.WikiCreateEntry);
        await WriteSkillAsync("BodyCapture", ActionHandlerIds.WikiCreateEntry,
            """
            - key: "body"
              label: "Body"
              type: "markdown"
            """);
        var logger = new CollectingLogger();
        var executor = BuildExecutor(handler, logger);

        var record = await ProposeAndApproveAsync("BodyCapture", "body: \"\"");
        // Remove the sibling request.md (the action's own data folder).
        File.Delete(Path.Combine(_rig.Vault.Resolve(record.DataPath), "request.md"));

        // The action still executes — the field stays EMPTY, the handler's existing
        // behavior applies (never a crash).
        var completed = await executor.ExecuteRequestAsync("Mails", record.Id);
        Assert.Equal(RequestStatus.Completed, completed.Status);
        // The field stays EMPTY (the payload carried `body: ""` — it rides as-is).
        Assert.True(string.IsNullOrWhiteSpace(handler.Last!.Context!.GetValueOrDefault("body")));
        var log = await _rig.Store.ReadLogAsync(record.DataPath);
        Assert.DoesNotContain(log, e => e.Event == "action.body_resolved");

        // Throttle discipline (the RequestCollectorService.UnavailableLogInterval
        // precedent): a SECOND leg for the same action inside the interval stays quiet.
        var action = await _rig.Store.ReadActionAsync(record.DataPath, "action-01");
        await executor.ExecuteLegAsync(record, action!, CancellationToken.None);
        Assert.Single(logger.Entries, e =>
            e.Level == LogLevel.Warning &&
            e.Message.Contains("request.md carries no body", StringComparison.Ordinal));
    }

    [Fact]
    public async Task BodyLessRequestMd_FieldStaysEmpty_HonestOutcome()
    {
        var handler = new CapturingHandler(ActionHandlerIds.WikiCreateEntry);
        await WriteSkillAsync("BodyCapture", ActionHandlerIds.WikiCreateEntry,
            """
            - key: "body"
              label: "Body"
              type: "markdown"
            """);
        var logger = new CollectingLogger();
        var executor = BuildExecutor(handler, logger);

        // A request WITHOUT a description — request.md carries the "_(no description)_"
        // placeholder, which parses to null (nothing to resolve).
        var record = await ProposeAndApproveAsync("BodyCapture", "body: \"\"", body: null);
        await executor.ExecuteRequestAsync("Mails", record.Id);

        Assert.True(string.IsNullOrWhiteSpace(handler.Last!.Context!.GetValueOrDefault("body")));
        var log = await _rig.Store.ReadLogAsync(record.DataPath);
        Assert.DoesNotContain(log, e => e.Event == "action.body_resolved");
        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning && e.Message.Contains("request.md carries no body", StringComparison.Ordinal));
    }

    // -- the rule: schema TYPE marker (textarea/markdown), not a naming convention --------------

    [Fact]
    public async Task SingleLineTextFields_AreNotBodyLike_OnlyMarkdownTextareaFire()
    {
        await WriteSkillAsync("BodyCapture", ActionHandlerIds.WikiCreateEntry,
            """
            - key: "title"
              label: "Title"
              type: "text"
              required: true
            - key: "note"
              label: "Note"
              type: "text"
            - key: "body"
              label: "Body"
              type: "markdown"
            """);
        var handler = new CapturingHandler(ActionHandlerIds.WikiCreateEntry);
        var executor = BuildExecutor(handler);

        var record = await ProposeAndApproveAsync("BodyCapture",
            "title: Doc\nnote: \"\"\nbody: \"\"");
        await executor.ExecuteRequestAsync("Mails", record.Id);

        // The markdown field fired; the single-line text field stayed empty (the
        // payload's empty `note: ""` value rides untouched — never injected).
        Assert.Equal(MailBody, handler.Last!.Context!["body"]);
        Assert.True(string.IsNullOrWhiteSpace(handler.Last.Context.GetValueOrDefault("note")));
    }

    [Fact]
    public async Task SkillWithoutFieldSchema_StaysRaw_NoInjection()
    {
        await WriteSkillAsync("BodyCapture", ActionHandlerIds.WikiCreateEntry, fieldSchemaYaml: null);
        var handler = new CapturingHandler(ActionHandlerIds.WikiCreateEntry);
        var executor = BuildExecutor(handler);

        var record = await ProposeAndApproveAsync("BodyCapture", "title: Doc");
        await executor.ExecuteRequestAsync("Mails", record.Id);

        // No schema → no marker to trust → the payload rides raw (tolerant discipline).
        Assert.Null(handler.Last!.Context!.GetValueOrDefault("body"));
        var log = await _rig.Store.ReadLogAsync(record.DataPath);
        Assert.DoesNotContain(log, e => e.Event == "action.body_resolved");
    }

    // -- whole-body handlers: the exact fit (teams.draft validates proposal.Body itself) -------

    [Fact]
    public async Task TeamsDraft_OversizeBody_ExactFitsTheWholePayloadCap()
    {
        await WriteSkillAsync("TeamsCapture", ActionHandlerIds.TeamsDraft,
            """
            - key: "to"
              label: "To"
              type: "text"
              required: true
            - key: "text"
              label: "Text"
              type: "textarea"
              maxLength: 1000
            """);
        var handler = new CapturingHandler(ActionHandlerIds.TeamsDraft);
        var executor = BuildExecutor(handler);

        var bigBody = new string('z', 5000);
        var record = await ProposeAndApproveAsync("TeamsCapture", "to: \"a@contoso.example\"", bigBody);
        await executor.ExecuteRequestAsync("Mails", record.Id);

        // The handler checks proposal.Body.Trim() against MaxMessageLength — the bridge
        // feeds it the WHOLE payload, so the injected value must exact-fit the TOTAL:
        // never a validation failure the action would not have had.
        var last = handler.Last!;
        Assert.True(last.Body!.Trim().Length <= TeamsDraftActionHandler.MaxMessageLength,
            $"payload length {last.Body.Length} exceeds {TeamsDraftActionHandler.MaxMessageLength}");
        var text = last.Context!["text"];
        Assert.StartsWith(new string('z', 100), text, StringComparison.Ordinal);
        Assert.EndsWith(RequestLimits.BodyTruncationMarker, text, StringComparison.Ordinal);
        var log = await _rig.Store.ReadLogAsync(record.DataPath);
        Assert.Contains("truncated", Assert.Single(log, e => e.Event == "action.body_resolved").Detail,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task TeamsDraft_SmallBody_NoTruncation_FullValueRides()
    {
        await WriteSkillAsync("TeamsCapture", ActionHandlerIds.TeamsDraft,
            """
            - key: "to"
              label: "To"
              type: "text"
              required: true
            - key: "text"
              label: "Text"
              type: "textarea"
              maxLength: 1000
            """);
        var handler = new CapturingHandler(ActionHandlerIds.TeamsDraft);
        var executor = BuildExecutor(handler);

        var record = await ProposeAndApproveAsync("TeamsCapture", "to: \"a@contoso.example\"",
            "A short note to send.");
        await executor.ExecuteRequestAsync("Mails", record.Id);

        var last = handler.Last!;
        Assert.Equal("A short note to send.", last.Context!["text"]);
        Assert.True(last.Body!.Trim().Length <= TeamsDraftActionHandler.MaxMessageLength);
        var log = await _rig.Store.ReadLogAsync(record.DataPath);
        var evt = Assert.Single(log, e => e.Event == "action.body_resolved");
        Assert.DoesNotContain("truncated", evt.Detail, StringComparison.Ordinal);
    }

    // -- the DIRECT execution path (chat confirmation / reminder) gets the fallback too --------

    [Fact]
    public async Task DirectExecution_BookedOutcome_CarriesTheBodyResolvedEvent()
    {
        await _rig.Seeder.SeedDefaultsAsync();
        var record = await _rig.CreateAsync("Mails", "Follow up", MailBody);
        await _rig.Service.ProposeAsync("Mails", record.Id,
            [new ProposeActionInput("todo.create", "Follow up", "title: Follow up\nbody: \"\"")]);

        // The direct seam executes PROPOSED actions (the chat-confirmation path) —
        // the same bridge, the same fallback, booked through the gated pipeline seam.
        var direct = new RequestActionExecutionService(_rig.Store, _rig.Repository, _rig.Service,
            _rig.Executor);
        var result = await direct.ExecuteAsync("Mails", record.Id, "action-01");

        Assert.Equal(ActionExecutionStatus.Completed, result.Status);
        Assert.True(result.Success);
        var todos = await _rig.Facade.ListAsync(null, null, null, null, default);
        Assert.Equal(MailBody, Assert.Single(todos).Body);

        var log = await _rig.Store.ReadLogAsync(record.DataPath);
        var evt = Assert.Single(log, e => e.Event == "action.body_resolved");
        Assert.Equal("executor", evt.Actor);
        Assert.Equal("action-01", evt.Action);
        Assert.Equal($"field=body bytes={Encoding.UTF8.GetByteCount(MailBody)}", evt.Detail);
        Assert.True(log.ToList().FindIndex(e => e.Event == "action.body_resolved") <
                    log.ToList().FindIndex(e => e.Event == "action.executed"));
    }

    // -- several body-like fields: one audit event per injected field --------------------------

    [Fact]
    public async Task MultipleBodyLikeFields_EachInjected_EachAudited()
    {
        await WriteSkillAsync("BodyCapture", ActionHandlerIds.WikiCreateEntry,
            """
            - key: "body"
              label: "Body"
              type: "markdown"
            - key: "notes"
              label: "Notes"
              type: "textarea"
            """);
        var handler = new CapturingHandler(ActionHandlerIds.WikiCreateEntry);
        var executor = BuildExecutor(handler);

        var record = await ProposeAndApproveAsync("BodyCapture", "title: Doc");
        await executor.ExecuteRequestAsync("Mails", record.Id);

        var last = handler.Last!;
        Assert.Equal(MailBody, last.Context!["body"]);
        Assert.Equal(MailBody, last.Context["notes"]);
        var log = await _rig.Store.ReadLogAsync(record.DataPath);
        var events = log.Where(e => e.Event == "action.body_resolved").ToList();
        Assert.Equal(2, events.Count);
        Assert.Contains(events, e => e.Detail!.StartsWith("field=body bytes=", StringComparison.Ordinal));
        Assert.Contains(events, e => e.Detail!.StartsWith("field=notes bytes=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task JiraCreateIssue_OversizeBody_CappedAtTheRemoteDescriptionLimit()
    {
        // JIRA Cloud caps the description at 32,767 chars — the injected body must
        // never come close (review M1: cap-and-file; the handler caps its own body at
        // the SAME number, so neither a typed nor an injected body can 400 remotely).
        await WriteSkillAsync("JiraCapture", ActionHandlerIds.JiraCreateIssue,
            """
            - key: "body"
              label: "Body"
              type: "markdown"
            """);
        var handler = new CapturingHandler(ActionHandlerIds.JiraCreateIssue);
        var executor = BuildExecutor(handler);

        var bigBody = new string('j', 50000);
        var record = await ProposeAndApproveAsync("JiraCapture", "body: \"\"", bigBody);
        await executor.ExecuteRequestAsync("Mails", record.Id);

        var injected = handler.Last!.Context!["body"];
        Assert.Equal(JiraCreateIssueActionHandler.MaxBodyLength, injected.Length);
        Assert.EndsWith(RequestLimits.BodyTruncationMarker, injected, StringComparison.Ordinal);
        var log = await _rig.Store.ReadLogAsync(record.DataPath);
        Assert.Contains("truncated", Assert.Single(log, e => e.Event == "action.body_resolved").Detail,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task DuplicateBodyKeyLines_InjectionSkipped_HonestEmpty_NoEvent()
    {
        // A malformed payload carrying the key TWICE: the bridge's tolerant parse reads
        // the LAST match — injecting the FIRST would be silently ineffective and would
        // log a false audit event. The field stays empty (review m1).
        await WriteSkillAsync("BodyCapture", ActionHandlerIds.WikiCreateEntry,
            """
            - key: "body"
              label: "Body"
              type: "markdown"
            """);
        var handler = new CapturingHandler(ActionHandlerIds.WikiCreateEntry);
        var executor = BuildExecutor(handler);

        var record = await ProposeAndApproveAsync("BodyCapture", "body: \"\"\nbody: \"\"");
        await executor.ExecuteRequestAsync("Mails", record.Id);

        Assert.True(string.IsNullOrWhiteSpace(handler.Last!.Context!["body"]));
        var log = await _rig.Store.ReadLogAsync(record.DataPath);
        Assert.DoesNotContain(log, e => e.Event == "action.body_resolved");
    }

    [Fact]
    public async Task MixedFilledAndEmptyBodyFields_OnlyTheEmptyOnesFire()
    {
        await WriteSkillAsync("BodyCapture", ActionHandlerIds.WikiCreateEntry,
            """
            - key: "body"
              label: "Body"
              type: "markdown"
            - key: "notes"
              label: "Notes"
              type: "textarea"
            """);
        var handler = new CapturingHandler(ActionHandlerIds.WikiCreateEntry);
        var executor = BuildExecutor(handler);

        var record = await ProposeAndApproveAsync("BodyCapture", "body: \"user filled\"\nnotes: \"\"");
        await executor.ExecuteRequestAsync("Mails", record.Id);

        var last = handler.Last!;
        Assert.Equal("user filled", last.Context!["body"]); // filled rides untouched
        Assert.Equal(MailBody, last.Context["notes"]);      // empty resolves from request.md
        var log = await _rig.Store.ReadLogAsync(record.DataPath);
        var evt = Assert.Single(log, e => e.Event == "action.body_resolved"); // exactly one event
        Assert.StartsWith("field=notes", evt.Detail!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TeamsDraft_BaselineAloneExceedsCap_FitSkipped_FieldStaysEmpty()
    {
        // The whole-payload fit cannot succeed when the NON-body lines alone already
        // exceed the cap — the injection is skipped, the field stays empty, and the
        // handler's existing behavior applies (the action would have failed on length
        // anyway — the fallback never makes it worse; review n4's uncovered branch).
        await WriteSkillAsync("TeamsCapture", ActionHandlerIds.TeamsDraft,
            """
            - key: "to"
              label: "To"
              type: "text"
              required: true
            - key: "text"
              label: "Text"
              type: "textarea"
              maxLength: 1000
            """);
        var handler = new CapturingHandler(ActionHandlerIds.TeamsDraft);
        var executor = BuildExecutor(handler);

        var hugeTo = new string('t', 1500); // the `to` line alone exceeds the 1000 cap
        var record = await ProposeAndApproveAsync("TeamsCapture",
            $"to: \"{hugeTo}\"\ntext: \"\"", "short body");
        await executor.ExecuteRequestAsync("Mails", record.Id);

        Assert.True(string.IsNullOrWhiteSpace(handler.Last!.Context!["text"]));
        var log = await _rig.Store.ReadLogAsync(record.DataPath);
        Assert.DoesNotContain(log, e => e.Event == "action.body_resolved");
    }

    // -- test doubles -------------------------------------------------------------------------

    /// <summary>Records the LAST proposal the handler received — the precise
    /// handler-input surface the fallback shapes.</summary>
    private sealed class CapturingHandler : IActionHandler
    {
        public CapturingHandler(string id) => Id = id;

        public string Id { get; }
        public ActionProposal? Last { get; private set; }

        public Task<ActionOutcome> ExecuteAsync(ActionProposal proposal, CancellationToken ct = default)
        {
            Last = proposal;
            return Task.FromResult(new ActionOutcome(true, ResultText: "captured"));
        }
    }

    /// <summary>Minimal ILogger that records entries for log-once/throttle assertions.</summary>
    private sealed class CollectingLogger : ILogger<RequestExecutorService>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        private readonly object _gate = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_gate)
                Entries.Add((logLevel, formatter(state, exception)));
        }
    }
}
