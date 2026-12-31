using Microsoft.Extensions.Configuration;

namespace Eva.Backend.Services.Voice;

/// <summary>
/// The ONE app-wide voice language (2026-12-31, user decision): <c>en</c> | <c>de</c>,
/// used by BOTH speech-to-text and text-to-speech whenever a request carries no
/// explicit language. Explicit per-request values still win everywhere.
///
/// Source of truth, lowest → highest priority: built-in default <c>de</c> (2026-12-31 user decision: default <c>en</c>; Deutsch is
/// one click away in the widget settings) ← config <c>voice:language</c>
/// ← the runtime settings key <see cref="SettingsKey"/> (PUT /api/settings — the widget
/// ⚙ popup writes it). It is held in memory and swapped atomically, so a change takes
/// effect for the NEXT request without restarting the app or the sidecar (the sidecar is
/// stateless — the language travels with every request, §6.5).
///
/// This is NOT the UI language (config key <c>language</c>, §10 i18n) — the two are
/// deliberately independent: a user may read the UI in English and dictate in German.
/// </summary>
public sealed class VoiceLanguageSetting
{
    /// <summary>Key in the runtime settings table / PUT /api/settings.</summary>
    public const string SettingsKey = "voiceLanguage";

    public const string Default = "en";

    public static readonly IReadOnlyList<string> Supported = ["en", "de"];

    private volatile string _current;

    public VoiceLanguageSetting(string? initial = null) => _current = Normalize(initial) ?? Default;

    /// <summary>The effective shared language (always a concrete <c>en</c>/<c>de</c>).</summary>
    public string Current => _current;

    /// <summary><c>en</c>/<c>de</c> (trimmed, case-insensitive) or <c>null</c> for anything else.</summary>
    public static string? Normalize(string? value)
    {
        var normalized = value?.Trim().ToLowerInvariant();
        return normalized is "en" or "de" ? normalized : null;
    }

    /// <summary>Applies a runtime change; invalid/blank values are ignored (returns false).</summary>
    public bool TryApply(string? value)
    {
        var normalized = Normalize(value);
        if (normalized is null)
            return false;
        _current = normalized;
        return true;
    }

    /// <summary>The built-in default TTS voice — independent of the language.</summary>
    public const string DefaultVoice = "nina";

    /// <summary>Config binding: <c>voice:language</c>; absent/invalid → <see cref="Default"/>.</summary>
    public static VoiceLanguageSetting Bind(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return new VoiceLanguageSetting(configuration["voice:language"]);
    }

    /// <summary>
    /// STT language for a request: an explicit value wins; otherwise the shared setting
    /// (or, with none wired in, the legacy <c>voice:stt:defaultLanguage</c>). <c>auto</c>
    /// is meaningless for tinyasr (it recognises ONE concrete language) → it resolves to
    /// the shared language for that engine; nemotron/whisper keep real auto-detection.
    /// </summary>
    public static string ResolveStt(string? requested, VoiceSttOptions stt, VoiceLanguageSetting? shared)
    {
        var language = string.IsNullOrWhiteSpace(requested)
            ? shared?.Current ?? stt.DefaultLanguage
            : requested.Trim().ToLowerInvariant();
        if (language == "auto" && stt.Engine == "tinyasr")
            language = shared?.Current ?? Default;
        return language;
    }
}

/// <summary>
/// The user-chosen TTS voice (2026-12-31): runtime settings key <see cref="SettingsKey"/>
/// (PUT /api/settings; the widget settings popup writes it). Rule, kept deliberately
/// simple: an explicit voice setting wins, else <c>voice:sidecar:defaultVoice</c>, else
/// <c>nina</c> — the voice never changes implicitly with the language. Empty = unset.
/// </summary>
public sealed class VoiceNameSetting
{
    public const string SettingsKey = "voiceName";

    private volatile string? _current;

    public VoiceNameSetting(string? initial = null) => _current = Normalize(initial);

    /// <summary>The explicit voice, or <c>null</c> when none was chosen.</summary>
    public string? Current => _current;

    /// <summary>Known Libra voice (lowercase) or <c>null</c>.</summary>
    public static string? Normalize(string? value)
    {
        var normalized = value?.Trim().ToLowerInvariant();
        return normalized is { Length: > 0 } && VoiceService.KnownVoices.Contains(normalized) ? normalized : null;
    }

    /// <summary>Blank clears the choice (back to the default); unknown names are ignored.</summary>
    public bool TryApply(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            _current = null;
            return true;
        }
        var normalized = Normalize(value);
        if (normalized is null)
            return false;
        _current = normalized;
        return true;
    }
}
