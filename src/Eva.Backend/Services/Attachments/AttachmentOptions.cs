using Microsoft.Extensions.Configuration;

namespace Eva.Backend.Services.Attachments;

/// <summary>
/// Attachment-list, record and bullseye configuration (CR 2026-12-25, §5.2/§5.4),
/// bound from the <c>attachments</c>, <c>recordings</c> and <c>bullseye</c> sections
/// (user config.json &gt; appsettings.json defaults, §6.9). Invalid values fall back to
/// the documented defaults (the WorklogOptions clamp pattern) — a typo in a config file
/// can never wedge capture. The feature set itself is ADDITIVE: nothing here changes the
/// Phase-4/5 recording toggles until Wave 2b retires them.
/// </summary>
public sealed record AttachmentOptions
{
    // -- defaults (§5.2 attachment list, §5.4 recording model) -------------------------
    public const int DefaultMaxItems = 20;
    public const int DefaultMaxTotalMb = 100;
    public const int DefaultMaxTextKb = 256;
    public const int DefaultRecordMaxSeconds = 900;
    public const int DefaultBullseyeAudioRingMinutes = 10;
    public const int DefaultBullseyeScreenshotSeconds = 10;
    public const int DefaultBullseyeMaxScreenshots = 80;

    // -- validation ranges --------------------------------------------------------------
    public const int MinMaxItems = 1;
    public const int MaxMaxItems = 1000;
    public const int MinMaxTotalMb = 1;
    public const int MaxMaxTotalMb = 1024;
    public const int MinMaxTextKb = 1;
    public const int MaxMaxTextKb = 10_240;
    public const int MinRecordMaxSeconds = 5;
    public const int MaxRecordMaxSeconds = 7200;
    public const int MinBullseyeAudioRingMinutes = 1;
    public const int MaxBullseyeAudioRingMinutes = 120;
    public const int MinBullseyeScreenshotSeconds = 1;
    public const int MaxBullseyeScreenshotSeconds = 300;
    public const int MinBullseyeMaxScreenshots = 1;
    public const int MaxBullseyeMaxScreenshots = 1000;

    /// <summary>Attachment-list item cap — FIFO eviction (oldest first) on overflow.</summary>
    public int MaxItems { get; init; } = DefaultMaxItems;

    /// <summary>Attachment-list total-size cap (MB) — FIFO eviction on overflow.</summary>
    public int MaxTotalMb { get; init; } = DefaultMaxTotalMb;

    /// <summary>Per-text-attachment cap (KB) — honest 400 beyond it (POST /api/attachments/text).</summary>
    public int MaxTextKb { get; init; } = DefaultMaxTextKb;

    /// <summary>● record hard cap (seconds) — auto-stop + file on the cap (§5.4).</summary>
    public int RecordMaxSeconds { get; init; } = DefaultRecordMaxSeconds;

    /// <summary>◎ bullseye microphone ring length (minutes, 16 kHz mono PCM, RAM-only).</summary>
    public int BullseyeAudioRingMinutes { get; init; } = DefaultBullseyeAudioRingMinutes;

    /// <summary>◎ bullseye screenshot cadence (seconds).</summary>
    public int BullseyeScreenshotSeconds { get; init; } = DefaultBullseyeScreenshotSeconds;

    /// <summary>◎ bullseye screenshot ring cap — oldest dropped beyond it.</summary>
    public int BullseyeMaxScreenshots { get; init; } = DefaultBullseyeMaxScreenshots;

    /// <summary>Deterministic E2E injection seam (QA only — §13): fixture audio + synthetic screenshots.</summary>
    public AttachmentE2EOptions E2E { get; init; } = new();

    /// <summary>Total attachment bytes implied by <see cref="MaxTotalMb"/>.</summary>
    public long MaxTotalBytes => (long)MaxTotalMb * 1024 * 1024;

    /// <summary>Text-attachment byte cap implied by <see cref="MaxTextKb"/>.</summary>
    public int MaxTextBytes => MaxTextKb * 1024;

    public static AttachmentOptions Bind(IConfiguration configuration)
    {
        var options = new AttachmentOptions();

        if (int.TryParse(configuration["attachments:maxItems"], out var maxItems))
            options = options with { MaxItems = Math.Clamp(maxItems, MinMaxItems, MaxMaxItems) };

        if (int.TryParse(configuration["attachments:maxTotalMb"], out var maxTotalMb))
            options = options with { MaxTotalMb = Math.Clamp(maxTotalMb, MinMaxTotalMb, MaxMaxTotalMb) };

        if (int.TryParse(configuration["attachments:maxTextKb"], out var maxTextKb))
            options = options with { MaxTextKb = Math.Clamp(maxTextKb, MinMaxTextKb, MaxMaxTextKb) };

        if (int.TryParse(configuration["recordings:maxSeconds"], out var recordMaxSeconds))
            options = options with { RecordMaxSeconds = Math.Clamp(recordMaxSeconds, MinRecordMaxSeconds, MaxRecordMaxSeconds) };

        if (int.TryParse(configuration["bullseye:audioRingMinutes"], out var ringMinutes))
            options = options with { BullseyeAudioRingMinutes = Math.Clamp(ringMinutes, MinBullseyeAudioRingMinutes, MaxBullseyeAudioRingMinutes) };

        if (int.TryParse(configuration["bullseye:screenshotSeconds"], out var screenshotSeconds))
            options = options with { BullseyeScreenshotSeconds = Math.Clamp(screenshotSeconds, MinBullseyeScreenshotSeconds, MaxBullseyeScreenshotSeconds) };

        if (int.TryParse(configuration["bullseye:maxScreenshots"], out var maxScreenshots))
            options = options with { BullseyeMaxScreenshots = Math.Clamp(maxScreenshots, MinBullseyeMaxScreenshots, MaxBullseyeMaxScreenshots) };

        var e2e = configuration.GetSection("attachments:e2e");
        if (bool.TryParse(e2e["enabled"], out var enabled) && enabled)
        {
            options = options with
            {
                E2E = new AttachmentE2EOptions
                {
                    Enabled = true,
                    FixtureWavPath = NullIfEmpty(e2e["fixtureWavPath"]),
                },
            };
        }

        return options;
    }

    private static string? NullIfEmpty(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

/// <summary>
/// The Wave-2a E2E seam (<c>attachments:e2e</c>, DEFAULT OFF — mirrors the
/// <c>voicetodo:e2e</c> pattern, §13): <see cref="Enabled"/> replaces the microphone of
/// the record/bullseye flows with <see cref="FixtureWavPath"/> (falling back to a
/// deterministic synthetic tone when unset/unreadable) and the screen capture with the
/// deterministic synthetic image provider. Config-gated on purpose — production configs
/// never set this section, and the seam only ever feeds the NEW endpoints (the Talk and
/// Audio→TODO providers are untouched, so existing flows keep their own sources).
/// </summary>
public sealed record AttachmentE2EOptions
{
    /// <summary>Master gate — false in every production config (§13).</summary>
    public bool Enabled { get; init; }

    /// <summary>Absolute path of the WAV replayed in place of the microphone (optional — synthetic tone fallback).</summary>
    public string? FixtureWavPath { get; init; }
}
