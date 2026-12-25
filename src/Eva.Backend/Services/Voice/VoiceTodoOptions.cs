using Microsoft.Extensions.Configuration;

namespace Eva.Backend.Services.Voice;

/// <summary>
/// Audio→TODO configuration (§5.4), bound from the <c>voicetodo</c> section (user
/// config.json &gt; appsettings.json defaults, §6.9). The feature is OFF by default —
/// Wave 2b (CR 2026-12-25): the §5.4 listen toggle (<c>POST /api/voice/todo-listen</c>)
/// is RETIRED and the service stays DORMANT (nothing arms it in production; the only
/// remaining arm path is the config-gated QA E2E seam below). §13 MockProvider
/// discipline: tests and demos never capture a mic unasked.
/// </summary>
public sealed record VoiceTodoOptions
{
    /// <summary>Default rolling-chunk length (§5.4: "rolling chunks … ~30 s").</summary>
    public const int DefaultChunkSeconds = 30;

    /// <summary>Default extraction-pass cadence (§5.4: the LLM pass over recent transcripts).</summary>
    public const int DefaultExtractionTickSeconds = 90;

    /// <summary>Default batch budget for one extraction pass (chars of transcript text).</summary>
    public const int DefaultMaxTranscriptCharsPerPass = 4000;

    /// <summary>Rolling STT chunk length — the capture loop flushes a chunk to the sidecar
    /// once this much audio has accumulated (trailing silence is trimmed first).</summary>
    public int ChunkSeconds { get; init; } = DefaultChunkSeconds;

    /// <summary>Cadence of the background extraction pass (<see cref="VoiceTodoExtractionService"/>).</summary>
    public int ExtractionTickSeconds { get; init; } = DefaultExtractionTickSeconds;

    /// <summary>Upper bound of transcript chars concatenated into ONE extraction prompt.</summary>
    public int MaxTranscriptCharsPerPass { get; init; } = DefaultMaxTranscriptCharsPerPass;

    /// <summary>
    /// Deterministic E2E injection seam (QA harness only — §13): replaces the live mic
    /// with a fixture WAV and optionally the STT answer. NEVER enabled in production
    /// config; the gate is config-bound so production cannot trigger it accidentally.
    /// </summary>
    public VoiceTodoE2EOptions E2E { get; init; } = new();

    public static VoiceTodoOptions Bind(IConfiguration configuration)
    {
        var section = configuration.GetSection("voicetodo");
        var options = new VoiceTodoOptions();

        if (int.TryParse(section["chunkSeconds"], out var chunk) && chunk is > 0 and <= 300)
            options = options with { ChunkSeconds = chunk };

        if (int.TryParse(section["extractionTickSeconds"], out var tick) && tick is > 0 and <= 3600)
            options = options with { ExtractionTickSeconds = tick };

        if (int.TryParse(section["maxTranscriptCharsPerPass"], out var chars) && chars is > 0)
            options = options with { MaxTranscriptCharsPerPass = chars };

        var e2e = section.GetSection("e2e");
        var e2eOptions = new VoiceTodoE2EOptions
        {
            Enabled = bool.TryParse(e2e["enabled"], out var enabled) && enabled,
            FixtureWavPath = NullIfEmpty(e2e["fixtureWavPath"]),
            TranscriptOverride = NullIfEmpty(e2e["transcriptOverride"]),
            AutoStart = bool.TryParse(e2e["autoStart"], out var autoStart) && autoStart,
            AutoStartDelaySeconds =
                int.TryParse(e2e["autoStartDelaySeconds"], out var delay) && delay is >= 0 and <= 600
                    ? delay
                    : 0,
            AutoStopAfterSeconds =
                int.TryParse(e2e["autoStopAfterSeconds"], out var stop) && stop is >= 0 and <= 600
                    ? stop
                    : 0,
        };
        if (e2eOptions.Enabled)
            options = options with { E2E = e2eOptions };

        return options;
    }

    private static string? NullIfEmpty(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

/// <summary>
/// The E2E injection seam (<see cref="VoiceTodoOptions.E2E"/>). When <see cref="Enabled"/>
/// is true the capture loop pulls the fixture WAV (<see cref="FixtureWavPath"/>) instead
/// of the microphone and — when set — answers STT with <see cref="TranscriptOverride"/>
/// instead of calling the sidecar; <see cref="AutoStart"/> arms the feature at startup so
/// the QA harness only has to wait for the pipeline. Config-gated on purpose: the
/// production config never sets this section (and production cannot reach AutoStart at
/// all — the master gate <see cref="Enabled"/> is false in every production config).
/// </summary>
public sealed record VoiceTodoE2EOptions
{
    /// <summary>Master gate — false in every production config (§13).</summary>
    public bool Enabled { get; init; }

    /// <summary>Absolute path of the WAV injected in place of the microphone.</summary>
    public string? FixtureWavPath { get; init; }

    /// <summary>When set, STT is answered with this text (deterministic QA assertions).</summary>
    public string? TranscriptOverride { get; init; }

    /// <summary>Arm Audio→TODO at startup (QA convenience — Wave 2b: the listen toggle
    /// is retired, this config seam is the ONLY arming path left).</summary>
    public bool AutoStart { get; init; }

    /// <summary>
    /// QA-only: wait this many seconds AFTER startup before <see cref="AutoStart"/> arms.
    /// The harness needs the boot-sensitive assertions to run against a DORMANT AudioTodo:
    /// the §6.5 lazy-sidecar boot proof (arming lazy-starts the sidecar) and the worklog
    /// sync's batched-commit boundary (armed capture appends pending transcripts that the
    /// sync would sweep into its commit). 0 (default) = arm immediately.
    /// </summary>
    public int AutoStartDelaySeconds { get; init; }

    /// <summary>
    /// QA-only: after <see cref="AutoStart"/> armed, disarm again after this many seconds
    /// (capture stops, partial chunk dropped RAM-only). The widget disables the Talk chip
    /// while Audio→TODO is capturing (shared mic, Phase 5) — the harness's widget-Talk
    /// checks run minutes into the run, so the fixture capture must release the mic
    /// before they start. 0 (default) = never disarm.
    /// </summary>
    public int AutoStopAfterSeconds { get; init; }
}
