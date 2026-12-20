namespace Eva.Backend.Abstractions;

/// <summary>One captured audio chunk (rolling STT chunks, TTS output).</summary>
public sealed record AudioChunk(ReadOnlyMemory<byte> Data, string Format);

/// <summary>STT result (sidecar contract, §6.5).</summary>
public sealed record TranscriptResult(string Text, string Language, double Confidence);

/// <summary>TTS request.</summary>
public sealed record SpeakRequest(string Text, string Voice = "Ekam", string Language = "en");

/// <summary>One available voice.</summary>
public sealed record VoiceInfo(string Id, string Name, string Language);

/// <summary>Voice capabilities (streaming, offline, language support, …).</summary>
public sealed record VoiceCapabilities(bool Streaming, bool Offline, bool SupportsGerman, bool SupportsEnglish);

/// <summary>STT + TTS provider (Python voice sidecar in Phase 3+; mock until then).</summary>
public interface IVoiceProvider
{
    Task<TranscriptResult> TranscribeAsync(Stream wav, string language = "en", CancellationToken ct = default);
    IAsyncEnumerable<AudioChunk> SpeakAsync(SpeakRequest request, CancellationToken ct = default);
    IReadOnlyList<VoiceInfo> Voices { get; }
    VoiceCapabilities Capabilities { get; }
}
