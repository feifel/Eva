using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Eva.Backend.Abstractions;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Eva.Tests;

/// <summary>§5.4 "Include system audio": default off, explicit, persisted.</summary>
[Collection("eva-api")]
public sealed class SystemAudioSettingTests(EvaApiFactory factory)
{
    [Fact]
    public async Task IncludeSystemAudio_IsOptIn_AndPersisted()
    {
        using var client = factory.CreateClient();
        async Task<bool> Included() => (await client.GetFromJsonAsync<JsonElement>("/api/state"))
            .GetProperty("audioTodo").GetProperty("includeSystemAudio").GetBoolean();
        Assert.False(await Included());

        using var on = await client.PostAsJsonAsync("/api/voice/system-audio", new { enabled = true });
        Assert.Equal(HttpStatusCode.OK, on.StatusCode);
        Assert.True(await Included());
        var settings = await client.GetStringAsync("/api/settings");
        Assert.DoesNotContain("includeSystemAudio", settings); // not a vault-synced setting

        using var missing = await client.PostAsJsonAsync("/api/voice/system-audio", new { });
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        using var off = await client.PostAsJsonAsync("/api/voice/system-audio", new { enabled = false });
        Assert.False(await Included());

        using var viaSettings = await client.PutAsJsonAsync("/api/settings",
            new Dictionary<string, string> { ["includeSystemAudio"] = "true" });
        Assert.False(await Included()); // only the dedicated endpoint can opt in
    }

    [Fact]
    public async Task IncludeSystemAudio_RejectsForeignOrigin()
    {
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/voice/system-audio")
        {
            Content = JsonContent.Create(new { enabled = true }),
        };
        request.Headers.Add("Origin", "http://evil.example");

        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(request)).StatusCode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CaptureErrors_AreServiceUnavailable(bool failOnStart)
    {
        using var broken = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddSingleton<IMicrophoneCapture>(new BrokenMicrophone(failOnStart))));
        using var client = broken.CreateClient();

        using var start = await client.PostAsync("/api/voice/record/start", null);
        using var response = failOnStart ? null : await client.PostAsync("/api/voice/record/stop", null);
        var failed = response ?? start;

        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        Assert.Contains("no audio device", await failed.Content.ReadAsStringAsync());
    }

    private sealed class BrokenMicrophone(bool failOnStart) : IMicrophoneCapture
    {
        private static AudioCaptureException Error() => new(AudioErrorKind.NoDevice, "no audio device found");

        public bool IsRecording { get; private set; }
        public TimeSpan Elapsed => TimeSpan.Zero;
        public float PeakLevel => 0;

        public Task StartAsync(MicrophoneCaptureOptions? options = null, CancellationToken ct = default)
        {
            if (failOnStart)
                throw Error();
            IsRecording = true;
            return Task.CompletedTask;
        }

        public Task<MicrophoneCaptureResult> StopAsync(CancellationToken ct = default) => throw Error();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
