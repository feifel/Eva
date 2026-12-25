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
}