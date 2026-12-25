namespace Eva.Backend.Services.Attachments;

/// <summary>
/// One-microphone-owner arbitration (CR 2026-12-25, §5.4): ● record and ◎ bullseye are
/// mutually exclusive — the OS gives one capture stream per provider, and both flows
/// drive the same <see cref="Eva.Backend.Abstractions.IAudioCaptureProvider"/>/
/// <see cref="Eva.Backend.Abstractions.IMicrophoneCapture"/> instance that Talk and the
/// Audio→TODO rolling capture also use. Talk contention surfaces through the providers
/// themselves (InvalidOperationException → 409 on the Talk endpoints; the Audio→TODO
/// loop yields/retries); THIS arbiter only serializes the two NEW owners against each
/// other and exposes their state.
/// </summary>
public sealed class MicOwnerArbiter
{
    private readonly Lock _gate = new();
    private bool _recording;
    private bool _bullseye;

    public bool RecordingActive { get { lock (_gate) return _recording; } }

    public bool BullseyeActive { get { lock (_gate) return _bullseye; } }

    /// <summary>False when the other owner is active (→ the caller answers 409).</summary>
    public bool TryBeginRecording()
    {
        lock (_gate)
        {
            if (_recording || _bullseye)
                return false;
            _recording = true;
            return true;
        }
    }

    public void EndRecording()
    {
        lock (_gate)
            _recording = false;
    }

    /// <summary>False when a recording (or another bullseye) is active (→ 409).</summary>
    public bool TryBeginBullseye()
    {
        lock (_gate)
        {
            if (_recording || _bullseye)
                return false;
            _bullseye = true;
            return true;
        }
    }

    public void EndBullseye()
    {
        lock (_gate)
            _bullseye = false;
    }
}
