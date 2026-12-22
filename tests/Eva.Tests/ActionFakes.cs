using Eva.Backend.Abstractions;

namespace Eva.Tests;

/// <summary>
/// In-memory clipboard double for <c>text.copy</c> tests: records what was "copied",
/// answers with a configurable outcome, and can GATE (block until released) so the
/// single-flight execution guard can be tested deterministically.
/// </summary>
internal sealed class FakeClipboardProvider : IClipboardProvider
{
    public List<string> Copied { get; } = [];
    public ActionOutcome Outcome { get; set; } = new(true, ResultText: "Copied to clipboard");

    /// <summary>When set, every copy awaits <see cref="Release"/> first — single-flight
    /// tests gate the FIRST copy, release it, and observe the conflict.</summary>
    public bool Gate { get; set; }

    /// <summary>The release gate (only awaited while <see cref="Gate"/> is set).</summary>
    public TaskCompletionSource Release { get; } = new();

    /// <summary>Completes when the FIRST copy is underway — deterministic
    /// single-flight testing without sleeps.</summary>
    public TaskCompletionSource TaskEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task<ActionOutcome> CopyAsync(string text, CancellationToken ct = default)
    {
        TaskEntered.TrySetResult();
        if (Gate)
            await Release.Task;
        Copied.Add(text);
        return Outcome;
    }

    /// <summary>Releases a gated copy (idempotent).</summary>
    public void ReleaseCopy() => Release.TrySetResult();
}

/// <summary>In-memory URL-opener double for <c>url.open</c> tests.</summary>
internal sealed class FakeUrlOpener : IUrlOpener
{
    public List<string> Opened { get; } = [];
    public ActionOutcome Outcome { get; set; } = new(true, ResultText: "Opened");

    public Task<ActionOutcome> OpenAsync(string url, CancellationToken ct = default)
    {
        Opened.Add(url);
        return Task.FromResult(Outcome);
    }
}

/// <summary>
/// Stub <see cref="ILlmProvider"/> for proposal tests: answers with a configured
/// string (or faults) and records every request. Only <c>CompleteAsync</c> is used
/// by the proposal pipeline.
/// </summary>
internal sealed class StubLlmProvider : ILlmProvider
{
    public string ResponseText { get; set; } = "{}";
    public Exception? Fault { get; set; }
    public int Calls { get; private set; }
    public List<LlmRequest> Requests { get; } = [];

    public LlmProviderInfo Info { get; } =
        new("stub", "Stub LLM", ["stub-1"], SupportsStreaming: false, SupportsVision: false, IsLocal: true);

    public Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken ct = default)
    {
        Calls++;
        Requests.Add(request);
        if (Fault is not null)
            throw Fault;

        return Task.FromResult(new LlmResponse(
            ResponseText, Info.Id, Info.Models[0], "stop", DateTimeOffset.UtcNow));
    }

    public IAsyncEnumerable<LlmChunk> StreamAsync(LlmRequest request, CancellationToken ct = default) =>
        throw new NotSupportedException("the proposal pipeline uses CompleteAsync only");
}
