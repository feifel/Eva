using System.Net;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Actions;
using Eva.Backend.Services.Counters;
using Eva.Backend.Services.Llm;
using Eva.Backend.Services.M365;
using Eva.Backend.Services.Requests;
using Eva.Backend.Services.State;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Storage.Vault;
using Eva.Backend.Services.Todos;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Tests;

public sealed partial class M365Tests
{
    private sealed class Db : IDisposable
    {
        private readonly string _path = Path.Combine(Path.GetTempPath(), $"eva-m365-{Guid.NewGuid():N}.db");

        public Db()
        {
            Cache = new EvaCache(_path);
            Cache.InitializeAsync().GetAwaiter().GetResult();
        }

        public EvaCache Cache { get; }

        public void Dispose()
        {
            Cache.Dispose();
            EvaCache.GcTryDelete(_path);
        }
    }

    [Fact]
    public async Task FailingIncrement_KeepsTheCounter_AndIsNotRepeated()
    {
        using var db = new Db();
        var repository = new CountersRepository(db.Cache);
        var counter = new SettableCounter();
        var now = DateTimeOffset.UtcNow;
        var calls = 0;
        var service = new CounterRefreshService([counter], repository, () => now,
            onIncrement: (_, _, _, _) => { calls++; throw new IOException("vault"); });

        foreach (var value in new[] { 1, 3, 3 })
        {
            counter.Value = value;
            await service.RefreshDueAsync();
            now = now.AddHours(2);
        }

        var cached = (await repository.GetAllAsync())["mail"];
        Assert.Equal(1, calls);
        Assert.Equal((3, false), (cached.Value, cached.Stale));
    }

    [Theory]
    [InlineData("mock")]
    [InlineData("m365:someone-else")]
    public async Task ValueFromAnotherSource_IsNoBaseline(string earlierSource)
    {
        using var db = new Db();
        var repository = new CountersRepository(db.Cache);
        var now = DateTimeOffset.UtcNow;
        await repository.UpsertAsync("mail", 3, now, false, source: earlierSource);
        var calls = 0;
        var service = new CounterRefreshService([new SettableCounter { Value = 9 }], repository, () => now.AddHours(2),
            onIncrement: (_, _, _, _) => { calls++; return Task.CompletedTask; });

        await service.RefreshDueAsync();

        Assert.Equal(0, calls);
        Assert.Equal(9, (await repository.GetAllAsync())["mail"].Value);
    }

    [Theory]
    [InlineData(429)]
    [InlineData(503)]
    public async Task ThrottledCounter_HonoursRetryAfter(int status)
    {
        var auth = new FakeAuth();
        var graph = new FakeGraph(_ => ((HttpStatusCode)status, "{}")) { RetryAfter = TimeSpan.FromMinutes(30) };
        var now = DateTimeOffset.UtcNow;
        var counter = new M365MailCounter(On, auth, new GraphClient(auth, graph), () => now);

        var error = await Assert.ThrowsAsync<M365GraphException>(() => counter.GetAsync());
        Assert.Equal(TimeSpan.FromMinutes(30), error.RetryAfter);

        now = now.AddMinutes(29);
        await Assert.ThrowsAsync<M365GraphException>(() => counter.GetAsync());
        Assert.Single(graph.Calls);

        now = now.AddMinutes(2);
        await Assert.ThrowsAsync<M365GraphException>(() => counter.GetAsync());
        Assert.Equal(2, graph.Calls.Count);
    }

    [Fact]
    public async Task ServerErrors_BackOffLonger_EachTime()
    {
        var auth = new FakeAuth();
        var graph = new FakeGraph(_ => (HttpStatusCode.InternalServerError, "{}"));
        var now = DateTimeOffset.UtcNow;
        var counter = new M365MailCounter(On, auth, new GraphClient(auth, graph), () => now);

        foreach (var minutes in new[] { 0, 6, 6, 6 }) // calls at 0 and 6; next allowed at 16
        {
            now = now.AddMinutes(minutes);
            await Assert.ThrowsAsync<M365GraphException>(() => counter.GetAsync());
        }

        Assert.Equal(3, graph.Calls.Count);
    }

    [Fact]
    public async Task ConsentError_IsSharedState_UntilTheSameCallWorksAgain()
    {
        var auth = new FakeAuth();
        var status = HttpStatusCode.Forbidden;
        var client = new GraphClient(auth, new FakeGraph(_ => (status, "{}")));

        await Assert.ThrowsAsync<M365AuthException>(() => client.GetAsync("v1.0/x", ["Mail.ReadBasic"], default));
        Assert.True(client.LastAuthError!.ConsentRequired);

        status = HttpStatusCode.OK;
        await client.GetAsync("v1.0/x", ["Mail.ReadBasic"], default);
        Assert.Null(client.LastAuthError);
    }

    [Fact]
    public void MsalErrors_AreDescribedWithoutDetails()
    {
        var auth = new MsalM365Auth(On, "unused", NullLogger.Instance);

        var consent = auth.Describe(new Microsoft.Identity.Client.MsalUiRequiredException(
            "invalid_grant", "AADSTS65001: user secret@contoso.example"), "Failed.");
        var service = auth.Describe(new Microsoft.Identity.Client.MsalServiceException(
            "temporarily_unavailable", "tenant detail"), "Failed.");

        Assert.True(consent.ConsentRequired);
        Assert.DoesNotContain("secret", consent.Message);
        Assert.False(service.ConsentRequired);
        Assert.Equal("Failed. (temporarily_unavailable)", service.Message);
    }

    private sealed class BlockingAuth : IM365Auth
    {
        public List<string> Events { get; } = [];
        public bool Supported => true;
        public Task<M365Account?> GetAccountAsync(CancellationToken ct = default) => Task.FromResult<M365Account?>(null);
        public Task<string> GetTokenAsync(IReadOnlyList<string> scopes, CancellationToken ct = default) =>
            Task.FromResult("fake-token");

        public async Task SignInAsync(IReadOnlyList<string> scopes, CancellationToken ct = default)
        {
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            finally
            {
                await Task.Delay(50, CancellationToken.None);
                Events.Add("sign-in ended");
            }
        }

        public Task SignOutAsync(CancellationToken ct = default)
        {
            Events.Add("signed out");
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task SignOut_CancelsAndAwaitsARunningSignIn_ThenAllowsANewOne()
    {
        var auth = new BlockingAuth();
        var signIn = new Eva.Backend.Api.M365SignIn(On, auth, new GraphClient(auth));

        Assert.True(signIn.Start());
        Assert.True(signIn.Start()); // already running — no second one
        await signIn.SignOutAsync(default);

        Assert.Equal(["sign-in ended", "signed out"], auth.Events);
        Assert.False(signIn.Running);
        Assert.Null(signIn.LastError);
        Assert.True(signIn.Start());
        await signIn.SignOutAsync(default);
    }

    [Theory]
    [InlineData("data: {\"messages\":[{\"text\":\"Draft answer\"}]}\n\ndata: {\"messages\":[{\"text\":\"Final answer\"}]}\n\n",
        "Draft answer\n\n— Corrected answer —\n\nFinal answer")]
    [InlineData("data: {\"messages\":[{\"text\":\"Ask <Per\"}]}\n\ndata: {\"messages\":[{\"text\":\"Ask <Person>Ann</Person>[^1^] today\"}]}\n\n",
        "Ask Ann today")]
    public async Task RewrittenOrMarkedUpAnswers_AreNeverTruncated(string stream, string expected)
    {
        Eva.Web.Services.Strings.Load("en");
        var auth = new FakeAuth();
        var graph = new FakeGraph(url => url.EndsWith("chatOverStream", StringComparison.Ordinal)
            ? (HttpStatusCode.OK, stream)
            : (HttpStatusCode.Created, """{"id":"c1"}"""));

        var answer = await new M365GraphProvider(On, new GraphClient(auth, graph)).CompleteAsync(Question);

        Assert.Equal(expected, answer.Text);
    }

    [Fact]
    public async Task Chat_WithoutTheChatFeature_RequestsNothing()
    {
        var (provider, graph) = Chat(On with { Chat = false });

        await Assert.ThrowsAsync<M365AuthException>(() => provider.CompleteAsync(Question));
        Assert.Empty(graph.Calls);
        Assert.False(M365Options.Bind(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["llm:provider"] = "auto" }).Build()).Chat);
    }

    // -- todos -----------------------------------------------------------------------------

    private sealed class Todos : IDisposable
    {
        private readonly Db _db = new();
        private readonly string _vault = Path.Combine(Path.GetTempPath(), $"eva-m365-vault-{Guid.NewGuid():N}");

        // Request pipeline (Phase 10D-2a) — counter todos now carry their ≥1 proposal as
        // a born-proposed TodoFollowUp request instead of a legacy todo_actions entry.
        private readonly RequestVaultStore _requestStore;
        private readonly RequestRepository _requestRepository;
        private readonly RequestPipelineService _requests;

        public Todos()
        {
            var vault = new VaultStore(_vault, hashes: new SqliteRecordHashStore(_db.Cache));
            vault.EnsureRepositoryAsync().GetAwaiter().GetResult();
            var repository = new TodoRepository(_db.Cache);
            Service = new TodoService(new TodoVaultService(vault, repository), repository, new EvaEventHub());
            Settings = new SettingsRepository(_db.Cache);
            _requestStore = new RequestVaultStore(vault);
            _requestRepository = new RequestRepository(_db.Cache);
            _requests = new RequestPipelineService(_requestStore, _requestRepository,
                new EvaEventHub(), new RequestOptions());
            // Wave 5a (§16): the todo surface IS the facade over the request pipeline.
            Facade = new TodoRequestFacade(_requests, _requestRepository);
        }

        public TodoService Service { get; }
        public TodoRequestFacade Facade { get; }
        public SettingsRepository Settings { get; }
        public RequestPipelineService Requests => _requests;
        public RequestRepository RequestRepository => _requestRepository;

        public TodoProposalService Proposals(M365Options options) =>
            new(new MockLlmProvider(), Facade, _requests, _requestRepository, m365: options);

        public void Dispose()
        {
            _db.Dispose();
            TestDirectory.Delete(_vault);
        }
    }

    [Fact]
    public async Task CounterTodo_CarriesOnlyTheNumber_AndThereIsOneOpenPerCategory()
    {
        Eva.Web.Services.Strings.Load("en");
        using var todos = new Todos();
        var creator = new CounterTodoCreator(todos.Facade, todos.Proposals(On), todos.Settings);

        await creator.CreateAsync("mail", 2, 2, default);
        await creator.CreateAsync("mail", 3, 5, default);

        var todo = Assert.Single(await todos.Facade.ListAsync(null, null, "mail", null));
        Assert.Equal("5 unread e-mail(s)", todo.Title);
        Assert.Null(todo.Body);
        // Wave 5a (§16): the counter todo's ≥1 proposal is the ToDo request's OWN
        // proposed action — the TodoFollowUp follow-up request is retired. (The
        // counter bridge itself is UNWIRED since Phase 10E-c; this test guards the
        // historical class through the production todo surface.)
        var proposalAction = Assert.Single(todo.Actions);
        Assert.Equal(TodoActionStatus.Pending, proposalAction.Status);
        Assert.Equal(ActionHandlerIds.TextCopy, proposalAction.HandlerId);

        await todos.Facade.PatchAsync(todo.Id, new TodoPatchInput(Status: TodoStatus.Done));
        await creator.CreateAsync("mail", 1, 6, default);
        Assert.Equal(2, (await todos.Facade.ListAsync(null, null, "mail", null)).Count);
    }

    [Fact]
    public void DraftProposals_KeepOnlyWrittenRecipients_AndNeedTheFeature()
    {
        using var todos = new Todos();
        var now = DateTimeOffset.UtcNow;
        var todo = new TodoRecord("1", "Reply to ann@contoso.example.", null, TodoStatus.Open, null,
            TodoSource.Manual, null, now, now, null, []);
        ProposedAction Draft(string handler, string to) =>
            new(handler, "t", "b", new Dictionary<string, string> { ["to"] = to });

        var vetted = todos.Proposals(On).Vet(todo,
        [
            Draft("mail.draft", "ann@contoso.example, evil@attacker.example"),
            Draft("teams.draft", "nn@contoso.example"), // only part of a written address
            Draft("mail.draft", "evil@attacker.example"),
        ]);

        Assert.Equal(2, vetted.Count);
        Assert.Equal("ann@contoso.example", vetted[0].Context!["to"]);
        Assert.False(vetted[1].Context!.ContainsKey("to"));
        Assert.Empty(todos.Proposals(new M365Options()).Vet(todo, [Draft("mail.draft", "ann@contoso.example")]));
    }
}
