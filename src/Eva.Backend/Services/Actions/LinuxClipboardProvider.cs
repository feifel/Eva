using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Eva.Backend.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Actions;

/// <summary>
/// Linux clipboard sink for <c>text.copy</c> (§6.8): <c>wl-copy</c> (Wayland) with an
/// <c>xclip -selection clipboard</c> (X11) fallback. The text travels over STANDARD
/// IN (never argv — no length limit, no injection surface), each attempt is time-boxed
/// and killed on timeout. A missing tool is not an error condition to crash on: the
/// candidates are tried in order and "not installed" surfaces as the next candidate;
/// when none exists the outcome is a clean failure ("install wl-copy or xclip").
/// Windows (Phase 7/8) swaps this implementation out behind <see cref="IClipboardProvider"/>.
/// </summary>
public sealed class LinuxClipboardProvider : IClipboardProvider
{
    /// <summary>Per-tool copy timeout — a hung clipboard daemon must not block the execution.</summary>
    public static readonly TimeSpan CopyTimeout = TimeSpan.FromSeconds(10);

    private const int StderrSnippetLimit = 300;

    /// <summary>Tool chain, first available wins. Both read the text from stdin.</summary>
    private static readonly (string Tool, string[] Args)[] Candidates =
    [
        ("wl-copy", []),
        ("xclip", ["-selection", "clipboard"]),
    ];

    private readonly ILogger<LinuxClipboardProvider> _logger;

    public LinuxClipboardProvider(ILogger<LinuxClipboardProvider>? logger = null)
    {
        _logger = logger ?? NullLogger<LinuxClipboardProvider>.Instance;
    }

    public async Task<ActionOutcome> CopyAsync(string text, CancellationToken ct = default)
    {
        foreach (var (tool, args) in Candidates)
        {
            var outcome = await TryCopyAsync(tool, args, text, ct);
            if (outcome is not null)
                return outcome; // null = tool not installed → next candidate
        }

        _logger.LogWarning("no clipboard tool available — install wl-copy (Wayland) or xclip (X11)");
        return new ActionOutcome(false,
            Error: "no clipboard tool available (install wl-copy or xclip)");
    }

    /// <summary>One tool attempt. Null means "not installed" (try the next candidate).</summary>
    private async Task<ActionOutcome?> TryCopyAsync(
        string tool, string[] args, string text, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(tool)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in args)
            psi.ArgumentList.Add(a);

        using var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
        }
        catch (Exception ex) when (ex is Win32Exception or FileNotFoundException or InvalidOperationException)
        {
            return null; // ENOENT — this tool is not installed
        }

        // Feed the text over stdin, then close it (wl-copy/xclip consume stdin until EOF).
        try
        {
            await process.StandardInput.WriteAsync(text.AsMemory());
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // The tool died mid-write (e.g. no X/Wayland connection) — judged below.
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(CopyTimeout);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            TryKill(process);
            _logger.LogWarning("{Tool} timed out after {Timeout} — killing it", tool, CopyTimeout);
            return new ActionOutcome(false, Error: $"{tool} timed out");
        }

        if (process.ExitCode != 0)
        {
            var stderr = await ReadSnippetAsync(process.StandardError, ct);
            _logger.LogWarning("{Tool} exited with {ExitCode}: {Stderr}", tool, process.ExitCode, stderr);
            return new ActionOutcome(false,
                Error: string.IsNullOrWhiteSpace(stderr)
                    ? $"{tool} exited with code {process.ExitCode}"
                    : $"{tool} failed: {stderr}");
        }

        return new ActionOutcome(true, ResultText: "Copied to clipboard");
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception ex)
        {
            // Kill failure is best-effort — the timeout already produced the outcome.
            Debug.WriteLine($"clipboard kill failed: {ex.Message}");
        }
    }

    private static async Task<string> ReadSnippetAsync(StreamReader reader, CancellationToken ct)
    {
        try
        {
            var text = await reader.ReadToEndAsync(ct);
            text = text.Trim();
            return text.Length <= StderrSnippetLimit ? text : string.Concat(text.AsSpan(0, StderrSnippetLimit), "…");
        }
        catch (IOException)
        {
            return string.Empty;
        }
    }
}

/// <summary>
/// Honest placeholder for platforms without a clipboard implementation yet
/// (Windows lands in Phase 7/8): every copy fails with a clear, logged reason —
/// the MockProvider discipline (§13) says degrade visibly, never silently.
/// </summary>
public sealed class UnavailableClipboardProvider : IClipboardProvider
{
    private readonly ILogger<UnavailableClipboardProvider> _logger;

    public UnavailableClipboardProvider(ILogger<UnavailableClipboardProvider>? logger = null)
    {
        _logger = logger ?? NullLogger<UnavailableClipboardProvider>.Instance;
    }

    public Task<ActionOutcome> CopyAsync(string text, CancellationToken ct = default)
    {
        _logger.LogWarning("text.copy requested but no clipboard implementation exists for this platform");
        return Task.FromResult(new ActionOutcome(false,
            Error: "clipboard is not implemented on this platform yet (Phase 7/8)"));
    }
}
