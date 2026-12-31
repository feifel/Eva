using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Eva.Backend.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Llm;

/// <summary>The sign-in the user still has to complete in the browser.</summary>
public sealed record DeviceSignIn(string UserCode, string VerificationUri, DateTimeOffset ExpiresAt);

/// <summary>Raised when sign-in cannot start or a stored sign-in can no longer be used.</summary>
public sealed class GitHubAuthException(string message) : Exception(message);

/// <summary>
/// GitHub OAuth device flow and token lifecycle (documented endpoints only; no client
/// secret). Tokens live exclusively in <see cref="ISecretStore"/> and are never logged or
/// returned by the API.
/// </summary>
public sealed class GitHubAuthService : IDisposable
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(5);

    private sealed record Tokens(
        string AccessToken, string? RefreshToken = null, DateTimeOffset? ExpiresAt = null, string? Login = null);

    private readonly GitHubCopilotOptions _options;
    private readonly ISecretStore _secrets;
    private readonly HttpClient _http;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _sync = new();
    private CancellationTokenSource? _pollCts;
    private DeviceSignIn? _pending;
    private string? _lastError;

    public GitHubAuthService(
        GitHubCopilotOptions options,
        ISecretStore secrets,
        HttpMessageHandler? handler = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        TimeProvider? time = null,
        ILogger? logger = null)
    {
        _options = options;
        _secrets = secrets;
        _http = new HttpClient(handler ?? new SocketsHttpHandler(), disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(30),
        };
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Eva", "0.1"));
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _delay = delay ?? Task.Delay;
        _time = time ?? TimeProvider.System;
        _logger = logger ?? NullLogger.Instance;
    }

    public bool CanStoreTokens => _secrets.CanWrite;
    public bool IsSignedIn => Load() is not null;
    internal bool CanSupplyToken => Load() is { } tokens &&
        (tokens.ExpiresAt is not { } expires || expires - RefreshMargin > _time.GetUtcNow() ||
         tokens.RefreshToken is not null && _options.ClientId is not null);
    public string? Login => Load()?.Login;
    public DeviceSignIn? Pending { get { lock (_sync) return _pending; } }
    public string? LastError { get { lock (_sync) return _lastError; } }

    /// <summary>The background poll of the current sign-in (awaitable by tests).</summary>
    public Task Completion { get; private set; } = Task.CompletedTask;

    /// <summary>Requests a device code and starts polling for the user's approval.</summary>
    public async Task<DeviceSignIn> StartSignInAsync(CancellationToken ct = default)
    {
        if (_options.ClientId is not { } clientId)
            throw new GitHubAuthException("llm:githubCopilot:clientId is not configured.");
        if (!_secrets.CanWrite)
            throw new GitHubAuthException("No secure credential store on this platform — sign-in is unavailable.");

        var json = await PostAsync("https://github.com/login/device/code",
            new() { ["client_id"] = clientId, ["scope"] = _options.Scope }, ct).ConfigureAwait(false);

        var deviceCode = Text(json, "device_code");
        var userCode = Text(json, "user_code");
        var uri = Text(json, "verification_uri");
        if (deviceCode is null || userCode is null || uri is null ||
            !uri.StartsWith("https://github.com/", StringComparison.Ordinal))
            throw new GitHubAuthException(Describe(json));

        var signIn = new DeviceSignIn(userCode, uri,
            _time.GetUtcNow().AddSeconds(Number(json, "expires_in") ?? 900));
        var interval = TimeSpan.FromSeconds(Math.Max(1, Number(json, "interval") ?? 5));

        var cts = new CancellationTokenSource();
        lock (_sync)
        {
            _pollCts?.Cancel();
            _pollCts = cts;
            _pending = signIn;
            _lastError = null;
        }
        Completion = PollAsync(clientId, deviceCode, interval, signIn, cts.Token);
        return signIn;
    }

    /// <summary>Deletes the stored tokens and abandons a pending sign-in.</summary>
    public void SignOut()
    {
        lock (_sync)
        {
            _pollCts?.Cancel();
            _pending = null;
            _lastError = null;
            if (_secrets.CanWrite)
                _secrets.Delete(SecretNames.GitHubCopilotTokens);
        }
    }

    /// <summary>A usable access token (refreshed when about to expire), or null when signed out.</summary>
    public async Task<string?> GetAccessTokenAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var tokens = Load();
            if (tokens is null)
                return null;
            if (tokens.ExpiresAt is not { } expires || expires - RefreshMargin > _time.GetUtcNow())
                return tokens.AccessToken;
            if (tokens.RefreshToken is null || _options.ClientId is not { } clientId)
                throw new GitHubAuthException("The GitHub sign-in has expired — sign in again.");

            // Not cancellable: GitHub rotates the refresh token, so an abandoned answer
            // would lose the sign-in. The HTTP timeout still bounds it.
            var json = await PostAsync("https://github.com/login/oauth/access_token", new()
            {
                ["client_id"] = clientId,
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = tokens.RefreshToken,
            }, CancellationToken.None).ConfigureAwait(false);
            var renewed = Parse(json, tokens.Login)
                ?? throw new GitHubAuthException("The GitHub sign-in could not be renewed — sign in again.");
            lock (_sync)
            {
                // A sign-out (or a new sign-in) that raced the refresh wins.
                if (Load()?.RefreshToken != tokens.RefreshToken)
                    return null;
                Save(renewed);
            }
            return renewed.AccessToken;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        lock (_sync)
            _pollCts?.Cancel();
        _http.Dispose();
    }

    private async Task PollAsync(
        string clientId, string deviceCode, TimeSpan interval, DeviceSignIn signIn, CancellationToken ct)
    {
        string? error = "The sign-in code expired — start again.";
        try
        {
            while (_time.GetUtcNow() < signIn.ExpiresAt)
            {
                await _delay(interval, ct).ConfigureAwait(false);
                JsonNode? json;
                try
                {
                    json = await PostAsync("https://github.com/login/oauth/access_token", new()
                    {
                        ["client_id"] = clientId,
                        ["device_code"] = deviceCode,
                        ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
                    }, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is HttpRequestException ||
                                           ex is OperationCanceledException && !ct.IsCancellationRequested)
                {
                    continue; // transient — keep polling until the code expires
                }

                if (Parse(json, null) is { } tokens)
                {
                    tokens = tokens with { Login = await FetchLoginAsync(tokens.AccessToken, ct).ConfigureAwait(false) };
                    lock (_sync)
                    {
                        ct.ThrowIfCancellationRequested();
                        Save(tokens);
                    }
                    error = null;
                    _logger.LogInformation("GitHub sign-in completed");
                    break;
                }

                var code = Text(json, "error");
                if (code == "slow_down")
                    interval += TimeSpan.FromSeconds(5);
                else if (code != "authorization_pending")
                {
                    error = Describe(json);
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return; // superseded or signed out — that caller owns the state
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "GitHub sign-in failed");
            error = "Sign-in failed: " + ex.Message;
        }

        lock (_sync)
        {
            if (!ReferenceEquals(_pending, signIn))
                return;
            _pending = null;
            _lastError = error;
        }
    }

    private async Task<string?> FetchLoginAsync(string token, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/user");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            return response.IsSuccessStatusCode
                ? Text(JsonNode.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false)), "login")
                : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException ||
                                   ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return null; // cosmetic only
        }
    }

    private async Task<JsonNode?> PostAsync(string url, Dictionary<string, string> form, CancellationToken ct)
    {
        using var content = new FormUrlEncodedContent(form);
        using var response = await _http.PostAsync(url, content, ct).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        try
        {
            return JsonNode.Parse(body);
        }
        catch (JsonException)
        {
            // e.g. a corporate web filter's block page
            throw new HttpRequestException($"GitHub answered {(int)response.StatusCode} without JSON.");
        }
    }

    private Tokens? Parse(JsonNode? json, string? login) =>
        Text(json, "access_token") is { } access
            ? new Tokens(access, Text(json, "refresh_token"),
                Number(json, "expires_in") is { } s ? _time.GetUtcNow().AddSeconds(s) : null, login)
            : null;

    private Tokens? Load()
    {
        var raw = _secrets.TryRead(SecretNames.GitHubCopilotTokens);
        if (raw is null)
            return null;
        try
        {
            var tokens = JsonSerializer.Deserialize<Tokens>(raw);
            return string.IsNullOrEmpty(tokens?.AccessToken) ? null : tokens;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void Save(Tokens tokens) =>
        _secrets.Write(SecretNames.GitHubCopilotTokens, JsonSerializer.Serialize(tokens));

    private static string Describe(JsonNode? json) =>
        Text(json, "error_description") ?? Text(json, "error") ?? "Unexpected answer from GitHub.";

    private static string? Text(JsonNode? json, string name) =>
        (json as JsonObject)?[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static int? Number(JsonNode? json, string name) =>
        (json as JsonObject)?[name] is JsonValue v && v.TryGetValue<int>(out var n) ? n : null;
}
