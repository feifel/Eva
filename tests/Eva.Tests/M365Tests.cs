using System.Net;
using System.Text;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Actions;
using Eva.Backend.Services.Counters;
using Eva.Backend.Services.Llm;
using Eva.Backend.Services.M365;
using Eva.Backend.Services.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Tests;

/// <summary>Microsoft 365 against fake tokens and fake Graph — nothing leaves the machine.</summary>
public sealed partial class M365Tests
{
    private static readonly M365Options On = new(
        Enabled: true, TenantId: "contoso.onmicrosoft.com", ClientId: Guid.NewGuid().ToString(),
        Chat: true, MailDraft: true, BackgroundPolling: true);

    private sealed class FakeAuth : IM365Auth
    {
        public bool Supported { get; init; } = true;
        public M365Account? Account { get; set; } = new("me", "me@contoso.example");
        public Exception? TokenError { get; init; }
        public List<string> Scopes { get; } = [];

        public Task<M365Account?> GetAccountAsync(CancellationToken ct = default) => Task.FromResult(Account);

        public Task<string> GetTokenAsync(IReadOnlyList<string> scopes, CancellationToken ct = default)
        {
            Scopes.AddRange(scopes);
            return TokenError is null ? Task.FromResult("fake-token") : Task.FromException<string>(TokenError);
        }

        public Task SignInAsync(IReadOnlyList<string> scopes, CancellationToken ct = default) => Task.CompletedTask;
        public Task SignOutAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class FakeGraph(Func<string, (HttpStatusCode, string)> answer) : HttpMessageHandler
    {
        public List<(string Method, string Url, string Body)> Calls { get; } = [];
        public TimeSpan? RetryAfter { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("graph.microsoft.com", request.RequestUri!.Host);
            Assert.Equal("fake-token", request.Headers.Authorization!.Parameter);
            var url = Uri.UnescapeDataString(request.RequestUri.PathAndQuery);
            Calls.Add((request.Method.Method, url,
                request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct)));
            var (status, body) = answer(url);
            var response = new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            if (RetryAfter is { } wait)
                response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(wait);
            return response;
        }
    }

    private sealed class FakeOpener : IUrlOpener
    {
        public List<string> Urls { get; } = [];

        public Task<ActionOutcome> OpenAsync(string url, CancellationToken ct = default)
        {
            Urls.Add(url);
            return Task.FromResult(new ActionOutcome(true));
        }
    }

    // -- options ---------------------------------------------------------------------------

    [Fact]
    public void Options_DefaultToOff_AndAskOnlyForEnabledFeatures()
    {
        var options = M365Options.Bind(new ConfigurationBuilder().Build());

        Assert.False(options.Enabled);
        Assert.False(options.BackgroundPolling);
        Assert.False(options.BackgroundCalls);
        Assert.False(options.WebGrounding);
        Assert.Equal(["Mail.ReadBasic", "Chat.Read"], options.Scopes);
        Assert.Equal(9, (options with { Chat = true, MailDraft = true }).Scopes.Count);
        Assert.DoesNotContain((options with { Chat = true, MailDraft = true }).Scopes, s => s.Contains("Send"));
        Assert.False((options with { ClientId = Guid.NewGuid().ToString(), TenantId = "common" }).Configured);
    }

    [Fact]
    public void Auto_PrefersM365_OnlyWhenSignedIn()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["llm:provider"] = "auto" }).Build();

        Assert.Equal("m365-graph", LlmProviderFactory.SelectProvider(configuration, true, m365SignedIn: true));
        Assert.Equal("mock", LlmProviderFactory.SelectProvider(configuration, true));
    }

    [Fact]
    public async Task MsalAuth_WhileDisabled_HasNoAccount_AndRefusesTokens()
    {
        var auth = new MsalM365Auth(new M365Options(), "unused", NullLogger.Instance);

        Assert.Null(await auth.GetAccountAsync());
        await Assert.ThrowsAsync<M365AuthException>(() => auth.GetTokenAsync(["Mail.ReadBasic"]));
    }

    // -- counters --------------------------------------------------------------------------

    [Fact]
    public async Task MailCounter_ReadsUnreadItemCount()
    {
        var auth = new FakeAuth();
        var graph = new FakeGraph(_ => (HttpStatusCode.OK, """{"unreadItemCount":5}"""));

        var value = await new M365MailCounter(On, auth, new GraphClient(auth, graph)).GetAsync();

        Assert.Equal((5, false), (value.Value, value.Stale));
        Assert.Equal(["Mail.ReadBasic"], auth.Scopes);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Counters_WithoutOptInOrSignIn_NeverCallGraph(bool polling, bool signedIn)
    {
        var auth = new FakeAuth();
        if (!signedIn)
            auth.Account = null;
        var graph = new FakeGraph(_ => throw new InvalidOperationException("must not be called"));

        var value = await new M365MailCounter(
            On with { BackgroundPolling = polling }, auth, new GraphClient(auth, graph)).GetAsync();

        Assert.Equal((null, true), (value.Value, value.Stale));
        Assert.Empty(graph.Calls);
    }

    [Fact]
    public async Task TeamsCounter_CountsUnreadMessagesFromOthers()
    {
        var auth = new FakeAuth();
        var graph = new FakeGraph(url => (HttpStatusCode.OK, url.Contains("/messages")
            ? """
              {"value":[
                {"messageType":"message","createdDateTime":"2026-01-02T10:00:00Z","from":{"user":{"id":"other"}}},
                {"messageType":"message","createdDateTime":"2026-01-02T09:00:00Z","from":{"user":{"id":"me"}}},
                {"messageType":"systemEventMessage","createdDateTime":"2026-01-02T08:00:00Z","from":null},
                {"messageType":"message","createdDateTime":"2025-12-01T08:00:00Z","from":{"user":{"id":"other"}}}
              ]}
              """
            : """
              {"value":[
                {"id":"a","viewpoint":{"lastMessageReadDateTime":"2026-01-01T00:00:00Z"},
                 "lastMessagePreview":{"createdDateTime":"2026-01-02T10:00:00Z"}},
                {"id":"b","viewpoint":{"lastMessageReadDateTime":"2026-01-03T00:00:00Z"},
                 "lastMessagePreview":{"createdDateTime":"2026-01-02T10:00:00Z"}}
              ]}
              """));

        var value = await new M365TeamsCounter(On, auth, new GraphClient(auth, graph)).GetAsync();

        Assert.Equal(1, value.Value);
        Assert.Equal(2, graph.Calls.Count); // the read chat is not opened
    }

    [Fact]
    public async Task Forbidden_IsReportedAsConsentRequired_ThenPaused()
    {
        var auth = new FakeAuth();
        var graph = new FakeGraph(_ => (HttpStatusCode.Forbidden, """{"error":{"message":"secret detail"}}"""));
        var counter = new M365MailCounter(On, auth, new GraphClient(auth, graph));

        var error = await Assert.ThrowsAsync<M365AuthException>(() => counter.GetAsync());
        Assert.True(error.ConsentRequired);
        Assert.DoesNotContain("secret", error.Message);
        await Assert.ThrowsAsync<M365GraphException>(() => counter.GetAsync());
        Assert.Single(graph.Calls);
    }

    private sealed class SettableCounter : ICategorisedCounter
    {
        public string Id => "mail";
        public int? Value { get; set; }
        public string Source { get; set; } = "m365:me";

        public Task<CounterValue> GetAsync(CancellationToken ct = default) =>
            Task.FromResult(new CounterValue(Id, Value, DateTimeOffset.UtcNow, Value is null, Source));
    }

    [Fact]
    public async Task EveryIncrement_RaisesOnce_NeverForTheBaseline()
    {
        var db = Path.Combine(Path.GetTempPath(), $"eva-m365-{Guid.NewGuid():N}.db");
        using var cache = new EvaCache(db);
        await cache.InitializeAsync();
        var counter = new SettableCounter();
        var now = DateTimeOffset.UtcNow;
        var added = new List<int>();
        var service = new CounterRefreshService([counter], new CountersRepository(cache), () => now,
            onIncrement: (_, n, _, _) => { added.Add(n); return Task.CompletedTask; });

        foreach (var value in new int?[] { null, 4, 6, 6, 2, 3 })
        {
            counter.Value = value;
            await service.RefreshDueAsync();
            now = now.AddHours(2);
        }

        Assert.Equal([2, 1], added);
        EvaCache.GcTryDelete(db);
    }

    // -- Copilot chat ----------------------------------------------------------------------

    private const string Stream = """
        data: {
          "messages": [ {"text": "Hello", "attributions": []} ]
        }
        id:1

        data: {"messages":[]}
        id:2

        data: {"messages":[{"text":"question"},{"text":"Hello world","attributions":[
          {"attributionType":"citation","providerDisplayName":"Spec","seeMoreWebUrl":"https://contoso.example/spec"},
          {"attributionType":"citation","providerDisplayName":"Bad","seeMoreWebUrl":"javascript:alert(1)"}]}]}
        id:3

        """;

    private static (M365GraphProvider, FakeGraph) Chat(M365Options? options = null)
    {
        var auth = new FakeAuth();
        var graph = new FakeGraph(url => url.EndsWith("chatOverStream", StringComparison.Ordinal)
            ? (HttpStatusCode.OK, Stream)
            : (HttpStatusCode.Created, """{"id":"c1"}"""));
        return (new M365GraphProvider(options ?? On, new GraphClient(auth, graph)), graph);
    }

    private static readonly LlmRequest Question = new(
        [new("system", "Wiki context"), new("user", "earlier"), new("user", "question")]);

    [Fact]
    public async Task Chat_StreamsDeltas_SendsContext_AndListsCitations()
    {
        var (provider, graph) = Chat();

        var answer = await provider.CompleteAsync(Question);

        Assert.Equal("Hello world\n\nSources:\n- Spec: https://contoso.example/spec", answer.Text);
        Assert.Equal("/beta/copilot/conversations", graph.Calls[0].Url);
        Assert.Equal("/beta/copilot/conversations/c1/chatOverStream", graph.Calls[1].Url);
        Assert.Contains("\"text\":\"question\"", graph.Calls[1].Body);
        Assert.Contains("Wiki context", graph.Calls[1].Body);
        Assert.Contains("\"isWebEnabled\":false", graph.Calls[1].Body);
        Assert.False(provider.Info.SupportsVision);
    }

    [Fact]
    public async Task Chat_RefusesBackgroundCallsAndImages_BeforeAnyRequest()
    {
        var (provider, graph) = Chat();

        await Assert.ThrowsAsync<BackgroundLlmDisabledException>(
            () => provider.CompleteAsync(Question with { Background = true }));
        await Assert.ThrowsAsync<NotSupportedException>(() => provider.CompleteAsync(
            Question with { Attachments = [new LlmAttachment("image", ImageBytes: [1])] }));
        Assert.Empty(graph.Calls);

        var (optedIn, _) = Chat(On with { BackgroundCalls = true });
        Assert.Equal("Hello world", (await optedIn.CompleteAsync(Question with { Background = true })).Text);
    }

    // -- drafts ----------------------------------------------------------------------------

    private static ActionProposal Proposal(string handler, string? to) => new("a1", handler, "Subject", "Text",
        to is null ? null : new Dictionary<string, string> { ["to"] = to });

    [Fact]
    public async Task MailDraft_CreatesADraft_AndNeverSends()
    {
        var auth = new FakeAuth();
        var graph = new FakeGraph(_ => (HttpStatusCode.Created, """{"id":"m1"}"""));

        var outcome = await new MailDraftActionHandler(On, new GraphClient(auth, graph))
            .ExecuteAsync(Proposal("mail.draft", "a@contoso.example; b@contoso.example"));

        Assert.True(outcome.Success, outcome.Error);
        var call = Assert.Single(graph.Calls);
        Assert.Equal(("POST", "/v1.0/me/messages"), (call.Method, call.Url));
        Assert.Contains("b@contoso.example", call.Body);
        Assert.Equal(["Mail.ReadWrite"], auth.Scopes);
    }

    [Fact]
    public async Task MailDraft_OffOrBadRecipient_Fails_WithoutRequest()
    {
        var auth = new FakeAuth();
        var graph = new FakeGraph(_ => throw new InvalidOperationException("must not be called"));
        var client = new GraphClient(auth, graph);

        Assert.False((await new MailDraftActionHandler(new M365Options(), client)
            .ExecuteAsync(Proposal("mail.draft", null))).Success);
        Assert.False((await new MailDraftActionHandler(On, client)
            .ExecuteAsync(Proposal("mail.draft", "not an address"))).Success);
        Assert.Empty(graph.Calls);
    }

    [Fact]
    public async Task TeamsDraft_OpensAPrefilledChat()
    {
        var opener = new FakeOpener();
        var handler = new TeamsDraftActionHandler(On, opener);
        Assert.False((await new TeamsDraftActionHandler(new M365Options(), opener)
            .ExecuteAsync(Proposal("teams.draft", "a@contoso.example"))).Success);

        Assert.False((await handler.ExecuteAsync(Proposal("teams.draft", null))).Success);
        Assert.True((await handler.ExecuteAsync(Proposal("teams.draft", "a@contoso.example"))).Success);

        Assert.Equal("https://teams.microsoft.com/l/chat/0/0?users=a%40contoso.example&message=Text",
            Assert.Single(opener.Urls));
    }
}
