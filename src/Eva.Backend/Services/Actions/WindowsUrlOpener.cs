using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;
using Eva.Backend.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Actions;

/// <summary>
/// Windows URL opener for <c>url.open</c> (§6.8): hands the URL to ShellExecute, i.e. the
/// registered http/https protocol handler. No command line and no <c>cmd.exe</c> is
/// involved; only the re-validated, percent-encoded <see cref="Uri.AbsoluteUri"/> is
/// passed, so quotes or spaces cannot split into browser arguments (§9).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsUrlOpener : IUrlOpener
{
    public static readonly TimeSpan OpenTimeout = TimeSpan.FromSeconds(15);

    private readonly Action<ProcessStartInfo> _launch;
    private readonly ILogger<WindowsUrlOpener> _logger;

    public WindowsUrlOpener(ILogger<WindowsUrlOpener>? logger = null)
        : this(static psi => Process.Start(psi)?.Dispose(), logger)
    {
    }

    /// <summary>Test seam: replaces the launch so tests never open a browser.</summary>
    internal WindowsUrlOpener(Action<ProcessStartInfo> launch, ILogger<WindowsUrlOpener>? logger = null)
    {
        _launch = launch;
        _logger = logger ?? NullLogger<WindowsUrlOpener>.Instance;
    }

    public async Task<ActionOutcome> OpenAsync(string url, CancellationToken ct = default)
    {
        // Defense in depth — the handler already gated the scheme (§9).
        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed) ||
            (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps))
        {
            _logger.LogWarning("url opener re-checked and REJECTED '{Scheme}' URL", parsed?.Scheme ?? "unparseable");
            return new ActionOutcome(false, Error: "url.open only allows http/https URLs");
        }

        var psi = new ProcessStartInfo(parsed.AbsoluteUri) { UseShellExecute = true };
        try
        {
            await Task.Run(() => _launch(psi), ct).WaitAsync(OpenTimeout, ct);
        }
        catch (TimeoutException)
        {
            _logger.LogWarning("opening a URL timed out after {Timeout}", OpenTimeout);
            return new ActionOutcome(false, Error: "opening the URL timed out");
        }
        catch (Exception ex) when (ex is Win32Exception or FileNotFoundException or InvalidOperationException)
        {
            _logger.LogWarning("no handler could open the URL ({Error})", ex.GetType().Name);
            return new ActionOutcome(false, Error: "could not open the URL");
        }

        return new ActionOutcome(true, ResultText: $"Opened {url}");
    }
}
