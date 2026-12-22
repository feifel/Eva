using Eva.Backend.Services.Storage;
using Microsoft.Extensions.Configuration;

namespace Eva.Backend.Services.Voice;

/// <summary>
/// Configuration for the Python voice sidecar (§6.5) — bound from the <c>voice</c>
/// config section (user config.json &gt; appsettings.json defaults, §6.9). The
/// sidecar is lazy: nothing is spawned until the first voice use (§13 MockProvider
/// discipline — the app runs with zero sidecars until then).
/// </summary>
public sealed record VoiceSidecarOptions
{
    /// <summary>Python interpreter that runs the sidecar (the sidecar venv's python).</summary>
    public required string PythonPath { get; init; }

    /// <summary>Path to <c>sidecar/voice/app.py</c>.</summary>
    public required string AppPath { get; init; }

    /// <summary>Idle auto-stop budget (§6.5: stop after ~5 min idle).</summary>
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Default TTS voice (§6.5: English voice by default — Libra's <c>nina</c>).</summary>
    public string DefaultVoice { get; init; } = "nina";

    /// <summary>Default TTS/STT language (§10: English default, German selectable).</summary>
    public string DefaultLanguage { get; init; } = "en";

    /// <summary>
    /// Playback command for Read-aloud (§5.3 template 1). <c>null</c> → auto-detect
    /// <c>pw-play</c> (PipeWire) with <c>paplay</c> (PulseAudio/ALSA) fallback.
    /// </summary>
    public string? PlaybackCommand { get; init; }

    /// <summary>
    /// Per-request HTTP timeout. Generous on purpose: the FIRST transcription/speech
    /// call pays lazy model load (~2–6 s warm cache; much more if the weights are
    /// not cached yet — see sidecar README "Latency").
    /// </summary>
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(600);

    /// <summary>Health-gate budget for the child's /health endpoint (§6.5).</summary>
    public TimeSpan HealthTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Max upload accepted by POST /api/voice/transcribe (16 MB ≫ the
    /// 120 s cap at 16 kHz mono ≈ 3.8 MB; keeps us under Kestrel's 30 MB body limit).</summary>
    public const long MaxTranscribeUploadBytes = 16 * 1024 * 1024;

    /// <summary>Talk-button recording cap (§5.2: max 120 s per recording).</summary>
    public static readonly TimeSpan RecordCap = TimeSpan.FromSeconds(120);

    /// <summary>
    /// Precedence: explicit config &gt; <c>EVA_VOICE_SIDECAR_PYTHON</c> /
    /// <c>EVA_VOICE_SIDECAR_APP</c> env &gt; repo-relative default (walk up from the
    /// app's base directory to the directory containing <c>sidecar/voice/app.py</c>,
    /// then use that venv's python).
    /// </summary>
    public static VoiceSidecarOptions Bind(IConfiguration configuration, string basePath)
    {
        var section = configuration.GetSection("voice:sidecar");

        var repoRoot = FindRepoRoot(basePath)
                       ?? throw new InvalidOperationException(
                           "voice sidecar paths could not be resolved: set voice:sidecar:pythonPath " +
                           "and voice:sidecar:appPath (or EVA_VOICE_SIDECAR_PYTHON / EVA_VOICE_SIDECAR_APP), " +
                           $"searched up from '{basePath}' for sidecar/voice/app.py");

        var python = FirstNonEmpty(
            section["pythonPath"],
            Environment.GetEnvironmentVariable("EVA_VOICE_SIDECAR_PYTHON"),
            // venv layout differs per OS.
            OperatingSystem.IsWindows()
                ? Path.Combine(repoRoot, "sidecar", "voice", ".venv", "Scripts", "python.exe")
                : Path.Combine(repoRoot, "sidecar", "voice", ".venv", "bin", "python"));

        var app = FirstNonEmpty(
            section["appPath"],
            Environment.GetEnvironmentVariable("EVA_VOICE_SIDECAR_APP"),
            Path.Combine(repoRoot, "sidecar", "voice", "app.py"));

        var idleMinutes = section.GetValue<int?>("idleTimeoutMinutes");

        return new VoiceSidecarOptions
        {
            PythonPath = EvaPaths.ExpandUserPath(python),
            AppPath = EvaPaths.ExpandUserPath(app),
            IdleTimeout = idleMinutes is > 0 ? TimeSpan.FromMinutes(idleMinutes.Value) : TimeSpan.FromMinutes(5),
            DefaultVoice = FirstNonEmpty(section["defaultVoice"], "nina"),
            DefaultLanguage = FirstNonEmpty(section["defaultLanguage"], "en"),
            PlaybackCommand = NullIfEmpty(section["playbackCommand"]),
            RequestTimeout = section.GetValue<double?>("requestTimeoutSeconds") is { } secs and > 0
                ? TimeSpan.FromSeconds(secs)
                : TimeSpan.FromSeconds(600),
            HealthTimeout = section.GetValue<double?>("healthTimeoutSeconds") is { } hsecs and > 0
                ? TimeSpan.FromSeconds(hsecs)
                : TimeSpan.FromSeconds(30),
        };
    }

    /// <summary>Walks up from <paramref name="start"/> looking for <c>sidecar/voice/app.py</c>.</summary>
    internal static string? FindRepoRoot(string start)
    {
        var dir = new DirectoryInfo(start);
        for (var i = 0; i < 8 && dir is not null; i++, dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "sidecar", "voice", "app.py")))
                return dir.FullName;
        }
        return null;
    }

    private static string FirstNonEmpty(params string?[] candidates) =>
        candidates.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c))?.Trim()
        ?? throw new InvalidOperationException("voice sidecar path could not be resolved");

    private static string? NullIfEmpty(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}