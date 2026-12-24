using Eva.Backend.Services.Voice;
using Microsoft.Extensions.Configuration;

namespace Eva.Tests;

/// <summary>
/// §6.5 GPU seam (CR 2026-12-25): <c>voice:stt</c> binding — defaults, user
/// overrides and fail-fast validation of the device value (a typo'd device must
/// not surface as a sidecar spawn error on first voice use).
/// </summary>
public sealed class VoiceSttOptionsTests
{
    private static VoiceSttOptions Bind(params (string Key, string? Value)[] values)
    {
        var builder = new ConfigurationBuilder();
        if (values.Length > 0)
            builder.AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value)));
        return VoiceSttOptions.Bind(builder.Build());
    }

    [Fact]
    public void Defaults_AreAutoAndNoExplicitComputeType()
    {
        var options = Bind();
        Assert.Equal("auto", options.Device);
        Assert.Null(options.ComputeType); // sidecar per-device default applies
    }

    [Fact]
    public void UserConfig_OverridesDeviceAndComputeType()
    {
        var options = Bind(
            ("voice:stt:device", "cuda"),
            ("voice:stt:computeType", "float16"));
        Assert.Equal("cuda", options.Device);
        Assert.Equal("float16", options.ComputeType);
    }

    [Fact]
    public void Device_IsCaseInsensitiveAndTrimmed()
    {
        var options = Bind(("voice:stt:device", "  CUDA "));
        Assert.Equal("cuda", options.Device);
    }

    [Fact]
    public void BlankComputeType_FallsBackToSidecarDefault()
    {
        var options = Bind(("voice:stt:computeType", "   "));
        Assert.Null(options.ComputeType);
    }

    [Theory]
    [InlineData("gpu")]
    [InlineData("metal")]
    [InlineData("CUDA2")]
    public void InvalidDevice_ThrowsFailFast(string device)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Bind(("voice:stt:device", device)));
        Assert.Contains("voice:stt:device", ex.Message);
        Assert.Contains("auto, cuda, cpu", ex.Message);
    }
}
