using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Eva.Backend;
using Eva.Backend.Services.M365;
using Eva.Backend.Services.State;
using Eva.Shell.Services;
using Eva.Shell.ViewModels;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Eva.Tests;

/// <summary>The TEMPORARY Graph Explorer token mode — fake tokens and fake Graph only.</summary>
[Collection("eva-api")]
public sealed class M365TestTokenTests(EvaApiFactory factory)
{
    private const string Token = "fake-test-token-0123456789";

    private static readonly M365Options Mode = new(Enabled: true, TestTokenMode: true, BackgroundPolling: true);

    private sealed class Graph : HttpMessageHandler
    {
        public Func<HttpStatusCode> Status { get; set; } = () => HttpStatusCode.OK;
        public List<string> Bearers { get; } = [];
        public List<string> Paths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("graph.microsoft.com", request.RequestUri!.Host);
            Bearers.Add(request.Headers.Authorization!.ToString());
            Paths.Add(request.RequestUri.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(Status())
            {
                Content = new StringContent("""{"id":"u1","unreadItemCount":2}""", Encoding.UTF8, "application/json"),
            });
        }
    }

    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.Select(v => KeyValuePair.Create(v.Key, (string?)v.Value))).Build();

    [Fact]
    public void Mode_IsOptIn_WindowsOnly_AndNeedsNoAppRegistration()
    {
        var on = Config(("m365:enabled", "true"), ("m365:testTokenMode", "true"));

        Assert.True(M365Options.Bind(on, windows: true).TokenMode);
        Assert.True(M365Options.Bind(on, windows: true).Configured);
        Assert.False(M365Options.Bind(on, windows: false).TokenMode);
        Assert.False(M365Options.Bind(on, windows: false).Configured);
        Assert.False(M365Options.Bind(Config(("m365:testTokenMode", "true")), windows: true).TokenMode);
        Assert.False(M365Options.Bind(Config(("m365:enabled", "true")), windows: true).Configured);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    [InlineData("two words")]
    public async Task UnusableInitialValue_LeavesTheTokenMissing(string? initial)
    {
        var auth = new GraphExplorerTokenAuth(initial);

        Assert.Equal(("missing", true), (auth.Status.State, auth.Status.Open));
        Assert.Null(await auth.GetAccountAsync());
        await Assert.ThrowsAsync<M365AuthException>(() => auth.GetTokenAsync(["User.Read"], default));
    }

    [Fact]
    public async Task Token_IsOnlyHandedToTheCaller_AndSignOutClearsIt()
    {
        var events = new List<M365TokenStatus>();
        var auth = new GraphExplorerTokenAuth($" Bearer {Token} ", events.Add);

        Assert.Equal(Token, await auth.GetTokenAsync(["User.Read"], default));
        var account = await auth.GetAccountAsync();
        Assert.Equal(GraphExplorerTokenAuth.AccountName, account!.Name);
        Assert.DoesNotContain(Token, account.ToString());

        await auth.SignOutAsync();

        Assert.Equal("missing", auth.Status.State);
        Assert.Null(await auth.GetAccountAsync());
        Assert.DoesNotContain(Token, JsonSerializer.Serialize(events));
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task OnlyA401_InvalidatesTheToken(HttpStatusCode status)
    {
        var auth = new GraphExplorerTokenAuth(Token);
        var graph = new Graph { Status = () => status };
        var client = new GraphClient(auth, graph);

        await Assert.ThrowsAnyAsync<Exception>(() => client.GetAsync("v1.0/me", ["User.Read"], default));

        Assert.Equal(("unverified", false), (auth.Status.State, auth.Status.Open));
        Assert.Equal($"Bearer {Token}", Assert.Single(graph.Bearers));
    }

    [Fact]
    public async Task A401_StopsCalls_UntilANewTokenArrives()
    {
        var events = new List<M365TokenStatus>();
        var auth = new GraphExplorerTokenAuth(Token, events.Add);
        var graph = new Graph { Status = () => HttpStatusCode.Unauthorized };
        var client = new GraphClient(auth, graph);
        var counter = new M365MailCounter(Mode, auth, client);

        var error = await Assert.ThrowsAnyAsync<Exception>(() => client.GetAsync("v1.0/me", ["User.Read"], default));
        Assert.DoesNotContain(Token, error.ToString());
        Assert.True((await counter.GetAsync()).Stale);
        await Assert.ThrowsAsync<M365AuthException>(() => client.GetAsync("v1.0/me", ["User.Read"], default));
        Assert.Single(graph.Bearers);
        Assert.Equal(("rejected", true), (auth.Status.State, auth.Status.Open));
        Assert.Single(events);

        graph.Status = () => HttpStatusCode.OK;
        auth.SetToken("fake-second-token");
        var value = await counter.GetAsync();

        Assert.Equal((2, false), (value.Value, value.Stale));
        Assert.Equal("Bearer fake-second-token", graph.Bearers[^1]);
        Assert.Equal("ok", auth.Status.State);
    }

    [Fact]
    public async Task EveryNewToken_CountsAsAnotherAccount_AndLateAnswersAreIgnored()
    {
        var auth = new GraphExplorerTokenAuth(Token);
        var first = (await auth.GetAccountAsync())!.UserId;

        auth.SetToken("fake-second-token");
        auth.ReportStatus(Token, 401);

        Assert.NotEqual(first, (await auth.GetAccountAsync())!.UserId);
        Assert.Equal("unverified", auth.Status.State);
    }

    [Fact]
    public async Task AReplacedToken_GetsNeitherTheOldErrorNorTheOldCount()
    {
        var auth = new GraphExplorerTokenAuth(Token);
        var graph = new Graph();
        var client = new GraphClient(auth, graph);

        graph.Status = () =>
        {
            auth.SetToken("fake-second-token");
            return HttpStatusCode.Forbidden;
        };
        await Assert.ThrowsAsync<M365AuthException>(() => client.GetAsync("v1.0/me", ["User.Read"], default));
        Assert.Null(client.LastAuthError);

        graph.Status = () =>
        {
            auth.SetToken("fake-third-token");
            return HttpStatusCode.OK;
        };
        var value = await new M365MailCounter(Mode, auth, client).GetAsync();
        Assert.Equal((null, true), (value.Value, value.Stale));
    }

    // -- API -------------------------------------------------------------------------------

    private sealed class Logs : ILoggerProvider, ILogger
    {
        public readonly System.Collections.Concurrent.ConcurrentQueue<string> Lines = new();
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error,
            Func<TState, Exception?, string> format) => Lines.Enqueue(format(state, error) + error);
        public void Dispose() { }
    }

    [Fact]
    public async Task Endpoint_IsAbsent_WhenTheModeIsOff()
    {
        var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/m365/test-token", new { token = Token });

        Assert.False(response.IsSuccessStatusCode);
        Assert.Contains(response.StatusCode, new[] { HttpStatusCode.NotFound, HttpStatusCode.MethodNotAllowed });
        Assert.Equal(JsonValueKind.Null,
            (await client.GetFromJsonAsync<JsonElement>("/api/state")).GetProperty("m365Token").ValueKind);
    }

    [Fact]
    public async Task Endpoint_IsWriteOnly_Guarded_AndNeverEchoesTheToken()
    {
        // Own directories: this host caches M365 counters and must not share the fixture's
        // database. The eva-api collection runs serially, so swapping the variables is safe.
        using var data = new OwnDirectories();
        var graph = new Graph();
        var logs = new Logs();
        await using var host = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton(Mode);
                // UseSerilog replaces the logger factory, so an added provider would see nothing.
                services.AddSingleton<ILoggerFactory>(_ => LoggerFactory.Create(
                    logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(logs)));
                services.AddSingleton(sp => new GraphClient(sp.GetRequiredService<IM365Auth>(), graph));
            });
        });
        var client = host.CreateClient();
        var events = host.Services.GetRequiredService<EvaEventHub>().Subscribe();

        using var foreign = new HttpRequestMessage(HttpMethod.Post, "/api/m365/test-token")
        {
            Content = JsonContent.Create(new { token = Token }),
        };
        foreign.Headers.Add("Origin", "http://evil.example");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(foreign)).StatusCode);

        foreach (var bad in new[] { "{\"token\":\"  \"}", "{\"token\":\"" + Token, "[]",
                     "{\"token\":\"" + new string('a', 20_000) + "\"}" })
        {
            var refused = await client.PostAsync(
                "/api/m365/test-token", new StringContent(bad, Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.DoesNotContain(Token, await refused.Content.ReadAsStringAsync());
        }
        Assert.Empty(graph.Bearers);

        graph.Status = () => HttpStatusCode.Unauthorized;
        var rejected = await client.PostAsJsonAsync("/api/m365/test-token", new { token = Token });
        var texts = new List<string> { await rejected.Content.ReadAsStringAsync() };
        Assert.Contains("\"rejected\"", texts[0]);

        graph.Status = () => HttpStatusCode.OK;
        var accepted = await client.PostAsJsonAsync("/api/m365/test-token", new { token = Token });
        texts.Add(await accepted.Content.ReadAsStringAsync());
        Assert.Contains("\"ok\"", texts[^1]);
        Assert.All(graph.Paths, path => Assert.StartsWith("/v1.0/", path));

        texts.Add(await client.GetStringAsync("/api/m365/status"));
        Assert.Contains("\"tokenState\":\"ok\"", texts[^1]);
        texts.Add(await client.GetStringAsync("/api/state"));
        while (events.Reader.TryRead(out var frame))
            texts.Add(frame);
        Assert.Contains(texts, t => t.Contains("m365-token-state"));
        Assert.All(texts, t => Assert.DoesNotContain(Token, t));
        Assert.NotEmpty(logs.Lines);
        Assert.Contains(logs.Lines, line => line.Contains("/api/m365/test-token"));
        Assert.All(logs.Lines, line => Assert.DoesNotContain(Token, line));
    }

    private sealed class OwnDirectories : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), $"eva-token-test-{Guid.NewGuid():N}");
        private readonly Dictionary<string, string?> _previous = new();

        public OwnDirectories()
        {
            const string token = GraphExplorerTokenAuth.EnvironmentVariable;
            _previous[token] = Environment.GetEnvironmentVariable(token);
            Environment.SetEnvironmentVariable(token, null);
            foreach (var name in new[] { "CONFIG", "DATA", "VAULT" })
            {
                var key = $"EVA_{name}_DIR";
                _previous[key] = Environment.GetEnvironmentVariable(key);
                Environment.SetEnvironmentVariable(key, Path.Combine(_root, name));
            }
        }

        public void Dispose()
        {
            foreach (var (key, value) in _previous)
                Environment.SetEnvironmentVariable(key, value);
            TestDirectory.Delete(_root);
        }
    }

    // -- widget ----------------------------------------------------------------------------

    private sealed class TokenApi : IM365TokenApiClient
    {
        public List<string> Sent { get; } = [];
        public Func<M365TokenDto?> Answer { get; set; } = () => new("ok", 9, "a", false);

        public Task<M365TokenDto?> SetTokenAsync(string token, CancellationToken ct = default)
        {
            Sent.Add(token);
            return Task.FromResult(Answer());
        }
    }

    private sealed class Browser : IBrowserLauncher
    {
        public List<string> Urls { get; } = [];
        public void Open(string url) => Urls.Add(url);
        public void OpenSticky(string url) => Urls.Add(url);
    }

    [Fact]
    public async Task Dialog_OpensOncePerStateChange_StaysCancelled_AndClearsItsField()
    {
        var api = new TokenApi();
        var vm = new TokenPromptViewModel(api, new Browser());
        var opened = 0;
        vm.PropertyChanged += (_, e) => opened += e.PropertyName == nameof(vm.IsOpen) && vm.IsOpen ? 1 : 0;

        vm.Apply(new("missing", 1, "a", true));
        vm.Apply(new("missing", 1, "a", true));
        vm.Token = Token;
        vm.CancelCommand.Execute(null);
        vm.Apply(new("missing", 1, "a", true)); // the poll repeats it — stays closed
        Assert.Equal((false, 1, ""), (vm.IsOpen, opened, vm.Token));

        vm.Apply(new("missing", 2, "a", true)); // "Open token dialog" in the M365 status
        Assert.True(vm.IsOpen);

        api.Answer = () => new("rejected", 4, "a", true);
        vm.Token = Token;
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Equal((true, ""), (vm.IsOpen, vm.Token));
        Assert.NotNull(vm.Message);

        api.Answer = () => new("ok", 6, "a", false);
        vm.Token = Token;
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Equal((false, "", 2), (vm.IsOpen, vm.Token, opened));
        Assert.Equal([Token, Token], api.Sent);

        vm.Apply(new("missing", 1, "restarted-backend", true));
        Assert.True(vm.IsOpen);
        vm.Apply(null);
        Assert.False(vm.IsOpen);
    }
}
