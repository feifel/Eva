namespace Eva.Backend.Services.Audio;

/// <summary>Sample layout of a capture device's raw bytes.</summary>
public sealed record PcmFormat(int SampleRateHz, int Channels, int BitsPerSample, bool IsFloat);

/// <summary>
/// Streaming conversion of device audio to mono floats at the target rate (§6.5: 16 kHz):
/// channels are averaged, then resampled with a windowed-sinc low-pass. Pure managed code,
/// so it is unit-tested on every platform. Stateful: one instance per source.
/// </summary>
public sealed class PcmConverter
{
    private const int ZeroCrossings = 12;

    private readonly PcmFormat _format;
    private readonly double _step;      // input samples per output sample
    private readonly double _cutoff;    // fraction of the input rate
    private readonly int _halfWidth;
    private readonly List<float> _input = [];
    private byte[] _partial = [];
    private double _position;           // next output time, in samples of _input

    public PcmConverter(PcmFormat format, int targetRateHz = 16000)
    {
        var supported = format.IsFloat ? format.BitsPerSample == 32 : format.BitsPerSample is 16 or 24 or 32;
        if (!supported || format.Channels < 1 || format.SampleRateHz < 8000)
            throw new NotSupportedException($"unsupported capture format {format}");

        _format = format;
        _step = format.SampleRateHz / (double)targetRateHz;
        _cutoff = 0.45 / Math.Max(1.0, _step);
        _halfWidth = _step == 1.0 ? 0 : (int)Math.Ceiling(ZeroCrossings / (2 * _cutoff));
    }

    public float[] Convert(ReadOnlySpan<byte> data)
    {
        AppendMono(data);
        if (_step == 1.0)
        {
            var same = _input.ToArray();
            _input.Clear();
            return same;
        }

        var output = new List<float>((int)(_input.Count / _step) + 1);
        while (_position + _halfWidth < _input.Count)
        {
            output.Add(Interpolate(_position));
            _position += _step;
        }

        var consumed = Math.Clamp((int)_position - _halfWidth, 0, _input.Count);
        _input.RemoveRange(0, consumed);
        _position -= consumed;
        return [.. output];
    }

    private float Interpolate(double time)
    {
        double sum = 0, weights = 0;
        var first = Math.Max(0, (int)Math.Ceiling(time - _halfWidth));
        var last = Math.Min(_input.Count - 1, (int)Math.Floor(time + _halfWidth));
        for (var i = first; i <= last; i++)
        {
            var x = i - time;
            var sinc = x == 0 ? 1.0 : Math.Sin(2 * Math.PI * _cutoff * x) / (2 * Math.PI * _cutoff * x);
            var weight = sinc * (0.5 + 0.5 * Math.Cos(Math.PI * x / _halfWidth));
            sum += weight * _input[i];
            weights += weight;
        }

        return weights == 0 ? 0f : (float)(sum / weights);
    }

    private void AppendMono(ReadOnlySpan<byte> data)
    {
        if (_partial.Length > 0)
        {
            byte[] joined = [.. _partial, .. data];
            data = joined;
        }

        var sampleBytes = _format.BitsPerSample / 8;
        var frameBytes = sampleBytes * _format.Channels;
        var offset = 0;
        for (; offset + frameBytes <= data.Length; offset += frameBytes)
        {
            float sum = 0;
            for (var channel = 0; channel < _format.Channels; channel++)
                sum += Sample(data.Slice(offset + channel * sampleBytes, sampleBytes));
            _input.Add(sum / _format.Channels);
        }

        _partial = data[offset..].ToArray();
    }

    private float Sample(ReadOnlySpan<byte> s) => _format switch
    {
        { IsFloat: true } => BitConverter.ToSingle(s),
        { BitsPerSample: 16 } => BitConverter.ToInt16(s) / 32768f,
        { BitsPerSample: 24 } => ((s[0] << 8) | (s[1] << 16) | (s[2] << 24)) / 2147483648f,
        _ => BitConverter.ToInt32(s) / 2147483648f,
    };
}

/// <summary>
/// Mixes microphone and system audio into PCM s16 mono. The microphone drives the clock:
/// loopback delivers nothing while the PC is silent, so missing samples are silence, and
/// its backlog is capped so it cannot drift further than one second behind.
/// </summary>
public sealed class MonoMixer(int maxBacklogSamples = 16000)
{
    private readonly Queue<float> _system = new();

    public int Backlog => _system.Count;

    public void AddSystem(ReadOnlySpan<float> samples)
    {
        foreach (var sample in samples)
            _system.Enqueue(sample);
        while (_system.Count > maxBacklogSamples)
            _system.Dequeue();
    }

    public byte[] MixMicrophone(ReadOnlySpan<float> microphone)
    {
        var pcm = new byte[microphone.Length * 2];
        for (var i = 0; i < microphone.Length; i++)
        {
            var sum = microphone[i] + (_system.TryDequeue(out var system) ? system : 0f);
            var value = (short)Math.Clamp(MathF.Round(sum * 32768f), short.MinValue, short.MaxValue);
            pcm[2 * i] = (byte)value;
            pcm[2 * i + 1] = (byte)(value >> 8);
        }

        return pcm;
    }
}
