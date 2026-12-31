using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Eva.Backend.Services.Llm;

/// <summary>One search turn's strictly local SDK transport. Only Eva can reach the configured upstream.</summary>
internal sealed class StrataOpenAiRelay : IAsyncDisposable
{
    private const string CompletionsPath = "/v1/chat/completions";
    private readonly IHost _host;
    private readonly HttpClient _client;

    private StrataOpenAiRelay(IHost host, HttpClient client, string baseUrl, string key)
    {
        _host = host;
        _client = client;
        BaseUrl = baseUrl;
        Key = key;
    }

    internal string BaseUrl { get; }
    internal string Key { get; }

    internal static bool TryGetUpstream(string baseUrl, out Uri upstream)
    {
        upstream = null!;
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http") ||
            uri.HostNameType is not (UriHostNameType.IPv4 or UriHostNameType.IPv6) ||
            !IPAddress.TryParse(uri.IdnHost.Trim('[', ']'), out var ip) || !IPAddress.IsLoopback(ip) ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            return false;
        upstream = new Uri(uri.AbsoluteUri.TrimEnd('/') + "/chat/completions");
        return true;
    }

    internal static async Task<StrataOpenAiRelay> StartAsync(OpenAiCompatOptions options, CancellationToken ct)
    {
        if (!TryGetUpstream(options.BaseUrl, out var upstream))
            throw new InvalidOperationException("Strata search requires a numeric loopback endpoint.");

        var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var http = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
        }) { Timeout = Timeout.InfiniteTimeSpan };

        IHost? host = null;
        try
        {
            host = new HostBuilder().ConfigureLogging(logging => logging.ClearProviders())
                .ConfigureWebHost(web => web.UseSetting(WebHostDefaults.PreventHostingStartupKey, "true")
                    .PreferHostingUrls(false)
                    .UseKestrel(server =>
                    {
                        server.Listen(IPAddress.Loopback, 0);
                        server.AddServerHeader = false;
                        server.Limits.MaxRequestBodySize = 4 * 1024 * 1024;
                    })
                    .Configure(app => app.Run(context => ForwardAsync(context, http, upstream, options.ApiKey, key, ct))),
                    settings => settings.SuppressEnvironmentConfiguration = true)
                .Build();
            await host.StartAsync(ct).ConfigureAwait(false);
            var listener = host.Services.GetRequiredService<IServer>().Features
                .Get<IServerAddressesFeature>()!.Addresses.Single();
            if (!Uri.TryCreate(listener, UriKind.Absolute, out var bound) || bound.Scheme != "http" ||
                bound.Host != "127.0.0.1" || bound.Port == 0)
                throw new InvalidOperationException("The Strata search relay did not bind to loopback.");
            return new StrataOpenAiRelay(host, http, new Uri(bound, "/v1").AbsoluteUri, key);
        }
        catch
        {
            host?.Dispose();
            http.Dispose();
            throw;
        }
    }

    private static async Task ForwardAsync(HttpContext context, HttpClient client, Uri upstream,
        string? upstreamKey, string key, CancellationToken turnCancellation)
    {
        if (!HttpMethods.IsPost(context.Request.Method) || context.Request.Path != CompletionsPath ||
            context.Request.QueryString.HasValue)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        if (!string.Equals(context.Request.Headers.Authorization, $"Bearer {key}", StringComparison.Ordinal))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, turnCancellation);
        var ct = cancellation.Token;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, upstream) { Content = new StreamContent(context.Request.Body) };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            request.Content.Headers.ContentLength = context.Request.ContentLength;
            if (!string.IsNullOrWhiteSpace(upstreamKey))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", upstreamKey);

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                // Never relay redirect locations, upstream challenge headers or upstream diagnostic bodies.
                context.Response.StatusCode = StatusCodes.Status502BadGateway;
                return;
            }
            context.Response.ContentType = response.Content.Headers.ContentType?.MediaType == "text/event-stream"
                ? "text/event-stream" : "application/json";
            await response.Content.CopyToAsync(context.Response.Body, ct).ConfigureAwait(false);
        }
        catch (Exception) when (!context.Response.HasStarted)
        {
            context.Response.StatusCode = StatusCodes.Status502BadGateway;
        }
        catch (Exception)
        {
            context.Abort(); // A partial completion must not look like a successful response.
        }
    }

    public async ValueTask DisposeAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await _host.StopAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
        finally
        {
            _host.Dispose();
            _client.Dispose();
        }
    }
}
