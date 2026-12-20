namespace Eva.Backend.Abstractions;

/// <summary>
/// Microphone + system-audio capture. Windows: NAudio/WASAPI; Linux: PipeWire monitor source.
/// No real implementation exists on Linux for Phases 0–6 — mock/stub only.
/// </summary>
public interface IAudioCaptureProvider
{
    /// <summary>Microphone capture (Talk button, Audio→TODO toggle).</summary>
    IAsyncEnumerable<AudioChunk> CaptureMicrophoneAsync(CancellationToken ct = default);

    /// <summary>System-audio loopback (optional; meeting audio).</summary>
    IAsyncEnumerable<AudioChunk> CaptureSystemAudioAsync(CancellationToken ct = default);
}
