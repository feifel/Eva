using Eva.Backend.Abstractions;
using Eva.Backend.Services.Llm;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Wiki;

namespace Eva.Tests;

/// <summary>
/// The template-3 wiki-draft pipeline (§5.5 tab 4): strict-JSON parser, the bounded
/// draft service (success / parse-failure / provider-fault / timeout all still end
/// with a durable inbox proposal), the MockProvider marker dispatch (§13 — the whole
/// flow runs without a model) and the ChatService integration (ONE readable preview
/// message, raw JSON never streamed, proposal persisted, conversation updated).
/// </summary>
public sealed class WikiDraftServiceTests : IDisposable
{
    private readonly WikiTestRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private WikiDraftService DraftService(ILlmProvider provider, TimeSpan? timeout = null) =>
        new(provider, _rig.Service, llmTimeout: timeout);

    // -- strict parser -------------------------------------------------------------------------

    [Fact]
    public void Parser_ValidJson_ParsesAllFields()
    {
        var draft = WikiDraftParser.Parse("""
            {"title": "SQLite FTS5", "tags": ["sqlite", "search"], "body": "FTS5 indexes ..."}
            """);

        Assert.Equal("SQLite FTS5", draft.Title);
        Assert.Equal(["sqlite", "search"], draft.Tags);
        Assert.Equal("FTS5 indexes ...", draft.Body);
    }

    [Fact]
    public void Parser_CodeFence_IsStripped()
    {
        var draft = WikiDraftParser.Parse("""
            ```json
            {"title": "Fenced", "tags": [], "body": "body"}
            ```
            """);

        Assert.Equal("Fenced", draft.Title);
        Assert.Equal("body", draft.Body);
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("[1, 2, 3]")]                                // shape other than an object
    [InlineData("{\"tags\": [], \"body\": \"b\"}")]          // missing title
    [InlineData("{\"title\": \"   \", \"body\": \"b\"}")]    // whitespace title
    [InlineData("{\"title\": \"t\", \"body\": \"b\", \"tags\": \"nope\"}")] // tags not an array
    [InlineData("{\"tags\": [], \"tags2\": 1}")]             // missing body
    public void Parser_SchemaViolations_ThrowWikiDraftException(string content)
    {
        Assert.Throws<WikiDraftException>(() => WikiDraftParser.Parse(content));
    }

    [Fact]
    public void Parser_OversizedTitleOrBody_Throw()
    {
        var bigTitle = new string('t', WikiLimits.MaxTitleLength + 1);
        Assert.Throws<WikiDraftException>(
            () => WikiDraftParser.Parse($"{{\"title\": \"{bigTitle}\", \"tags\": [], \"body\": \"b\"}}"));

        var bigBody = new string('b', WikiLimits.MaxBodyLength + 1);
        Assert.Throws<WikiDraftException>(
            () => WikiDraftParser.Parse($"{{\"title\": \"t\", \"tags\": [], \"body\": \"{bigBody}\"}}"));
    }

    [Fact]
    public void Parser_TagSurplusTruncated_OversizedTagsDropped()
    {
        var tags = string.Join(",", Enumerable.Range(0, WikiLimits.MaxTags + 5).Select(i => $"\"tag{i}\""));
        var bigTag = new string('x', WikiLimits.MaxTagLength + 1);

        var draft = WikiDraftParser.Parse(
            $"{{\"title\": \"t\", \"tags\": [{tags},\"{bigTag}\",\"\",\"\"], \"body\": \"b\"}}");

        Assert.Equal(WikiLimits.MaxTags, draft.Tags.Count); // surplus truncated
        Assert.DoesNotContain(bigTag, draft.Tags);          // oversized dropped
        Assert.DoesNotContain("", draft.Tags);              // empty dropped
        Assert.All(draft.Tags, t => Assert.True(t.Length <= WikiLimits.MaxTagLength));
    }

    // -- draft service: the bounded pipeline -----------------------------------------------------

    [Fact]
    public async Task Generate_ValidLlmAnswer_InboxProposalWithConfidence1()
    {
        var provider = new RecordingLlmProvider
        {
            CompleteResponse = """{"title": "Vault layout", "tags": ["vault"], "body": "One file per record."}""",
        };

        var outcome = await DraftService(provider).GenerateAsync(new WikiDraftRequest(
            "Template body {wiki_context}", "draft the vault layout", "conversation conv-d1"));

        Assert.True(outcome.Parsed);
        Assert.Equal(1.0, outcome.Confidence);
        Assert.Equal("Vault layout", outcome.Draft.Title);
        Assert.Equal(["vault"], outcome.Draft.Tags);

        // Durable inbox proposal: file under wiki/inbox/, id + provenance in frontmatter.
        Assert.StartsWith("wiki/inbox/", outcome.InboxPath, StringComparison.Ordinal);
        var content = await File.ReadAllTextAsync(Path.Combine(_rig.Root, outcome.InboxPath));
        Assert.Contains($"id: {outcome.InboxId}", content, StringComparison.Ordinal);
        Assert.Contains("status: pending", content, StringComparison.Ordinal);
        Assert.Contains("source: \"chat\"", content, StringComparison.Ordinal);
        Assert.Contains("conversation conv-d1", content, StringComparison.Ordinal);
        Assert.Contains("confidence: 1", content, StringComparison.Ordinal);

        // Cache mirror + the proposal is NOT accepted (search can never see it).
        Assert.NotNull(await _rig.Repository.GetInboxAsync(outcome.InboxId));
        Assert.Null(await _rig.Repository.GetAsync(outcome.InboxId));

        // Preview: readable Markdown + the inbox note — never raw JSON.
        Assert.StartsWith("# Vault layout", outcome.Preview, StringComparison.Ordinal);
        Assert.Contains("One file per record.", outcome.Preview, StringComparison.Ordinal);
        Assert.Contains("Wiki Inbox", outcome.Preview, StringComparison.Ordinal);
        Assert.DoesNotContain("\"tags\"", outcome.Preview, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Generate_MalformedAnswer_FallsBack_Deterministically()
    {
        var provider = new RecordingLlmProvider { CompleteResponse = "Sure! Here is some prose, not JSON." };

        var outcome = await DraftService(provider).GenerateAsync(
            new WikiDraftRequest("template", "raw user text"));

        Assert.False(outcome.Parsed);
        Assert.Null(outcome.Confidence); // null = the documented fallback marker
        Assert.Equal("Sure! Here is some prose, not JSON.", outcome.Draft.Title); // first line
        Assert.Contains("not JSON.", outcome.Draft.Body, StringComparison.Ordinal);

        // The contract holds: a proposal ALWAYS exists (durable + cache + event).
        Assert.NotNull(await _rig.Repository.GetInboxAsync(outcome.InboxId));
    }

    [Fact]
    public async Task Generate_ProviderFault_FallsBack_StillPersists()
    {
        var provider = new RecordingLlmProvider { CompleteFault = new InvalidOperationException("provider exploded") };

        var outcome = await DraftService(provider).GenerateAsync(new WikiDraftRequest("template", "text"));

        Assert.False(outcome.Parsed);
        Assert.NotNull(await _rig.Repository.GetInboxAsync(outcome.InboxId));
    }

    [Fact]
    public async Task Generate_LlmTimeout_FallsBack_WithinTheBound()
    {
        var provider = new RecordingLlmProvider
        {
            CompleteResponse = """{"title": "t", "tags": [], "body": "b"}""",
            CompleteDelay = TimeSpan.FromSeconds(30), // far beyond the bound below
        };

        var started = DateTimeOffset.UtcNow;
        var outcome = await DraftService(provider, timeout: TimeSpan.FromMilliseconds(60))
            .GenerateAsync(new WikiDraftRequest("template", "text"));
        var elapsed = DateTimeOffset.UtcNow - started;

        Assert.False(outcome.Parsed); // fallback fired — the turn never hung
        Assert.True(elapsed < TimeSpan.FromSeconds(10), $"timeout bound violated: {elapsed}");
        Assert.NotNull(await _rig.Repository.GetInboxAsync(outcome.InboxId)); // proposal still durable
    }

    [Fact]
    public async Task Generate_EmitsInboxAddedEvent()
    {
        var provider = new RecordingLlmProvider
        {
            CompleteResponse = """{"title": "Evented draft", "tags": [], "body": "b"}""",
        };

        WikiDraftOutcome? outcome = null;
        var events = await _rig.CollectWikiEventsAsync(async () =>
            outcome = await DraftService(provider).GenerateAsync(new WikiDraftRequest("t", "x")));

        var evt = Assert.Single(events);
        Assert.Equal("wiki-updated", evt.Type);
        var payload = System.Text.Json.JsonSerializer.Serialize(evt.Payload);
        Assert.Contains("inbox_added", payload, StringComparison.Ordinal);
        Assert.Contains(outcome!.InboxId, payload, StringComparison.Ordinal);
    }

    // -- MockProvider (§13: the whole flow without a model) ---------------------------------------

    [Fact]
    public async Task MockProvider_AnswersDraftRequests_WithParseableJson()
    {
        var prompt = WikiDraftPrompts.Build("rendered template", "explain the vault layout");
        var provider = new MockLlmProvider();

        var response = await provider.CompleteAsync(new LlmRequest(
            Messages: [new LlmMessage("user", prompt)]));

        var draft = WikiDraftParser.Parse(response.Text); // must parse — no model involved
        Assert.StartsWith("Mock:", draft.Title, StringComparison.Ordinal);
        Assert.Contains("vault layout", draft.Body, StringComparison.Ordinal);
        Assert.NotEmpty(draft.Tags);
    }

    [Fact]
    public async Task MockProvider_OrdinaryChatTurns_Unchanged()
    {
        var provider = new MockLlmProvider();
        var response = await provider.CompleteAsync(new LlmRequest(
            Messages: [new LlmMessage("user", "hello there")]));

        Assert.Equal("mock: hello there", response.Text);
    }

    // -- ChatService integration (template target == "wiki") ----------------------------------------

    [Fact]
    public async Task ChatTurn_WikiTemplate_PersistsProposal_AndStreamsOnePreview()
    {
        using var rig = new WikiChatRig();
        await rig.Templates.SeedDefaultsAsync(); // the real "wiki-entry" template (target "wiki")
        var provider = new RecordingLlmProvider
        {
            CompleteResponse = """{"title": "K8s notes", "tags": ["k8s"], "body": "Pods run containers."}""",
        };
        var draftService = new WikiDraftService(provider, rig.WikiService);

        var events = await rig.RunTurnAsync(provider, "wiki-entry", "draft k8s notes", wikiDraft: draftService);

        // Conversation frame → exactly ONE token frame (the readable preview) → done.
        Assert.Equal("conversation", events[0].Kind);
        var tokens = events.Where(e => e.Kind == "token").ToList();
        var preview = Assert.Single(tokens);
        Assert.DoesNotContain(events, e => e.Kind == "error");
        Assert.NotNull(events.Single(e => e.Kind == "done").MessageId);

        // The preview is readable Markdown — the raw draft JSON never reaches the client.
        Assert.StartsWith("# K8s notes", preview.Text!, StringComparison.Ordinal);
        Assert.Contains("Pods run containers.", preview.Text!, StringComparison.Ordinal);
        Assert.Contains("Wiki Inbox", preview.Text!, StringComparison.Ordinal);
        Assert.DoesNotContain("\"tags\"", preview.Text!, StringComparison.Ordinal);

        // The proposal is durable and pending (never accepted without review).
        var inbox = await rig.WikiService.ListInboxAsync();
        var proposal = Assert.Single(inbox);
        Assert.Equal("K8s notes", proposal.Title);
        Assert.Equal("chat", proposal.Source);
        Assert.Contains("conversation ", proposal.SourceContext!, StringComparison.Ordinal);
        Assert.Equal(1.0, proposal.Confidence);

        // …and the turn's assistant message was persisted once (conversation updated).
        var messages = await rig.Conversations.GetMessagesAsync(events[0].ConversationId!);
        Assert.Equal(["user", "assistant"], messages.Select(m => m.Role).ToList());
    }

    [Fact]
    public async Task ChatTurn_WikiTemplate_MockProvider_EndToEnd_NoModels()
    {
        using var rig = new WikiChatRig();
        await rig.Templates.SeedDefaultsAsync();
        var provider = new MockLlmProvider(); // §13: no model, no cloud
        var draftService = new WikiDraftService(provider, rig.WikiService);

        var events = await rig.RunTurnAsync(provider, "wiki-entry", "draft a note", wikiDraft: draftService);

        Assert.DoesNotContain(events, e => e.Kind == "error");
        var preview = Assert.Single(events, e => e.Kind == "token");
        Assert.Contains("Mock:", preview.Text!, StringComparison.Ordinal);

        var inbox = await rig.WikiService.ListInboxAsync();
        Assert.Single(inbox);
        Assert.StartsWith("Mock:", inbox[0].Title, StringComparison.Ordinal);
    }
}
