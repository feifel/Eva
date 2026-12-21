using Eva.Backend.Api;
using Microsoft.AspNetCore.Http;

namespace Eva.Tests;

/// <summary>Origin guard incl. port (MAJOR 1) + DNS-rebinding defense (M1): same
/// scheme+host+port passes, anything else — including a same-name host on a different
/// port — is rejected with 403. A request whose own Host is not loopback is rejected
/// even when its Origin "matches" it (post-rebind same-origin).</summary>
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

    // -- M1: DNS rebinding -------------------------------------------------------
    // After a rebind, evil.example resolves to 127.0.0.1, so the attacker's page
    // becomes "same-origin" and the Origin-equality check alone would pass it.

    [Fact]
    public async Task Rebinding_OriginMatchesForeignHost_IsRejected403()
    {
        // Origin and Host agree (both evil.example:5080) — still rejected, because
        // the request's own host is not loopback.
        Assert.Equal(403, await InvokeWithOrigin("http://evil.example:5080", "evil.example", 5080));
    }

    [Fact]
    public async Task Rebinding_HeaderlessGetToForeignHost_IsRejected403()
    {
        // Same-origin GETs carry no Origin header at all — the loopback host check
        // must still reject them.
        Assert.Equal(403, await InvokeWithOrigin(null, "evil.example", 5080));
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("LOCALHOST")]          // case-insensitive
    [InlineData("::1")]
    [InlineData("[::1]")]              // bracketed IPv6 tolerated
    public async Task LoopbackHostsWithoutOrigin_AreAllowed(string host)
    {
        Assert.Equal(200, await InvokeWithOrigin(null, host, 5080));
    }
}
