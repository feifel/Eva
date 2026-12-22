using Eva.Backend.Abstractions;
using Eva.Backend.Services.Actions;
using Eva.Backend.Services.Todos;

namespace Eva.Tests;

/// <summary>
/// Action-handler registry + the five platform-independent v1 handlers (§6.8), run
/// against the full <see cref="TodoTestRig"/> action pipeline with in-memory platform
/// fakes — no processes, no models, no network (§13). Covers dispatch, the unknown-
/// handler discipline (failed outcome, never an exception), every handler's happy
/// path + validation failures, and the url.open scheme-rejection matrix (§9).
/// </summary>
public sealed class ActionHandlerTests : IDisposable
{
    private readonly TodoTestRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private static ActionProposal Proposal(
        string handlerId,
        string? title = null,
        string? body = null,
        IReadOnlyDictionary<string, string>? context = null,
        string id = "action-1") =>
        new(id, handlerId, title ?? string.Empty, body, context);

    private static IReadOnlyDictionary<string, string> Ctx(params (string Key, string Value)[] pairs) =>
        pairs.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);

    // -- registry dispatch -------------------------------------------------------------------

    [Fact]
    public async Task Registry_DispatchesToTheRegisteredHandler()
    {
        _rig.Clipboard.Outcome = new ActionOutcome(true, ResultText: "Copied!");

        var outcome = await _rig.Registry.ExecuteAsync(
            Proposal(ActionHandlerIds.TextCopy, title: "ignored", context: Ctx(("text", "hello"))));

        Assert.True(outcome.Success);
        Assert.Equal("Copied!", outcome.ResultText);
        Assert.Equal(["hello"], _rig.Clipboard.Copied);
    }

    [Fact]
    public async Task Registry_UnknownHandler_FailedOutcomeNeverThrows()
    {
        var outcome = await _rig.Registry.ExecuteAsync(
            Proposal("make.coffee", title: "brew"));

        Assert.False(outcome.Success);
        Assert.Contains("make.coffee", outcome.Error, StringComparison.Ordinal);
        Assert.Null(outcome.ResultText);
    }

    [Fact]
    public void Registry_ResolvesAllFiveV1Handlers_RejectsUnknown()
    {
        foreach (var id in new[]
                 {
                     ActionHandlerIds.TodoCreate, ActionHandlerIds.TodoScheduleReminder,
                     ActionHandlerIds.WikiCreateEntry, ActionHandlerIds.TextCopy,
                     ActionHandlerIds.UrlOpen,
                 })
        {
            Assert.True(_rig.Registry.TryResolve(id, out var handler), $"{id} must resolve");
            Assert.Equal(id, handler.Id);
        }

        Assert.False(_rig.Registry.TryResolve("jira.create_issue", out _)); // v2 — not in v1
        Assert.False(_rig.Registry.TryResolve("", out _));
        Assert.False(_rig.Registry.TryResolve("   ", out _));
    }

    [Fact]
    public async Task Registry_HandlerException_FailedOutcomeNeverEscapes()
    {
        var registry = new ActionHandlerRegistry([new ThrowingHandler()]);

        var outcome = await registry.ExecuteAsync(Proposal("boom", title: "x"));

        Assert.False(outcome.Success);
        Assert.NotNull(outcome.Error);
    }

    private sealed class ThrowingHandler : IActionHandler
    {
        public string Id => "boom";
        public Task<ActionOutcome> ExecuteAsync(ActionProposal proposal, CancellationToken ct = default) =>
            throw new InvalidOperationException("handler exploded");
    }

    // -- todo.create -------------------------------------------------------------------------

    [Fact]
    public async Task TodoCreate_CreatesTodo_WithProposalHookAttached()
    {
        // The stub LLM answers "{}" → parser rejects → deterministic fallback proposal
        // (no due date → text.copy). The create handler must still succeed and the new
        // todo must carry its own proposals (§5.5).
        var outcome = await _rig.Registry.ExecuteAsync(Proposal(
            ActionHandlerIds.TodoCreate,
            context: Ctx(("title", "Write the report"), ("body", "Q1 numbers"), ("project", "Eva"))));

        Assert.True(outcome.Success);
        Assert.Contains("Todo created:", outcome.ResultText, StringComparison.Ordinal);

        var todos = await _rig.Service.ListAsync(null, null, "Eva", null, default);
        var created = Assert.Single(todos);
        Assert.Equal("Write the report", created.Title);
        Assert.Equal("Q1 numbers", created.Body);

        // §5.5: every todo shows ≥1 proposed next action — the create handler's
        // best-effort proposal pass attached the fallback.
        var proposal = Assert.Single(created.Actions);
        Assert.Equal(TodoActionStatus.Pending, proposal.Status);
        Assert.Equal(ActionHandlerIds.TextCopy, proposal.HandlerId);
    }

    [Fact]
    public async Task TodoCreate_ExtendsExistingTodo_WhenTodoIdInContext()
    {
        var existing = await _rig.Service.CreateAsync(new TodoCreateInput("Original"));

        var outcome = await _rig.Registry.ExecuteAsync(Proposal(
            ActionHandlerIds.TodoCreate,
            context: Ctx(("todoId", existing.Id), ("body", "extra detail"))));

        Assert.True(outcome.Success);
        Assert.Contains("Todo extended:", outcome.ResultText, StringComparison.Ordinal);

        var updated = await _rig.Service.GetAsync(existing.Id);
        Assert.NotNull(updated);
        Assert.Contains("Original", updated!.Title, StringComparison.Ordinal);
        Assert.Contains("extra detail", updated.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TodoCreate_UnknownTodoId_FailedOutcome()
    {
        var outcome = await _rig.Registry.ExecuteAsync(Proposal(
            ActionHandlerIds.TodoCreate,
            context: Ctx(("todoId", "does-not-exist"), ("body", "x"))));

        Assert.False(outcome.Success);
        Assert.Contains("not found", outcome.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TodoCreate_MissingTitle_FailedOutcome()
    {
        var outcome = await _rig.Registry.ExecuteAsync(Proposal(ActionHandlerIds.TodoCreate));

        Assert.False(outcome.Success);
        Assert.Contains("title", outcome.Error, StringComparison.OrdinalIgnoreCase);
    }

    // -- todo.schedule_reminder ----------------------------------------------------------------

    [Fact]
    public async Task TodoReminder_ValidDueAt_SuccessReminderRecorded()
    {
        var outcome = await _rig.Registry.ExecuteAsync(Proposal(
            ActionHandlerIds.TodoScheduleReminder,
            title: "Remind me",
            context: Ctx(("dueAt", "2030-01-02T09:00:00Z"))));

        Assert.True(outcome.Success);
        Assert.NotNull(outcome.ResultText);
    }

    [Fact]
    public async Task TodoReminder_MissingOrInvalidDueAt_FailedOutcome()
    {
        var missing = await _rig.Registry.ExecuteAsync(
            Proposal(ActionHandlerIds.TodoScheduleReminder, title: "x"));
        Assert.False(missing.Success);

        var invalid = await _rig.Registry.ExecuteAsync(Proposal(
            ActionHandlerIds.TodoScheduleReminder,
            title: "x",
            context: Ctx(("dueAt", "sometime tomorrow-ish"))));
        Assert.False(invalid.Success);
    }

    // -- wiki.create_entry ----------------------------------------------------------------------

    [Fact]
    public async Task WikiInbox_WritesPendingProposalFile_InsideInboxOnly()
    {
        var outcome = await _rig.Registry.ExecuteAsync(Proposal(
            ActionHandlerIds.WikiCreateEntry,
            title: "Phase 5 decisions",
            body: "What we decided and why.",
            context: Ctx(("tags", "phase5, decisions"), ("source", "chat")),
            id: "wiki-proposal-0001"));

        Assert.True(outcome.Success);

        // The file lives under wiki/inbox/ ONLY — accepted wiki paths untouched.
        var inboxDir = Path.Combine(_rig.Root, "wiki", "inbox");
        Assert.True(Directory.Exists(inboxDir));
        var file = Assert.Single(Directory.GetFiles(inboxDir, "*.md"));
        Assert.Contains("phase-5-decisions", Path.GetFileName(file), StringComparison.Ordinal);

        // Frontmatter: proposal-grade, status PENDING (Phase 6 owns approval), source
        // and tags carried through. Nothing was written outside the inbox.
        var content = await _rig.Vault.ReadRecordAsync("wiki/inbox/" + Path.GetFileName(file));
        Assert.NotNull(content);
        Assert.StartsWith("---\n", content, StringComparison.Ordinal);
        Assert.Contains("status: pending", content!, StringComparison.Ordinal);
        Assert.Contains("title: \"Phase 5 decisions\"", content!, StringComparison.Ordinal);
        Assert.Contains("source: \"chat\"", content!, StringComparison.Ordinal);
        Assert.Contains("What we decided and why.", content!, StringComparison.Ordinal);

        var wikiRoot = Path.Combine(_rig.Root, "wiki");
        Assert.Equal(
            Directory.GetFiles(inboxDir, "*.md").Length,
            Directory.GetFiles(wikiRoot, "*.md", SearchOption.AllDirectories).Length);
    }

    [Fact]
    public async Task WikiInbox_MissingTitle_FailedOutcome()
    {
        var outcome = await _rig.Registry.ExecuteAsync(Proposal(ActionHandlerIds.WikiCreateEntry));

        Assert.False(outcome.Success);
        Assert.Contains("title", outcome.Error, StringComparison.OrdinalIgnoreCase);
    }

    // -- text.copy ------------------------------------------------------------------------------

    [Theory]
    [InlineData("context", "from-context")]
    [InlineData("body", "from-body")]
    [InlineData("title", "from-title")]
    public async Task TextCopy_PicksText_ContextThenBodyThenTitle(string source, string expected)
    {
        var proposal = source switch
        {
            "context" => Proposal(ActionHandlerIds.TextCopy, title: "t", context: Ctx(("text", expected))),
            "body" => Proposal(ActionHandlerIds.TextCopy, title: "t", body: expected),
            _ => Proposal(ActionHandlerIds.TextCopy, title: expected),
        };

        var outcome = await _rig.Registry.ExecuteAsync(proposal);

        Assert.True(outcome.Success);
        Assert.Equal([expected], _rig.Clipboard.Copied);
    }

    [Fact]
    public async Task TextCopy_NothingToCopy_FailedOutcome()
    {
        var outcome = await _rig.Registry.ExecuteAsync(Proposal(ActionHandlerIds.TextCopy));

        Assert.False(outcome.Success);
        Assert.Empty(_rig.Clipboard.Copied);
    }

    // -- url.open (§9 scheme matrix) --------------------------------------------------------------

    [Theory]
    [InlineData("https://example.com/path?a=1")]
    [InlineData("http://localhost:5080/")]
    [InlineData("HTTPS://EXAMPLE.COM/")] // case-insensitive scheme
    public async Task UrlOpen_HttpsAndHttp_AreOpened(string url)
    {
        var outcome = await _rig.Registry.ExecuteAsync(Proposal(
            ActionHandlerIds.UrlOpen, context: Ctx(("url", url))));

        Assert.True(outcome.Success);
        Assert.Equal([url], _rig.UrlOpener.Opened);
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("file:///etc/passwd")]
    [InlineData("data:text/html,<script>alert(1)</script>")]
    [InlineData("ftp://example.com/x")]
    [InlineData("ms-msdt:/id")]
    [InlineData("not a url at all")]
    [InlineData("")]
    public async Task UrlOpen_NonHttpSchemes_AreRejectedBeforeTheOpener(string url)
    {
        var outcome = await _rig.Registry.ExecuteAsync(Proposal(
            ActionHandlerIds.UrlOpen, context: Ctx(("url", url))));

        Assert.False(outcome.Success);
        Assert.NotNull(outcome.Error);
        Assert.Empty(_rig.UrlOpener.Opened); // the opener is NEVER reached
    }

    [Fact]
    public async Task UrlOpen_FallsBackToBody_WhenNoContextUrl()
    {
        var outcome = await _rig.Registry.ExecuteAsync(Proposal(
            ActionHandlerIds.UrlOpen, body: "https://fallback.example/"));

        Assert.True(outcome.Success);
        Assert.Equal(["https://fallback.example/"], _rig.UrlOpener.Opened);
    }

    [Fact]
    public async Task UrlOpen_NoUrlAtAll_FailedOutcome()
    {
        var outcome = await _rig.Registry.ExecuteAsync(Proposal(ActionHandlerIds.UrlOpen));

        Assert.False(outcome.Success);
        Assert.Empty(_rig.UrlOpener.Opened);
    }
}