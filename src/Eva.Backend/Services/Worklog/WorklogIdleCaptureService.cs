using Eva.Backend.Abstractions;
using Eva.Backend.Services.State;
using Eva.Backend.Services.Vision;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Worklog;

/// <summary>
/// The §6.1 idle-capture service (Wave 3a, CR 2026-12-25): the user is ACTIVE at OS
/// level but has NOT interacted with Eva for <c>Worklog:IdleCapture:AfterMinutes</c>
/// (default 10) — Eva captures a screenshot and files an `idle-capture` entry:
///
/// <list type="bullet">
///   <item>Trigger: app-interaction clock ≥ threshold AND the OS is NOT idle
///     (<see cref="IIdleDetector.IsIdle"/> — a locked/away machine is handled by the
///     inactivity sampler instead, §6.1) AND <c>Worklog:IdleCapture:Enabled</c>.</item>
///   <item>Capture: <see cref="IScreenCaptureProvider.CaptureScreenAsync"/> downscaled
///     to ≤1024 px. The PNG is stored OUTSIDE the vault under the Eva DATA directory
///     (<c>worklog-captures/&lt;timestamp&gt;.png</c>) — NEVER committed to Git (§6.1/§9,
///     §15 risk 15); the entry references the relative path via
///     <see cref="WorklogEntryRecord.CapturePath"/>. This is the single exception to
///     the RAM-only snapshot rule and supersedes it for this feature only (§16).</item>
///   <item>Honest degradation: a platform without a capture implementation
///     (<see cref="NotSupportedException"/>, e.g. this Linux dev box) files a
///     METADATA-ONLY entry (window title/process + timestamp) — never a fake
///     screenshot, never a failure.</item>
///   <item>Classification: stage-1 VLM (the §6.1 schema) when vision is enabled AND
///     available; otherwise metadata-only.</item>
///   <item>The interaction clock RESETS after every capture (§6.1).</item>
///   <item>Retention: captures older than <c>RetentionDays</c> (default 5) are pruned
///     at STARTUP and DAILY while running (§6.1 binding), every prune logged.</item>
/// </list>
///
/// The <c>worklog:idleCapture:e2e</c> seam (DEFAULT OFF, §13) shortens the effective
/// threshold + scan interval so the harness/tests drive a real capture without waiting
/// ten minutes; the capture source itself stays the registered
/// <see cref="IScreenCaptureProvider"/> (tests inject a synthetic one — EvaApiFactory
/// does exactly that, so the E2E path exercises the production code path).
/// </summary>
public sealed class WorklogIdleCaptureService : BackgroundService
{
    /// <summary>The captures directory name under the Eva data dir (§6.1).</summary>
    public const string CapturesDirName = "worklog-captures";

    private readonly IIdleDetector _idle;
    private readonly IScreenCaptureProvider _screen;
    private readonly IVisionProvider _vision;
    private readonly VisionOptions _visionOptions;
    private readonly IForegroundWindowProvider _foreground;
    private readonly AppInteractionClock _interactionClock;
    private readonly EvaEventHub _events;
    private readonly WorklogVaultService _vault;
    private readonly string _capturesDir;
    private readonly Func<DateTimeOffset> _clock;
    private readonly ILogger<WorklogIdleCaptureService> _logger;
    private readonly IdleCaptureOptions _options;
    private readonly TimeSpan _scanInterval;
    private readonly bool _allowCaptureFiles;
    private bool _captureFilesDisabledLogged;

    private DateTimeOffset _lastPruneDate;
    private bool _captureUnavailableLogged;

    public WorklogIdleCaptureService(
        IIdleDetector idle,
        IScreenCaptureProvider screen,
        IVisionProvider vision,
        VisionOptions visionOptions,
        IForegroundWindowProvider foreground,
        AppInteractionClock interactionClock,
        EvaEventHub events,
        WorklogVaultService vault,
        string dataDir,
        WorklogOptions options,
        Func<DateTimeOffset>? clock = null,
        ILogger<WorklogIdleCaptureService>? logger = null,
        TimeSpan? scanIntervalOverride = null,
        bool allowCaptureFiles = true)
    {
        _idle = idle;
        _screen = screen;
        _vision = vision;
        _visionOptions = visionOptions;
        _foreground = foreground;
        _interactionClock = interactionClock;
        _events = events;
        _vault = vault;
        _capturesDir = Path.Combine(dataDir, CapturesDirName);
        _options = options.IdleCapture;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _logger = logger ?? NullLogger<WorklogIdleCaptureService>.Instance;
        _scanInterval = scanIntervalOverride ?? _options.EffectiveScanInterval;
        // Review NIT: a contrived misconfig that puts the vault INSIDE the data dir
        // would let idle-capture PNGs land under Git — file writes are disabled then
        // (metadata-only entries keep flowing). Program.cs resolves this.
        _allowCaptureFiles = allowCaptureFiles;
    }

    /// <summary>The captures directory (tests inspect it; the entry references paths
    /// relative to it).</summary>
    public string CapturesDir => _capturesDir;

    /// <summary>True when the feature gate is on (config-bound + clamped).</summary>
    public bool Enabled => _options.Enabled;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // §6.1 retention: prune at startup — even while the feature gate is OFF, so
        // captures created before a disable still die within their retention window.
        await PruneRetentionAsync(stoppingToken);
        _lastPruneDate = _clock().UtcDateTime.Date;

        // Review NIT: loud startup warning when the vault-inside-data-dir guard
        // disabled file writes (captures would otherwise land under Git).
        if (!_allowCaptureFiles)
            _logger.LogWarning(
                "idle-capture FILE WRITES DISABLED by the privacy guard — the vault resolves inside the data " +
                "dir, so capture PNGs would be committed to Git. Entries stay metadata-only (§6.1/§9).");

        // Review m1: while the gate is OFF the DAILY prune keeps running (prune-only
        // timer) — captures created before a disable must still die within their
        // retention window even across a long-lived disabled process (§6.1).
        if (!_options.Enabled)
        {
            _logger.LogInformation(
                "idle capture is DISABLED (worklog:idleCapture:enabled=false) — interaction logging continues; " +
                "a prune-only timer keeps the {Dir} retention alive (§6.1, review m1)",
                CapturesDirName);
            await RunPruneOnlyLoopAsync(stoppingToken);
            return;
        }

        using var timer = new PeriodicTimer(_scanInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await PruneIfDateChangedAsync(stoppingToken); // daily prune (§6.1)
                    await TickOnceAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    // Per-tick catch-all: a leaked exception would kill the host.
                    _logger.LogError(ex, "idle-capture tick failed — will retry on the next tick");
                }
            }
        }
        finally
        {
            // Shutdown boundary: a final prune keeps the data dir tidy across restarts
            // (the startup prune covers the next start too — belt and braces, §6.1).
            await PruneRetentionAsync(CancellationToken.None);
        }
    }

    /// <summary>The disabled-gate loop (review m1): no captures, but the daily
    /// retention prune keeps firing so pre-disable captures die on schedule.</summary>
    private async Task RunPruneOnlyLoopAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(_scanInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await PruneIfDateChangedAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "idle-capture prune-only tick failed — will retry on the next tick");
                }
            }
        }
        finally
        {
            await PruneRetentionAsync(CancellationToken.None);
        }
    }

    /// <summary>The §6.1 daily prune — fires when the UTC date rolls over.</summary>
    private async Task PruneIfDateChangedAsync(CancellationToken ct)
    {
        var today = _clock().UtcDateTime.Date;
        if (today != _lastPruneDate)
        {
            _lastPruneDate = today;
            await PruneRetentionAsync(ct);
        }
    }

    /// <summary>
    /// One scan, testable without a host (the TickOnceAsync pattern). Returns the filed
    /// entry's id (null when the scan filed nothing — gated, not due, or OS idle).
    /// </summary>
    public async Task<string?> TickOnceAsync(CancellationToken ct = default)
    {
        if (!_options.Enabled)
            return null;

        var now = _clock();

        // §6.1: "active at OS level but idle in the app" — BOTH conditions.
        if (_interactionClock.SinceLastInteraction(now) < _options.EffectiveThreshold)
            return null; // the user interacted with Eva recently
        if (_idle.IsIdle)
            return null; // the OS is idle — the inactivity sampler owns that period

        return await CaptureOnceAsync(now, ct);
    }

    private async Task<string?> CaptureOnceAsync(DateTimeOffset now, CancellationToken ct)
    {
        // Review m3: snapshot the interaction stamp BEFORE capturing — a Touch() during
        // a multi-second capture must NOT be rewound by the post-capture reset.
        var interactionStampBeforeCapture = _interactionClock.LastInteractionUtc;

        string? title = null;
        string? process = null;
        try
        {
            var window = _foreground.Read();
            title = window?.Title;
            process = window?.ProcessName;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "foreground context unavailable while filing an idle-capture entry");
        }

        // -- capture: the PNG lives OUTSIDE the vault, 5-day retention (§6.1) --------
        byte[]? pngBytes = null;
        string? capturePath = null;
        try
        {
            var shot = await _screen.CaptureScreenAsync(allMonitors: false, maxLongEdge: 1024, ct);
            pngBytes = shot.PngBytes;
            if (_allowCaptureFiles)
            {
                capturePath = await WriteCaptureFileAsync(pngBytes, now, ct);
            }
            else if (!_captureFilesDisabledLogged)
            {
                _captureFilesDisabledLogged = true;
                _logger.LogWarning(
                    "idle-capture file writes are DISABLED (the vault resolves inside the data dir — captures " +
                    "would land under Git): filing metadata-only entries (§6.1 privacy guard)");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (NotSupportedException ex)
        {
            // Honest degraded state (this Linux dev box: no capture implementation):
            // metadata-only entry — never a fake screenshot (§6.1/§13).
            if (!_captureUnavailableLogged)
            {
                _captureUnavailableLogged = true;
                _logger.LogInformation(
                    "idle capture: screen capture unavailable ({Reason}) — filing metadata-only entries", ex.Message);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "idle-capture snapshot failed — filing a metadata-only entry");
        }

        // -- stage-1 VLM classification when vision is enabled + available ------------
        string? project = null;
        string? task = null;
        string? activity = null;
        double? confidence = null;
        if (pngBytes is not null && _vision.IsAvailable)
        {
            try
            {
                var prepared = ImagePreprocessor.Prepare(
                    new ImageInput(pngBytes, "image/png"), _visionOptions.MaxLongEdge);
                var classification = await _vision.ClassifyAsync(
                    new ImageInput(prepared.Bytes, prepared.MimeType), ct);
                project = classification.Project;
                task = classification.Task;
                activity = classification.Activity;
                confidence = classification.Confidence;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // A classification failure degrades to metadata-only — the entry (and
                // the stored PNG) still file; the tick must survive.
                _logger.LogWarning(ex, "idle-capture classification failed — metadata-only entry");
            }
        }

        var entry = new WorklogEntryRecord
        {
            Id = Guid.NewGuid().ToString("N"),
            StartedAt = now,
            Kind = WorklogEntryRecord.KindIdleCapture,
            Source = WorklogEntryRecord.KindIdleCapture,
            Project = project,
            Task = task,
            Activity = activity,
            Confidence = confidence,
            WindowTitle = title,
            ProcessName = process,
            CapturePath = capturePath,
        };

        // Vault-first, cache after, batched commits (§6.7) — the idle-capture entry
        // never participates in the open-entry dedupe, so it rides the vault service
        // directly. SSE AFTER the durable write (the UI may refetch immediately).
        await _vault.AppendEntryAsync(entry, ct: ct);
        _events.Publish(new ServerEvent(
            "worklog-updated",
            new WorklogSessionService.WorklogUpdatedPayload("created", entry.Id),
            DateTimeOffset.UtcNow));

        // §6.1: reset the interaction clock after every capture — UNLESS a genuine
        // interaction landed during the capture (review m3: never rewind a newer
        // stamp; the touched moment stands).
        if (_interactionClock.LastInteractionUtc == interactionStampBeforeCapture)
            _interactionClock.ResetTo(now);
        else
            _logger.LogDebug(
                "idle-capture: the interaction clock was touched during the capture — keeping the newer stamp");

        _logger.LogInformation(
            "idle-capture entry {Id} filed ({Context}, {Capture})",
            entry.Id,
            title is null ? "no window context" : $"'{title}'/{process}",
            capturePath is null ? "metadata-only" : capturePath);
        return entry.Id;
    }

    // -- retention (§6.1: startup + daily, logged) ------------------------------------

    /// <summary>Deletes capture files older than the retention window; returns the
    /// pruned count. Every prune batch is logged (§6.1).</summary>
    public async Task<int> PruneRetentionAsync(CancellationToken ct = default)
    {
        try
        {
            if (!Directory.Exists(_capturesDir))
                return 0;

            var cutoff = _clock().UtcDateTime.AddDays(-_options.RetentionDays);
            var pruned = 0;
            foreach (var file in Directory.EnumerateFiles(_capturesDir, "*.png", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoff)
                    {
                        File.Delete(file);
                        pruned++;
                    }
                }
                catch (IOException ex)
                {
                    _logger.LogWarning(ex, "idle-capture prune: could not delete '{File}'", file);
                }
            }

            if (pruned > 0)
                _logger.LogInformation(
                    "idle-capture retention: pruned {Count} capture(s) older than {RetentionDays} day(s)",
                    pruned, _options.RetentionDays);
            return pruned;
        }
        catch (Exception ex)
        {
            // Pruning must never break the loop (or startup).
            _logger.LogWarning(ex, "idle-capture retention prune failed");
            return 0;
        }
    }

    /// <summary>
    /// Writes one capture PNG under the captures dir (OUTSIDE the vault — never
    /// committed to Git). The entry references the RELATIVE path
    /// (<c>worklog-captures/&lt;file&gt;.png</c>). Collision-safe: an existing file
    /// gains a -2/-3… suffix (never overwritten).
    /// </summary>
    private async Task<string?> WriteCaptureFileAsync(byte[] pngBytes, DateTimeOffset now, CancellationToken ct)
    {
        try
        {
            Directory.CreateDirectory(_capturesDir);
            var stamp = now.ToString("yyyyMMdd-HHmmss-fff", System.Globalization.CultureInfo.InvariantCulture);
            var name = $"{stamp}.png";
            var full = Path.Combine(_capturesDir, name);
            for (var suffix = 2; File.Exists(full); suffix++)
                full = Path.Combine(_capturesDir, $"{stamp}-{suffix}.png");

            await File.WriteAllBytesAsync(full, pngBytes, ct);
            return Path.Join(CapturesDirName, Path.GetFileName(full));
        }
        catch (IOException ex)
        {
            _logger.LogWarning(ex, "idle-capture PNG write failed — metadata-only entry");
            return null;
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.LogWarning(ex, "idle-capture captures dir not writable — metadata-only entry");
            return null;
        }
        catch (Exception ex)
        {
            // Review m7: catch-all — an escaping exception here would kill the tick
            // before the entry is filed and the clock reset (a per-tick error loop).
            // Any failure degrades to a metadata-only entry instead.
            _logger.LogWarning(ex, "idle-capture PNG write failed unexpectedly — metadata-only entry");
            return null;
        }
    }
}
