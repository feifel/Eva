using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Eva.Backend.Abstractions;
using Eva.Backend.Api;
using Eva.Backend.Services.Llm;
using Eva.Backend.Services.Secrets;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Tests;

internal sealed class MemorySecretStore : ISecretStore
{
    public Dictionary<string, string> Entries { get; } = [];
    public bool CanWrite => true;
    public string? TryRead(string name) => Entries.GetValueOrDefault(name);
    public void Write(string name, string secret) => Entries[name] = secret;
    public void Delete(string name) => Entries.Remove(name);
}

/// <summary>Answers in order; records "URL body" per request.</summary>
internal sealed class ScriptedHttp(params string[] answers) : HttpMessageHandler
{
    private readonly Queue<string> _answers = new(answers);
    public List<string> Requests { get; } = [];
    public Action? OnRequest { get; init; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
        Requests.Add($"{request.RequestUri} {body}");
        OnRequest?.Invoke();
        ct.ThrowIfCancellationRequested();
        var answer = _answers.Dequeue();
        if (answer == "timeout")
            throw new TaskCanceledException("HTTP timeout");
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(answer, Encoding.UTF8, "application/json"),
        };
    }
}

public sealed class GitHubAuthServiceTests
{
    private const string DeviceCode =
        """{"device_code":"dev","user_code":"AB-12","verification_uri":"https://github.com/login/device","expires_in":900,"interval":5}""";

    private readonly MemorySecretStore _secrets = new();
    private readonly List<TimeSpan> _waits = [];

    private GitHubAuthService Service(ScriptedHttp http, string? clientId = "cid", ISecretStore? secrets = null) =>
        new(new GitHubCopilotOptions(ClientId: clientId), secrets ?? _secrets, http,
            (wait, _) => { _waits.Add(wait); return Task.CompletedTask; });

    [Fact]
    public async Task DeviceFlow_HonoursSlowDown_AndStoresTokenInSecretStore()
    {
        var http = new ScriptedHttp(DeviceCode,
            """{"error":"authorization_pending"}""",
            """{"error":"slow_down"}""",
            """{"access_token":"gho_a","token_type":"bearer"}""",
            """{"login":"octo"}""");
        using var auth = Service(http);

        var signIn = await auth.StartSignInAsync();
        await auth.Completion;

        Assert.Equal("AB-12", signIn.UserCode);
        Assert.Equal([5, 5, 10], _waits.Select(w => (int)w.TotalSeconds));
        Assert.Contains("client_id=cid", http.Requests[0]);
        Assert.True(auth.IsSignedIn);
        Assert.Equal("octo", auth.Login);
        Assert.Null(auth.Pending);
        Assert.Null(auth.LastError);
        Assert.Equal("gho_a", await auth.GetAccessTokenAsync());
        Assert.Contains("gho_a", _secrets.Entries[SecretNames.GitHubCopilotTokens]);

        auth.SignOut();
        Assert.False(auth.IsSignedIn);
        Assert.Empty(_secrets.Entries);
    }

    [Fact]
    public async Task DeviceFlow_Denied_ReportsErrorAndStoresNothing()
    {
        using var auth = Service(new ScriptedHttp(DeviceCode,
            """{"error":"access_denied","error_description":"The user denied."}"""));

        await auth.StartSignInAsync();
        await auth.Completion;

        Assert.Equal("The user denied.", auth.LastError);
        Assert.False(auth.IsSignedIn);
        Assert.Empty(_secrets.Entries);
    }

    [Fact]
    public async Task ExpiredToken_IsRefreshedWithoutClientSecret()
    {
        var http = new ScriptedHttp(DeviceCode,
            """{"access_token":"ghu_old","refresh_token":"ghr_1","expires_in":60}""",
            """{"login":"octo"}""",
            """{"access_token":"ghu_new","refresh_token":"ghr_2","expires_in":28800}""");
        using var auth = Service(http);
        await auth.StartSignInAsync();
        await auth.Completion;

        Assert.Equal("ghu_new", await auth.GetAccessTokenAsync());
        Assert.Equal("ghu_new", await auth.GetAccessTokenAsync());
        Assert.Contains("grant_type=refresh_token", http.Requests[^1]);
        Assert.DoesNotContain("client_secret", http.Requests[^1]);
        Assert.Equal("octo", auth.Login);
    }

    [Fact]
    public async Task SignIn_WithoutClientIdOrSecureStore_IsRefusedWithoutNetwork()
    {
        var http = new ScriptedHttp();
        using var noClient = Service(http, clientId: null);
        using var noStore = Service(http, secrets: new NullSecretStore());

        await Assert.ThrowsAsync<GitHubAuthException>(() => noClient.StartSignInAsync());
        await Assert.ThrowsAsync<GitHubAuthException>(() => noStore.StartSignInAsync());
        Assert.False(noStore.CanStoreTokens);
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task HttpTimeoutWhilePolling_IsTransient()
    {
        var http = new ScriptedHttp(DeviceCode, "timeout",
            """{"access_token":"gho_a"}""", """{"login":"octo"}""");
        using var auth = Service(http);

        await auth.StartSignInAsync();
        await auth.Completion;

        Assert.True(auth.IsSignedIn);
    }

    [Fact]
    public async Task Refresh_IgnoresCallerCancellation_SoTheRotatedTokenIsKept()
    {
        _secrets.Write(SecretNames.GitHubCopilotTokens,
            """{"AccessToken":"old","RefreshToken":"ghr_1","ExpiresAt":"2000-01-01T00:00:00+00:00"}""");
        using var cts = new CancellationTokenSource();
        var http = new ScriptedHttp("""{"access_token":"new","refresh_token":"ghr_2","expires_in":28800}""")
        {
            OnRequest = cts.Cancel,
        };
        using var auth = Service(http);

        await auth.GetAccessTokenAsync(cts.Token);

        Assert.Contains("ghr_2", _secrets.Entries[SecretNames.GitHubCopilotTokens]);
    }

    [WindowsFact]
    public void CredentialManager_WriteReadDelete()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var store = new WindowsCredentialSecretStore();
        var name = $"Eva/test/{Guid.NewGuid():N}";
        try
        {
            store.Write(name, "first");
            store.Write(name, "second ü");
            Assert.Equal("second ü", store.TryRead(name));
        }
        finally
        {
            store.Delete(name);
        }
        Assert.Null(store.TryRead(name));
        store.Delete(name); // missing entry is not an error
    }
}

public sealed class GitHubCopilotProviderTests
{
    private sealed class FakeRuntime : ICopilotRuntime
    {
        public CopilotTurn? Turn { get; private set; }
        public bool IsAvailable => true;

        public async IAsyncEnumerable<string> StreamAsync(CopilotTurn turn, [EnumeratorCancellation] CancellationToken ct)
        {
            Turn = turn;
            await Task.Yield();
            yield return "Hel";
            yield return "lo";
        }
    }

    private static GitHubCopilotProvider Provider(GitHubCopilotOptions options, ICopilotRuntime runtime, ISecretStore secrets) =>
        new(options, new GitHubAuthService(options, secrets, new ScriptedHttp()), runtime);

    private static readonly LlmRequest Request = new(
        [new("system", "Wiki context"), new("user", "one"), new("assistant", "two"), new("user", "three")]);

    private static MemorySecretStore SignedIn()
    {
        var secrets = new MemorySecretStore();
        secrets.Write(SecretNames.GitHubCopilotTokens, """{"AccessToken":"gho_x"}""");
        return secrets;
    }

    [Fact]
    public async Task Streams_WithStoredToken_AndHistory()
    {
        var runtime = new FakeRuntime();
        var provider = Provider(new GitHubCopilotOptions(Model: "m"), runtime, SignedIn());

        var chunks = new List<LlmChunk>();
        await foreach (var chunk in provider.StreamAsync(Request))
            chunks.Add(chunk);

        Assert.Equal(["Hel", "lo", null], chunks.Select(c => c.Text));
        Assert.True(chunks[^1].IsFinal);
        var turn = runtime.Turn!;
        Assert.Equal("gho_x", turn.Token);
        Assert.Equal("m", turn.Model);
        Assert.Equal("Wiki context", turn.SystemPrompt);
        Assert.Contains("[user]\none", turn.Prompt);
        Assert.Contains("[assistant]\ntwo", turn.Prompt);
        Assert.EndsWith("three", turn.Prompt);
    }

    [Fact]
    public async Task SignedOut_Throws_AndNeverReachesTheRuntime()
    {
        var runtime = new FakeRuntime();
        var provider = Provider(new GitHubCopilotOptions(), runtime, new MemorySecretStore());

        await Assert.ThrowsAsync<GitHubAuthException>(() => provider.CompleteAsync(Request));
        Assert.Null(runtime.Turn);
    }

    [Fact]
    public async Task Images_AreRejected()
    {
        var runtime = new FakeRuntime();
        var provider = Provider(new GitHubCopilotOptions(), runtime, SignedIn());
        var request = Request with { Attachments = [new LlmAttachment("image", ImageBytes: [1])] };

        await Assert.ThrowsAsync<NotSupportedException>(() => provider.CompleteAsync(request));
        Assert.False(provider.Info.SupportsVision);
        Assert.Null(runtime.Turn);
    }

    [Fact]
    public async Task BackgroundCalls_AreOffByDefault()
    {
        var runtime = new FakeRuntime();
        var request = Request with { Background = true };

        await Assert.ThrowsAsync<BackgroundLlmDisabledException>(
            () => Provider(new GitHubCopilotOptions(), runtime, SignedIn()).CompleteAsync(request));
        Assert.Null(runtime.Turn);

        var allowed = Provider(new GitHubCopilotOptions(BackgroundCalls: true), runtime, SignedIn());
        Assert.Equal("Hello", (await allowed.CompleteAsync(request)).Text);
    }

    [Theory]
    [InlineData(null, null, true, "mock")]
    [InlineData("llm:githubCopilot:clientId", "cid", true, "github-copilot")]
    [InlineData("llm:githubCopilot:clientId", "cid", false, "mock")]
    [InlineData("llm:openaiCompat:baseUrl", "http://127.0.0.1:1/v1", true, "openai-compat")]
    public void Auto_SelectsByConfigurationAndSecretStore(string? key, string? value, bool store, string expected)
    {
        var values = new Dictionary<string, string?> { ["llm:provider"] = "auto" };
        if (key is not null)
            values[key] = value;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();

        Assert.Equal(expected, LlmProviderFactory.SelectProvider(configuration, store));
    }
}

[Collection("eva-api")]
public sealed class LlmApiTests(EvaApiFactory factory)
{
    [Fact]
    public async Task Status_DefaultsToMock_AndSignInNeedsClientId()
    {
        using var client = factory.CreateClient();

        var status = await client.GetFromJsonAsync<LlmStatusDto>("/api/llm/status", JsonSerializerOptions.Web);
        using var signIn = await client.PostAsync("/api/llm/github/signin", null);

        Assert.Equal("mock", status!.Provider);
        Assert.False(status.GitHub.SignedIn);
        Assert.False(status.GitHub.SecretStoreAvailable);
        Assert.Equal(HttpStatusCode.Conflict, signIn.StatusCode);
    }

    [Theory]
    [InlineData("/api/llm/github/signin")]
    [InlineData("/api/llm/github/signout")]
    public async Task SignInAndOut_RejectForeignOrigins(string path)
    {
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.Add("Origin", "http://evil.example");

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }
}

[Collection("eva-api")]
public sealed class M365ApiTests(EvaApiFactory factory)
{
    [Fact]
    public async Task Status_DefaultsToOff_AndSignInIsRefused()
    {
        using var client = factory.CreateClient();

        var status = await client.GetFromJsonAsync<M365StatusDto>("/api/m365/status", JsonSerializerOptions.Web);
        using var signIn = await client.PostAsync("/api/m365/signin", null);
        using var foreign = new HttpRequestMessage(HttpMethod.Post, "/api/m365/signin");
        foreign.Headers.Add("Origin", "http://evil.example");
        using var rejected = await client.SendAsync(foreign);

        Assert.False(status!.Enabled);
        Assert.False(status.SignedIn);
        Assert.False(status.BackgroundPolling);
        Assert.Equal(HttpStatusCode.Conflict, signIn.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, rejected.StatusCode);
    }
}
