using Eva.Backend.Api;
using Microsoft.AspNetCore.Http;

namespace Eva.Tests;

/// <summary>Origin guard incl. port (MAJOR 1): same scheme+host+port passes, anything
/// else — including a same-name host on a different port — is rejected with 403.</summary>
public sealed class LocalOriginMiddlewareTests
{
    private static async Task<int> InvokeWithOrigin(string? origin, string host, int? port)
    {
        var middleware = new LocalOriginMiddleware(_ => Task.CompletedTask);
        var context = new DefaultHttpContext();
        context.Request.Scheme = "http";
        context.Request.Host = port.HasValue ? new HostString(host, port.Value) : new HostString(host);
        if (origin is not null)
            context.Request.Headers.Origin = origin;
        context.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(context);
        return context.Response.StatusCode;
    }

    [Theory]
    [InlineData("http://127.0.0.1:5080", "127.0.0.1", 5080, 200)]   // exact match
    [InlineData("http://localhost", "localhost", null, 200)]        // both default-port
    [InlineData("HTTP://Localhost:5080", "localhost", 5080, 200)]   // case-insensitive
    [InlineData("http://localhost:3000", "localhost", 5080, 403)]   // different port, same name
    [InlineData("http://127.0.0.1:3000", "127.0.0.1", 5080, 403)]   // different port
    [InlineData("http://evil.example", "127.0.0.1", 5080, 403)]     // foreign host
    [InlineData("http://127.0.0.1", "127.0.0.1", 5080, 403)]        // missing port vs explicit
    [InlineData("file:///etc", "127.0.0.1", 5080, 403)]             // non-http scheme
    public async Task Origin_IsAllowed_Only_When_ItMatchesTheRequestOrigin(string origin, string host, int? port, int expected)
    {
        Assert.Equal(expected, await InvokeWithOrigin(origin, host, port));
    }

    [Fact]
    public async Task MissingOriginHeader_IsAllowed()
    {
        // curl / native clients / navigations carry no Origin header.
        Assert.Equal(200, await InvokeWithOrigin(null, "127.0.0.1", 5080));
    }
}
