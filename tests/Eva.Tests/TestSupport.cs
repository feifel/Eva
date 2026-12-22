using System.Net;

namespace Eva.Tests;

/// <summary>
/// Tests that rewrite process-global environment (PATH, EVA_* vars) or spawn child
/// processes live in this collection. With <c>DisableParallelization</c> the collection
/// never runs alongside any other collection, so a PATH rewrite here can never race a
/// process spawn (or an env read) somewhere else in the suite.
/// </summary>
[CollectionDefinition("SerialEnv", DisableParallelization = true)]
public sealed class SerialEnvCollection;

/// <summary>
/// In-memory HTTP fake — the OpenAiCompatProviderTests pattern, shared so download /
/// health-gate tests can run with zero network access.
/// </summary>
public sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
{
    public List<HttpRequestMessage> Requests { get; } = [];

    public int RequestCount { get { lock (Requests) return Requests.Count; } }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        lock (Requests) Requests.Add(request);
        return Task.FromResult(responder(request));
    }

    public static HttpResponseMessage Ok(byte[]? body = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK);
        if (body is not null) response.Content = new ByteArrayContent(body);
        return response;
    }
}

/// <summary>Self-cleaning temporary directory fixture (ConfigResolutionTests pattern).</summary>
public sealed class TempDirectory : IDisposable
{
    public string Root { get; }

    public TempDirectory(string prefix = "eva-test")
    {
        Root = Path.Combine(Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Root);
    }

    public string Combine(params string[] parts) => Path.Combine(new[] { Root }.Concat(parts).ToArray());

    public void Dispose()
    {
        TestDirectory.Delete(Root);
    }
}

/// <summary>Polling helpers for async conditions (process exit, file appearance, …).</summary>
public static class TestWait
{
    /// <summary>
    /// Waits until a file written by another process has content and can be opened. Exists
    /// followed by a read races with the writer's rename or truncate and with virus scanners.
    /// </summary>
    public static async Task<string> ReadWhenReadyAsync(string path, string what, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
        while (true)
        {
            try
            {
                var content = await File.ReadAllTextAsync(path);
                if (content.Length > 0)
                    return content;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Not there yet, or briefly locked - retry until the deadline.
            }

            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException($"File not readable in time: {what} ({path})");
            await Task.Delay(25);
        }
    }

    public static async Task<string[]> ReadLinesWhenReadyAsync(string path, string what) =>
        (await ReadWhenReadyAsync(path, what)).ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);

    public static async Task UntilAsync(Func<bool> condition, string what, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(25);
        }
        throw new TimeoutException($"Condition not met within {timeout?.TotalSeconds ?? 10:0.#} s: {what}");
    }

    /// <summary>True when no process with <paramref name="pid"/> exists (kill-by-PID proof).</summary>
    public static bool IsProcessGone(int pid)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            // PID exists — but it may be a zombie we adopted; treat only a live entry as "present".
            return process.HasExited;
        }
        catch (ArgumentException)
        {
            return true; // no process with that PID
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }
}
