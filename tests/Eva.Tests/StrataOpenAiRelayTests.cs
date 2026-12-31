using System.Net;
using System.Net.Http.Headers;
using System.Text;

using Eva.Backend.Services.Llm;
using Eva.Backend.Services.Processes;

namespace Eva.Tests;

public sealed class StrataOpenAiRelayTests
{
    [Theory]
    [InlineData("http://127.0.0.1:8080/v1", true)]
    [InlineData("http://[::1]:8080/v1", true)]
    [InlineData("http://localhost:8080/v1", false)]
    [InlineData("http://192.168.1.2:8080/v1", false)]
    [InlineData("https://example.com/v1", false)]
    public void UpstreamMustBeNumericLoopback(string url, bool permitted) =>
        Assert.Equal(permitted, StrataOpenAiRelay.TryGetUpstream(url, out _));

    [Fact]
    public async Task RelayNeverFollowsUpstreamRedirectOrForwardsCallerHeaders()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        var upstreamPort = PortAllocator.FindFreePort();
        var upstreamUrl = $"http://127.0.0.1:{upstreamPort}";
        var redirected = 0;
        using var upstream = new HttpListener();
        upstream.Prefixes.Add(upstreamUrl + "/");
        upstream.Start();
        var received = new TaskCompletionSource<(string? Path, string? Auth, string? Cookie, string? Extra, string Body)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var serve = ServeAsync();
        async Task ServeAsync()
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var context = await upstream.GetContextAsync().WaitAsync(ct);
                    if (context.Request.Url?.AbsolutePath == "/victim")
                    {
                        Interlocked.Increment(ref redirected);
                        context.Response.StatusCode = 200;
                    }
                    else
                    {
                        using var reader = new StreamReader(context.Request.InputStream);
                        received.TrySetResult((context.Request.Url?.AbsolutePath, context.Request.Headers["Authorization"],
                            context.Request.Headers["Cookie"], context.Request.Headers["X-Caller-Only"],
                            await reader.ReadToEndAsync(ct)));
                        context.Response.StatusCode = 307;
                        context.Response.RedirectLocation = upstreamUrl + "/victim";
                    }
                    context.Response.Close();
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }

        try
        {
            await using var relay = await StrataOpenAiRelay.StartAsync(new OpenAiCompatOptions(
                upstreamUrl + "/custom/v1", ApiKey: "upstream-key"), ct);
            using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false });
            var relayUrl = relay.BaseUrl + "/chat/completions";
            using var unauthenticated = await client.PostAsync(relayUrl, new StringContent("{}"), ct);
            Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
            Assert.False(received.Task.IsCompleted);

            const string body = """{"messages":[{"role":"user","content":"synthetic prompt"}]}""";
            using var request = new HttpRequestMessage(HttpMethod.Post, relayUrl)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", relay.Key);
            request.Headers.TryAddWithoutValidation("Cookie", "session=not-forwarded");
            request.Headers.TryAddWithoutValidation("X-Caller-Only", "not-forwarded");
            using var response = await client.SendAsync(request, ct);

            Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
            Assert.Null(response.Headers.Location);
            Assert.Equal("", await response.Content.ReadAsStringAsync(ct));
            Assert.Equal(("/custom/v1/chat/completions", "Bearer upstream-key", null, null, body),
                await received.Task.WaitAsync(ct));
            Assert.Equal(0, Volatile.Read(ref redirected));
        }
        finally
        {
            timeout.Cancel();
            await serve;
        }
    }
}
