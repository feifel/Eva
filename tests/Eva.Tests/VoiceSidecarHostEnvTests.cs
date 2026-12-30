using Eva.Backend.Services.Voice;
using Microsoft.Extensions.Configuration;

namespace Eva.Tests;

/// <summary>
/// §6.5 sidecar configuration channel: the <c>voice:stt</c> section is forwarded
/// to the spawned Python sidecar through the child-process ENVIRONMENT
/// (EVA_STT_DEVICE / EVA_STT_COMPUTE_TYPE / EVA_STT_ENGINE — Wave 1,
/// 2026-12-25). A null compute type UNSETS any inherited value; the engine
/// always carries the configured value (default <c>nemotron</c>).
/// </summary>
public sealed class VoiceSidecarHostEnvTests
{
    private static VoiceSidecarOptions SidecarOptions() => new()
    {
        PythonPath = "/usr/bin/python3",
        AppPath = "/repo/sidecar/voice/app.py",
    };

    private static VoiceSttOptions BindStt(params (string Key, string? Value)[] values)
    {
        var builder = new ConfigurationBuilder();
        if (values.Length > 0)
        {
            builder.AddInMemoryCollection(
                values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value)));
        }
        return VoiceSttOptions.Bind(builder.Build());
    }

    [Fact]
    public void BuildManagedOptions_ForwardsEngineDeviceAndComputeType()
    {
        var stt = BindStt(
            ("voice:stt:engine", "whisper"),
            ("voice:stt:device", "cpu"),
            ("voice:stt:computeType", "int8"));

        var options = VoiceSidecarHost.BuildManagedOptions(SidecarOptions(), stt);

        Assert.NotNull(options.EnvironmentVariables);
        Assert.Equal("whisper", options.EnvironmentVariables!["EVA_STT_ENGINE"]);
        Assert.Equal("cpu", options.EnvironmentVariables!["EVA_STT_DEVICE"]);
        Assert.Equal("int8", options.EnvironmentVariables!["EVA_STT_COMPUTE_TYPE"]);
    }

    [Fact]
    public void BuildManagedOptions_DefaultEngineIsNemotron()
    {
        // Wave 1: no voice:stt:engine configured → the sidecar gets the
        // default engine (nemotron) explicitly, never an unset variable.
        var options = VoiceSidecarHost.BuildManagedOptions(
            SidecarOptions(), BindStt());

        Assert.NotNull(options.EnvironmentVariables);
        Assert.Equal("nemotron", options.EnvironmentVariables!["EVA_STT_ENGINE"]);
    }

    [Fact]
    public void BuildManagedOptions_ForwardsTtsThreadPin()
    {
        // Wave 2: voice:sidecar:ttsThreads is forwarded as EVA_TTS_THREADS
        // (the sidecar pins TTS synthesis threads — default 8, the ORT
        // default of 16 would oversubscribe the shared dev box).
        var options = VoiceSidecarHost.BuildManagedOptions(
            new VoiceSidecarOptions
            {
                PythonPath = "/usr/bin/python3",
                AppPath = "/repo/sidecar/voice/app.py",
                TtsThreads = 6,
            },
            BindStt());

        Assert.NotNull(options.EnvironmentVariables);
        Assert.Equal("6", options.EnvironmentVariables!["EVA_TTS_THREADS"]);
    }

    [Theory]
    [InlineData("cuda")]
    [InlineData("onnx")]
    public void BuildManagedOptions_ForwardsTtsBackend(string backend)
    {
        var options = VoiceSidecarHost.BuildManagedOptions(
            new VoiceSidecarOptions
            {
                PythonPath = "/usr/bin/python3",
                AppPath = "/repo/sidecar/voice/app.py",
                TtsBackend = backend,
            },
            BindStt());

        Assert.Equal(backend, options.EnvironmentVariables!["EVA_TTS_BACKEND"]);
    }

    [Theory]
    [InlineData("CUDA", "cuda")]
    [InlineData(" onnx ", "onnx")]
    [InlineData("auto", "auto")]
    [InlineData("directml", "auto")]
    [InlineData("", "auto")]
    [InlineData(null, "auto")]
    public void Bind_NormalizesTtsBackend(string? configured, string expected)
    {
        var pairs = new List<KeyValuePair<string, string?>>();
        if (configured is not null)
            pairs.Add(new("voice:sidecar:ttsBackend", configured));
        var config = new ConfigurationBuilder().AddInMemoryCollection(pairs).Build();

        var options = VoiceSidecarOptions.Bind(config, AppContext.BaseDirectory);

        Assert.Equal(expected, options.TtsBackend);
        Assert.Equal("auto", new VoiceSidecarOptions
        {
            PythonPath = "p", AppPath = "a",
        }.TtsBackend);
    }

    [Fact]
    public void RecordDefaults_MatchAppsettingsJson()
    {
        // appsettings.json pins ttsThreads 8 + playbackPrebufferMs 750 — the
        // record defaults must match so code and JSON never drift apart.
        var options = new VoiceSidecarOptions
        {
            PythonPath = "/usr/bin/python3",
            AppPath = "/repo/sidecar/voice/app.py",
        };

        Assert.Equal(8, options.TtsThreads);
        Assert.Equal(750, options.PlaybackPrebufferMs);
    }

    [Fact]
    public void Bind_ParsesTtsThreadsAndPrebuffer()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new[]
        {
            new KeyValuePair<string, string?>("voice:sidecar:ttsThreads", "5"),
            new KeyValuePair<string, string?>("voice:sidecar:playbackPrebufferMs", "250"),
        }).Build();

        var options = VoiceSidecarOptions.Bind(config, AppContext.BaseDirectory);

        Assert.Equal(5, options.TtsThreads);
        Assert.Equal(250, options.PlaybackPrebufferMs);
    }

    [Fact]
    public void Bind_ClampsThreadPinToProcessorCount()
    {
        // n2 (Wave-2 review): a stale/huge pin must never exceed the machine's
        // core count (the sidecar clamps too — defense in depth).
        var builder = new ConfigurationBuilder().AddInMemoryCollection(new[]
        {
            new KeyValuePair<string, string?>("voice:sidecar:ttsThreads", "100000"),
        });
        var options = VoiceSidecarOptions.Bind(builder.Build(), AppContext.BaseDirectory);

        Assert.Equal(Environment.ProcessorCount, options.TtsThreads);
    }

    [Fact]
    public void Bind_InvalidTtsValues_FallBackToDefaults()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new[]
        {
            new KeyValuePair<string, string?>("voice:sidecar:ttsThreads", "0"),
            new KeyValuePair<string, string?>("voice:sidecar:playbackPrebufferMs", "-1"),
        }).Build();

        var options = VoiceSidecarOptions.Bind(config, AppContext.BaseDirectory);

        Assert.Equal(8, options.TtsThreads);        // non-positive → default
        Assert.Equal(750, options.PlaybackPrebufferMs); // negative → default
    }
}