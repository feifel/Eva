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

    /// <summary>
    /// Explicitly configured default voice (<c>voice:sidecar:defaultVoice</c>) or
    /// <c>null</c> (2026-12-31): without one, the voice follows the shared voice
    /// default (<see cref="VoiceLanguageSetting.DefaultVoice"/> = nina).
    /// </summary>
    public string? ConfiguredVoice { get; init; }

    /// <summary>
    /// Default TTS language (§10/§6.5, Wave-4 decision 2026-12-25): <c>de</c> —
    /// user-verified empirically that DE conditioning pronounces ENGLISH text
    /// correctly, while EN conditioning degrades German text to unnatural German
    /// (libra_tts has no reliable auto mode — see §16). <c>en</c> stays selectable
    /// per request as a manual override. Unknown/blank config values degrade to
    /// <c>de</c>; the sidecar contract only ever receives concrete en|de.
    /// </summary>
    public string DefaultLanguage { get; init; } = "de";

    /// <summary>
    /// Playback command for Read-aloud (§5.3 template 1). <c>null</c> → auto-detect
    /// <c>pw-play</c> (PipeWire) with <c>paplay</c> (PulseAudio/ALSA) fallback.
    /// </summary>
    public string? PlaybackCommand { get; init; }

    /// <summary>
    /// Command for the continuous (Wave 2, §6.5 gapless Read-aloud) stream player.
    /// <c>null</c> → auto-detect <c>pw-cat</c> (raw s16le PCM over stdin). When no
    /// continuous player is available, streaming Read-aloud falls back to the
    /// per-sentence <see cref="PlaybackCommand"/> path.
    /// </summary>
    public string? StreamPlaybackCommand { get; init; }

    /// <summary>
    /// Pre-buffer cushion (milliseconds of PCM) the streaming Read-aloud accumulates
    /// before it starts the continuous player (Wave 2/3, §6.5 gaplessness). With
    /// frame-level 320 ms chunks (Wave 3) the cushion genuinely gates the first
    /// flush and absorbs momentary synthesis jitter. Honest limit (measured
    /// 2026-12-25, §16): Libra-TTS on CPU runs at RTF ≈ 0.9–1.0, so the cushion
    /// cannot accumulate a growing lead — per-utterance transitions (~0.9 s:
    /// prompt build + encode + first frame) still surface as short gaps; raising
    /// this value only delays the first audio, it does not close them. 750 ms is
    /// the accepted start-latency/cushion trade; <c>0</c> starts the player on
    /// the first chunk (lowest latency, no cushion).
    /// </summary>
    public int PlaybackPrebufferMs { get; init; } = 750;

    /// <summary>
    /// CPU thread count for TTS synthesis (Wave 2, §6.5). Forwarded to the sidecar
    /// as <c>EVA_TTS_THREADS</c> (the same config channel as <c>EVA_STT_ENGINE</c>).
    /// Default 8: on this Ryzen 7 box 8 threads measured the most stable Libra-TTS
    /// throughput (RTF ≈ 0.91, σ ≈ 0.003) while leaving cores free for the rest of
    /// the system — the ORT default of 16 oversubscribes a shared desktop.
    /// </summary>
    public int TtsThreads { get; init; } = 8;

    /// <summary>
    /// TTS engine backend (2026-12-30, SPECS §8/§16). Forwarded to the sidecar as
    /// <c>EVA_TTS_BACKEND</c>: <c>auto</c> (default; Libra's PyTorch CUDA backend when
    /// torch+CUDA are installed and enough VRAM is free, else ONNX/CPU), <c>cuda</c>
    /// (try the GPU regardless of the free-VRAM floor) or <c>onnx</c> (always CPU).
    /// The sidecar falls back to ONNX on any CUDA failure — it never crashes on this.
    /// </summary>
    public string TtsBackend { get; init; } = "auto";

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
            ConfiguredVoice = NullIfEmpty(section["defaultVoice"]),
            // 2026-12-31: the shared voice:language wins; the legacy per-sidecar key
            // only applies when the shared one is absent.
            DefaultLanguage = NormalizeDefaultLanguage(
                configuration["voice:language"] ?? section["defaultLanguage"]),
            PlaybackCommand = NullIfEmpty(section["playbackCommand"]),
            StreamPlaybackCommand = NullIfEmpty(section["streamPlaybackCommand"]),
            PlaybackPrebufferMs = section.GetValue<int?>("playbackPrebufferMs") is { } preMs and >= 0
                ? Math.Min(preMs, 5_000)
                : 750,
            // n2 (Wave-2 review): never pin more threads than the machine has
            // cores — a stale/large ttsThreads value must not oversubscribe a
            // small box (the sidecar clamps again at resolution; this keeps the
            // configured value honest where it is read).
            TtsThreads = section.GetValue<int?>("ttsThreads") is { } threads and > 0
                ? Math.Min(threads, Environment.ProcessorCount)
                : Math.Min(8, Environment.ProcessorCount),
            TtsBackend = NormalizeTtsBackend(section["ttsBackend"]),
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

    /// <summary>
    /// Wave-4 (2026-12-25): <c>en</c>/<c>de</c> pass through (trimmed, lowercased);
    /// anything else — missing, blank, unknown — degrades to the German default
    /// (§16: DE conditioning is empirically correct for both languages). Lenient by
    /// design: a stale config value must not brick read-aloud, and the sidecar only
    /// ever receives a concrete en|de.
    /// </summary>
    private static string NormalizeDefaultLanguage(string? value)
    {
        var normalized = value?.Trim().ToLowerInvariant();
        return normalized is "en" or "de" ? normalized : "de";
    }

    /// <summary>auto|cuda|onnx (case-insensitive); anything else → <c>auto</c> (lenient —
    /// the sidecar also degrades junk to auto).</summary>
    private static string NormalizeTtsBackend(string? value)
    {
        var normalized = value?.Trim().ToLowerInvariant();
        return normalized is "auto" or "cuda" or "onnx" ? normalized : "auto";
    }
}