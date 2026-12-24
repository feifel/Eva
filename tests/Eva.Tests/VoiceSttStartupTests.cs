using Eva.Backend.Services.Voice;
using Microsoft.Extensions.DependencyInjection;

namespace Eva.Tests;

/// <summary>
/// m3 (review follow-up, CR 2026-12-25): <c>voice:stt:device</c> is bound EAGERLY
/// during host setup (EmbeddingOptions pattern) — an invalid device must kill
/// STARTUP, not surface as an unhandled 500 on the first voice request (the lazy
/// singleton the review caught; with it, the host built fine and the exception
/// only arrived when the sidecar was first spawned).
///
/// HARNESS NOTE: <see cref="EvaApiFactory"/> (WebApplicationFactory) swallows the
/// entry point's original exception — production's process crash prints the
/// actionable <see cref="VoiceSttOptions.Bind"/> message, but the test host only
/// reports "The entry point exited without ever building an IHost". The message
/// itself is asserted at the Bind level in <see cref="VoiceSttOptionsTests"/>;
/// what these tests prove is the WHEN: bad device ⇒ startup dies, and ONLY the
/// device value does (compute type is validated by the sidecar, passed through
/// untouched — so it must not break host setup).
/// </summary>
[Collection("eva-api")]
public sealed class VoiceSttStartupTests
{
    [Fact]
    public void Startup_FailsFast_OnUnknownSttDevice()
    {
        Environment.SetEnvironmentVariable("VOICE__STT__DEVICE", "gpu");
        try
        {
            using var factory = new EvaApiFactory();
            // Host construction (and therefore the eager Bind) is triggered by the
            // first client access; a bad device must prevent it entirely.
            var ex = Record.Exception(() => factory.CreateClient());
            Assert.NotNull(ex); // startup fails — the host is never built
        }
        finally
        {
            Environment.SetEnvironmentVariable("VOICE__STT__DEVICE", null);
        }
    }

    [Fact]
    public void Startup_FailureIsScopedToDeviceValidation_UnknownComputeTypeDoesNotBreakSetup()
    {
        // Differential pin: Bind passes the compute type through as-is (the
        // sidecar validates it against ctranslate2's set) — a bogus computeType
        // must NOT kill startup, so the fail-fast above is provably the DEVICE
        // validation and not ambient config damage.
        Environment.SetEnvironmentVariable("VOICE__STT__COMPUTETYPE", "not-a-real-type");
        try
        {
            using var factory = new EvaApiFactory();
            using var client = factory.CreateClient(); // must not throw
            Assert.NotNull(client);
            var options = factory.Services.GetRequiredService<VoiceSttOptions>();
            Assert.Equal("not-a-real-type", options.ComputeType); // passed through
            Assert.Equal("auto", options.Device);
        }
        finally
        {
            Environment.SetEnvironmentVariable("VOICE__STT__COMPUTETYPE", null);
        }
    }

    [Fact]
    public void Startup_Succeeds_WithDefaultDevice()
    {
        // Control: the shipped default ("auto") starts cleanly — the fail-fast is
        // about the VALUE, not the binding site. The eagerly-bound singleton
        // resolves to the validated instance.
        using var factory = new EvaApiFactory();
        using var client = factory.CreateClient();
        Assert.NotNull(client);
        var options = factory.Services.GetRequiredService<VoiceSttOptions>();
        Assert.Equal("auto", options.Device);
        Assert.Null(options.ComputeType);
    }
}