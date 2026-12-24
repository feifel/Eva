using System.Diagnostics;
using System.Threading.Channels;
using Eva.Backend.Services.State;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Eva.Tests;

/// <summary>
/// QA-MAJOR-2 (review round): an open <c>/api/events</c> SSE stream used to make
/// Kestrel drain for the full <c>HostOptions.ShutdownTimeout</c> (30 s default) after
/// SIGTERM — <c>VoiceSidecarHost.DisposeAsync</c> never ran before an external kill
/// orphaned the sidecar (qa/out/phase3/runtime/sweep.log). The hub now completes every
/// subscription on ApplicationStopping (the SSE handler links the token into its loop)
/// and the drain is capped at 5 s, so shutdown is prompt.
///
/// <para>
/// The probe uses its OWN <see cref="WebApplicationFactory{TEntryPoint}"/> instance: the
/// test STOPS the host (which would break any factory shared with other tests). It joins
/// the <c>eva-api</c> collection: the process-global EVA_* env vars are the hermeticity
/// seam of EVERY host in the suite (EvaPaths reads them directly — no IConfiguration
/// layer), so this probe's swap must be SERIALIZED with the shared fixture and the
/// derived-host tests (OwnDirectories) — a parallel swap let a derived host boot into
/// the probe's directories and share its vault/cache (the startup rebuild then repaired
/// rows the derived test had corrupted — flaky 409/200). Save/restore (not null-out)
/// keeps the fixture's values intact for hosts that boot later.
/// </para>
/// </summary>
[Collection("eva-api")]
public sealed class SseShutdownTests : IAsyncLifetime
{
    private WebApplicationFactory<Program> _factory = null!;
    private string _root = string.Empty;
    private Dictionary<string, string?> _previous = new();

    public async Task InitializeAsync()
    {
        _root = Path.Combine(Path.GetTempPath(), $"eva-sse-shutdown-{Guid.NewGuid():N}");
        foreach (var key in new[] { "EVA_CONFIG_DIR", "EVA_DATA_DIR", "EVA_VAULT_DIR", "EVA_PORT" })
        {
            _previous[key] = Environment.GetEnvironmentVariable(key);
        }

        Environment.SetEnvironmentVariable("EVA_CONFIG_DIR", Path.Combine(_root, "config"));
        Environment.SetEnvironmentVariable("EVA_DATA_DIR", Path.Combine(_root, "data"));
        Environment.SetEnvironmentVariable("EVA_VAULT_DIR", Path.Combine(_root, "vault"));
        Environment.SetEnvironmentVariable("EVA_PORT", "5081");
        _factory = new WebApplicationFactory<Program>();
        await Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        foreach (var (key, value) in _previous)
            Environment.SetEnvironmentVariable(key, value);
        TestDirectory.Delete(_root);
        return _factory.DisposeAsync().AsTask();
    }

    // -- hub mechanics (no host) -----------------------------------------------------

    [Fact]
    public async Task Hub_Shutdown_CompletesSubscriberChannels_AndCancelsToken()
    {
        var hub = new EvaEventHub();
        var channel = hub.Subscribe();
        hub.Publish(ServerEvent.Heartbeat());

        hub.Shutdown();
        hub.Shutdown(); // idempotent

        Assert.True(hub.ShutdownToken.IsCancellationRequested);
        while (channel.Reader.TryRead(out _)) { } // drain the buffered frame
        Assert.True(channel.Reader.Completion.IsCompleted); // readers end instead of hanging
    }

    // -- host probe -------------------------------------------------------------------

    [Fact]
    public void HostOptions_ShutdownTimeout_IsCappedAt5Seconds()
    {
        // QA-MAJOR-2 backstop: even if some other in-flight request lingers, the
        // graceful drain may never exceed 5 s (was: 30 s default).
        var options = _factory.Services.GetRequiredService<IOptions<HostOptions>>().Value;
        Assert.True(options.ShutdownTimeout <= TimeSpan.FromSeconds(5),
            $"ShutdownTimeout is {options.ShutdownTimeout.TotalSeconds:0.#} s — must be <= 5 s");
    }

    /// <summary>
    /// The controlled probe: open an SSE stream, trigger application shutdown
    /// (the SIGTERM equivalent), and assert the stream ENDS PROMPTLY instead of
    /// holding the drain. Pre-fix this hung until the client gave up (30 s drain →
    /// external kill → orphaned sidecar).
    /// </summary>
    [Fact]
    public async Task OpenSseStream_ApplicationStopping_StreamEndsPromptly()
    {
        var client = _factory.CreateClient();
        using var connectCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var response = await client.GetAsync("/api/events", HttpCompletionOption.ResponseHeadersRead, connectCts.Token);
        response.EnsureSuccessStatusCode();
        await using var stream = response.Content.ReadAsStream(connectCts.Token);
        using var reader = new StreamReader(stream);

        // First frame proves the stream is live before we pull the rug.
        var first = await reader.ReadLineAsync(connectCts.Token);
        Assert.StartsWith("data: ", first, StringComparison.Ordinal);

        // SIGTERM equivalent — fire ApplicationStopping.
        var lifetime = _factory.Services.GetRequiredService<IHostApplicationLifetime>();
        var sw = Stopwatch.StartNew();
        lifetime.StopApplication();

        using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var endedAtEof = true;
        try
        {
            while (await reader.ReadLineAsync(readCts.Token) is not null) { } // drain until EOF
        }
        catch (OperationCanceledException)
        {
            endedAtEof = false;
        }
        sw.Stop();

        Assert.True(endedAtEof,
            "the SSE stream did not end within 5 s after ApplicationStopping (QA-MAJOR-2 regression)");
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5),
            $"the SSE stream ended only after {sw.Elapsed.TotalSeconds:0.#} s");
    }
}
