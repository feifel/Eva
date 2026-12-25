using System.Text;
using System.Text.Json;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Actions;
using Eva.Backend.Services.Chat;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Todos;
using Eva.Backend.Services.Vision;

namespace Eva.Tests;

/// <summary>
/// The chat confirmation path (§5.5 "ok, please do this"): the phrase matcher
/// (config-bound, EN+DE, punctuation-tolerant) and the ChatService intercept —
/// bound actions execute through the SAME single-flight path as the API and the
/// outcome is persisted like any turn; unbound confirmations NEVER execute and get
/// a deterministic clarification. No LLM call happens on either path (§13).
/// </summary>
public sealed class ChatConfirmationTests : IDisposable
{
    private readonly TodoTestRig _rig = new();
    private readonly ConversationStore _store;

    public ChatConfirmationTests()
    {
        _store = new ConversationStore(new ConversationRepository(_rig.Cache), _rig.Vault);
    }

    public void Dispose() => _rig.Dispose();

    /// <summary>A provider that records calls and answers with an echo — the
    /// confirmation tests assert it is NEVER called (no LLM on this path).</summary>
    private sealed class CountingProvider : ILlmProvider
    {
        public int Calls { get; private set; }

        public LlmProviderInfo Info { get; } = new(
            "counting", "Counting", ["c-1"], SupportsStreaming: true, SupportsVision: false, IsLocal: true);

        public Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken ct = default)
        {
            Calls++;
            var last = request.Messages.LastOrDefault()?.Content ?? string.Empty;
            return Task.FromResult(new LlmResponse($"echo: {last}", Info.Id, "c-1", "stop", DateTimeOffset.UtcNow));
        }

        public async IAsyncEnumerable<LlmChunk> StreamAsync(
            LlmRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            Calls++;
            var last = request.Messages.LastOrDefault()?.Content ?? string.Empty;
            yield return new LlmChunk($"echo: {last}", IsFinal: true, FinishReason: "stop");
            await Task.Yield();
        }
    }

    private ChatService CreateService(CountingProvider provider, TodosOptions? options = null) =>
        new(provider, _store, _rig.Hub, new MockVisionProvider(available: false),
            options ?? new TodosOptions(), _rig.Repository, _rig.Execution,
            // Wave 5a: the ToDo request actions are the live binding source — the
            // chat confirmation resolves them through the direct execution seam.
            requestActionExecution: _rig.RequestExecution);

    private static async Task<List<ChatStreamEvent>> CollectAsync(ChatService service, ChatTurn turn)
    {
        var events = new List<ChatStreamEvent>();
        await foreach (var evt in service.StreamTurnAsync(turn))
            events.Add(evt);
        return events;
    }

    // -- phrase matcher units -------------------------------------------------------------------

    [Theory]
    [InlineData("ok, please do this")]
    [InlineData("OK, PLEASE DO THIS")]
    [InlineData("  ok, please do this!  ")]
    [InlineData("ok please do this")]          // punctuation-tolerant
    [InlineData("ok, please-do-this")]
    [InlineData("ok, bitte mach das")]
    [InlineData("bitte mach das")]
    [InlineData("BITTE MACH DAS.")]
    public void Confirmation_MatchesConfiguredPhrases(string text) =>
        Assert.True(ChatConfirmation.IsConfirmation(text, TodosOptions.DefaultConfirmationPhrases));

    [Theory]
    [InlineData("ok, please do that")]     // different verb
    [InlineData("please do this")]         // missing "ok"
    [InlineData("not ok, please do this")] // prefix noise — exact match only
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void Confirmation_RejectsNonPhrases(string? text) =>
        Assert.False(ChatConfirmation.IsConfirmation(text, TodosOptions.DefaultConfirmationPhrases));

    [Fact]
    public void Confirmation_EmptyPhraseList_NeverConfirms() =>
        Assert.False(ChatConfirmation.IsConfirmation("ok, please do this", []));

    [Fact]
    public void Confirmation_CustomPhraseList_IsConfigBound()
    {
        var custom = new TodosOptions { ConfirmationPhrases = ["mach mal"] };

        Assert.True(ChatConfirmation.IsConfirmation("Mach mal!", custom.ConfirmationPhrases));
        Assert.False(ChatConfirmation.IsConfirmation(
            "ok, please do this", custom.ConfirmationPhrases)); // default phrases replaced
    }

    // -- bound confirmation executes + persists ---------------------------------------------------

    [Fact]
    public async Task Confirmation_BoundAction_ExecutesAndPersistsOutcome_NoLlmCall()
    {
        var provider = new CountingProvider();
        var service = CreateService(provider);

        // Turn 1: create the conversation (normal LLM path — the echo).
        var first = await CollectAsync(service, new ChatTurn("hello"));
        var conversationId = first[0].ConversationId!;

        // Attach a pending action BOUND to this conversation.
        var todo = await _rig.Service.CreateAsync(new TodoCreateInput("Confirm me"));
        var updated = await _rig.Service.AddActionAsync(todo.Id, new NewTodoAction(
            ActionHandlerIds.TextCopy, Title: "Copy the thing",
            Context: TodoActionContext.Serialize(
                new Dictionary<string, string> { ["text"] = "the thing" }),
            ConversationId: conversationId));
        var actionId = Assert.Single(updated!.Actions).Id;

        var callsBefore = provider.Calls;

        // Turn 2: the confirmation — executes the bound action, streams the outcome.
        var events = await CollectAsync(service, new ChatTurn("ok, please do this", conversationId));

        Assert.Equal(provider.Calls, callsBefore); // NO LLM call on the confirmation path

        var answer = string.Join("", events.Where(e => e.Kind == "token").Select(e => e.Text));
        Assert.Contains("Done", answer, StringComparison.Ordinal);
        Assert.Contains("Copy the thing", answer, StringComparison.Ordinal);
        Assert.Single(events, e => e.Kind == "done");
        Assert.DoesNotContain(events, e => e.Kind == "error");

        // The action left pending — executed, outcome logged.
        var after = await _rig.Service.GetAsync(todo.Id);
        var action = after!.Actions.Single(a => a.Id == actionId);
        Assert.Equal(TodoActionStatus.Executed, action.Status);
        Assert.NotNull(action.OutcomeText);

        // The outcome is persisted like any assistant message (turn committed). Parse
        // the JSON (the vault escapes non-ASCII, e.g. the em-dash, as \u2014 — searching
        // the raw text for a literal em-dash would be fragile).
        var vaultJson = await _rig.Vault.ReadRecordAsync(ConversationStore.VaultPath(conversationId));
        Assert.NotNull(vaultJson);
        using var doc = JsonDocument.Parse(vaultJson!);
        var assistantContent = doc.RootElement.GetProperty("messages").EnumerateArray()
            .Where(m => m.GetProperty("role").GetString() == "assistant")
            .Last().GetProperty("content").GetString();
        Assert.Contains("Done", assistantContent, StringComparison.Ordinal);
        Assert.Contains("Copy the thing", assistantContent, StringComparison.Ordinal);

        // The turn was COMMITTED (AppendAssistantMessageAsync commits) — no conversation
        // file left dirty. (The rig keeps its SQLite cache inside the vault root, so the
        // cache's transient WAL/SHM files legitimately show as modified — ignore them.)
        var porcelain = await _rig.Vault.Git.StatusPorcelainAsync();
        Assert.DoesNotContain(porcelain,
            line => line.Contains("conversations/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Confirmation_FailedHandler_ReportsFailure_NotSilentSuccess()
    {
        var provider = new CountingProvider();
        var service = CreateService(provider);

        var first = await CollectAsync(service, new ChatTurn("hello"));
        var conversationId = first[0].ConversationId!;

        // url.open with a javascript: URL — the handler rejects it (failed outcome).
        var todo = await _rig.Service.CreateAsync(new TodoCreateInput("Bad link"));
        var updated = await _rig.Service.AddActionAsync(todo.Id, new NewTodoAction(
            ActionHandlerIds.UrlOpen, Title: "Open the link",
            Context: TodoActionContext.Serialize(
                new Dictionary<string, string> { ["url"] = "javascript:alert(1)" }),
            ConversationId: conversationId));
        var actionId = Assert.Single(updated!.Actions).Id;

        var events = await CollectAsync(service, new ChatTurn("ok, please do this", conversationId));

        var answer = string.Join("", events.Where(e => e.Kind == "token").Select(e => e.Text));
        Assert.Contains("couldn't complete", answer, StringComparison.OrdinalIgnoreCase);

        var after = await _rig.Service.GetAsync(todo.Id);
        var action = after!.Actions.Single(a => a.Id == actionId);
        Assert.Equal(TodoActionStatus.Failed, action.Status);
        Assert.NotNull(action.Error);
    }

    // -- unbound confirmation: never executes, deterministic clarification --------------------------

    [Fact]
    public async Task Confirmation_Unbound_ClarifiesWithoutExecutingOrLlm()
    {
        var provider = new CountingProvider();
        var service = CreateService(provider);

        // A pending action exists — but bound to a DIFFERENT conversation.
        var todo = await _rig.Service.CreateAsync(new TodoCreateInput("Not yours"));
        var updated = await _rig.Service.AddActionAsync(todo.Id, new NewTodoAction(
            ActionHandlerIds.TextCopy, Title: "Copy", Context: null, ConversationId: "other-conversation"));
        var actionId = Assert.Single(updated!.Actions).Id;

        // Fresh conversation (no binding) confirms anyway.
        var events = await CollectAsync(service, new ChatTurn("ok, please do this"));
        var conversationId = events[0].ConversationId!;
        Assert.NotNull(conversationId);

        Assert.Equal(0, provider.Calls); // NO LLM call — deterministic clarification only

        var answer = string.Join("", events.Where(e => e.Kind == "token").Select(e => e.Text));
        Assert.Contains("No pending action proposals", answer, StringComparison.Ordinal);
        Assert.Single(events, e => e.Kind == "done");

        // The other conversation's action is UNTOUCHED.
        var after = await _rig.Service.GetAsync(todo.Id);
        Assert.Equal(TodoActionStatus.Pending, after!.Actions.Single(a => a.Id == actionId).Status);
    }

    [Fact]
    public async Task Confirmation_CustomPhrases_AreHonored_EndToEnd()
    {
        var provider = new CountingProvider();
        var service = CreateService(provider,
            new TodosOptions { ConfirmationPhrases = ["mach mal"] });

        var events = await CollectAsync(service, new ChatTurn("mach mal"));
        var answer = string.Join("", events.Where(e => e.Kind == "token").Select(e => e.Text));
        Assert.Contains("No pending action proposals", answer, StringComparison.Ordinal); // intercepted
        Assert.Equal(0, provider.Calls);

        // The default phrase is NOT in the custom list → normal LLM path.
        var events2 = await CollectAsync(service, new ChatTurn("ok, please do this"));
        var answer2 = string.Join("", events2.Where(e => e.Kind == "token").Select(e => e.Text));
        Assert.StartsWith("echo:", answer2, StringComparison.Ordinal);
        Assert.Equal(1, provider.Calls);
    }

    // -- gating: wiki-draft intent and attachments never confirm ----------------------------------

    [Fact]
    public async Task Confirmation_DraftWikiTurn_NeverConfirms()
    {
        var provider = new CountingProvider();
        var service = CreateService(provider);

        var todo = await _rig.Service.CreateAsync(new TodoCreateInput("T"));
        var updated = await _rig.Service.AddActionAsync(todo.Id, new NewTodoAction(
            ActionHandlerIds.TextCopy, Title: "Copy", Context: null, ConversationId: null));
        var actionId = Assert.Single(updated!.Actions).Id;

        // A wiki-draft turn carrying the confirmation text: DraftWiki is an explicit
        // intent — IsPlainTurn excludes it, so the phrase must NOT hijack it. (This
        // rig wires no WikiDraftService, so the turn falls through to the normal LLM
        // path — proof the confirmation intercept never ran: no clarification, no
        // execution, the bound action stays pending.)
        var events = await CollectAsync(service, new ChatTurn("ok, please do this", DraftWiki: true));

        Assert.Equal(1, provider.Calls);
        Assert.DoesNotContain(events, e => e.Text is not null && e.Text.Contains("No pending action proposals", StringComparison.Ordinal));

        var after = await _rig.Service.GetAsync(todo.Id);
        Assert.Equal(TodoActionStatus.Pending, after!.Actions.Single(a => a.Id == actionId).Status);
    }

    [Fact]
    public async Task Confirmation_AttachmentTurn_NeverConfirms()
    {
        var provider = new CountingProvider();
        var service = CreateService(provider);

        var events = await CollectAsync(service, new ChatTurn(
            "ok, please do this",
            Attachments: [new ChatAttachment("text", Text: "attached notes")]));

        // Attachments carry their own payload → normal LLM path, no interception.
        Assert.Equal(1, provider.Calls);
        Assert.DoesNotContain(events, e => e.Text is not null && e.Text.Contains("No pending action proposals", StringComparison.Ordinal));
    }
}