using System.ComponentModel;
using System.Diagnostics;
using Eva.Backend.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Actions;

/// <summary>
/// Linux URL opener for <c>url.open</c> (§6.8): spawns <c>xdg-open</c> with the URL
/// as a single ARGUMENT-ARRAY element — never interpolated into a shell string, never
/// <c>UseShellExecute</c> (§9: no command-injection surface). The http/https-only
/// scheme gate lives in <see cref="UrlOpenActionHandler"/>; this opener re-checks it
/// as defense in depth. Missing tool / launch failure / hang → clean failed outcome.
/// Windows (Phase 7/8) swaps this implementation out behind <see cref="IUrlOpener"/>.
/// </summary>
public sealed class LinuxUrlOpener : IUrlOpener
{
    /// <summary>Launch timeout — xdg-open returns right after handing the URL to the
    /// desktop; anything longer means the desktop bus is wedged.</summary>
    public static readonly TimeSpan OpenTimeout = TimeSpan.FromSeconds(15);

    private readonly ILogger<LinuxUrlOpener> _logger;

    public LinuxUrlOpener(ILogger<LinuxUrlOpener>? logger = null)
    {
        _logger = logger ?? NullLogger<LinuxUrlOpener>.Instance;
    }

    public async Task<ActionOutcome> OpenAsync(string url, CancellationToken ct = default)
    {
        // Defense in depth — the handler already gated the scheme (§9).
        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed) ||
            (!parsed.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) &&
             !parsed.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)))
        {
            _logger.LogWarning("url opener re-checked and REJECTED '{Scheme}' URL", parsed?.Scheme ?? "unparseable");
            return new ActionOutcome(false, Error: "url.open only allows http/https URLs");
        }

        var psi = new ProcessStartInfo("xdg-open")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add(url); // argument array — the URL is data, never command text

        using var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
        }
        catch (Exception ex) when (ex is Win32Exception or FileNotFoundException or InvalidOperationException)
        {
            _logger.LogWarning("xdg-open is not available — cannot open URLs on this system");
            return new ActionOutcome(false, Error: "xdg-open is not available on this system");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(OpenTimeout);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            TryKill(process);
            _logger.LogWarning("xdg-open timed out after {Timeout} — killing it", OpenTimeout);
            return new ActionOutcome(false, Error: "xdg-open timed out");
        }

        if (process.ExitCode != 0)
        {
            var stderr = (await process.StandardError.ReadToEndAsync(ct)).Trim();
            _logger.LogWarning("xdg-open exited with {ExitCode}: {Stderr}", process.ExitCode, stderr);
            return new ActionOutcome(false,
                Error: string.IsNullOrWhiteSpace(stderr)
                    ? $"xdg-open exited with code {process.ExitCode}"
                    : $"xdg-open failed: {stderr}");
        }

        return new ActionOutcome(true, ResultText: $"Opened {url}");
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
            Debug.WriteLine($"xdg-open kill failed: {ex.Message}");
        }
    }
}

/// <summary>
/// Honest placeholder for platforms without a URL-opener implementation yet
/// (Windows lands in Phase 7/8): every open fails with a clear, logged reason.
/// </summary>
public sealed class UnavailableUrlOpener : IUrlOpener
{
    private readonly ILogger<UnavailableUrlOpener> _logger;

    public UnavailableUrlOpener(ILogger<UnavailableUrlOpener>? logger = null)
    {
        _logger = logger ?? NullLogger<UnavailableUrlOpener>.Instance;
    }

    public Task<ActionOutcome> OpenAsync(string url, CancellationToken ct = default)
    {
        _logger.LogWarning("url.open requested but no URL-opener implementation exists for this platform");
        return Task.FromResult(new ActionOutcome(false,
            Error: "opening URLs is not implemented on this platform yet (Phase 7/8)"));
    }
}
