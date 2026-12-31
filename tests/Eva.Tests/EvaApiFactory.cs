using Eva.Backend.Abstractions;
using Eva.Backend.Services.Audio;
using Eva.Backend.Services.Capture;
using Eva.Backend.Services.Secrets;
using Eva.Backend.Services.Voice;
using Eva.Backend.Services.Worklog;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Eva.Tests;

/// <summary>
/// Shared, hermetic host fixture for every test class that drives the real API
/// (WebApplicationFactory&lt;Program&gt;). All EVA_* paths point at one temporary
/// directory so tests never touch the real user config/data/vault.
///
/// Voice is stubbed here too (§13 MockProvider discipline): the sidecar host,
/// the typed client (on a <see cref="FakeSidecarStub"/> handler) and playback are
/// replaced with in-memory doubles via <see cref="ConfigureWebHost"/>, so API tests
/// never spawn a Python sidecar or play audio. Tests tweak <see cref="SidecarStub"/>
/// for edge cases.
///
/// NOTE: the stubs MUST be injected through the <c>ConfigureWebHost</c> override —
/// <c>WithWebHostBuilder(...)</c> returns a *new derived factory* and silently
/// discards the configuration when its return value is ignored (WebApplicationFactory
/// is immutable by design). <see cref="VoiceApiTests"/> asserts the wiring so a
/// regression fails loudly instead of hitting the real sidecar.
///
/// Classes using this fixture MUST declare <c>[Collection("eva-api")]</c> — the
/// factory sets process-global environment variables at construction, so only one
/// host (and one set of EVA_* variables) may exist at a time.
/// </summary>
public sealed class EvaApiFactory : WebApplicationFactory<Program>
{
    public string Root { get; } =
        Path.Combine(Path.GetTempPath(), $"eva-api-test-{Guid.NewGuid():N}");

    /// <summary>In-memory fake of the sidecar HTTP contract (route-aware defaults).</summary>
    public FakeSidecarStub SidecarStub { get; } = new();

    /// <summary>Stub lifecycle host (no process; fixed URL the stub intercepts).</summary>
    public StubVoiceSidecarHost SidecarHost { get; } = new();

    public EvaApiFactory()
    {
        Directory.CreateDirectory(Root);
        Environment.SetEnvironmentVariable("EVA_CONFIG_DIR", Path.Combine(Root, "config"));
        Environment.SetEnvironmentVariable("EVA_DATA_DIR", Path.Combine(Root, "data"));
        Environment.SetEnvironmentVariable("EVA_VAULT_DIR", Path.Combine(Root, "vault"));
        Environment.SetEnvironmentVariable("EVA_PORT", "5080");
        // The proposer scan loop is LIVE in production (lead decision, 10C) — but its
        // background pass must never race request-state assertions inside API tests
        // (a created request could be auto-proposed between create and assert). The
        // kill-switch keeps the service registered but inert; the loop itself is
        // covered at the service level (RequestProposerTests) and through the E2E-gated
        // /propose-ai endpoint.
        Environment.SetEnvironmentVariable("REQUESTS__PROPOSELOOP__ENABLED", "false");
        // Same reasoning for the executor scan loop (10D-1, live by default): a
        // background execution pass must never race request-state assertions.
        Environment.SetEnvironmentVariable("REQUESTS__EXECUTELOOP__ENABLED", "false");
        // The one-time legacy-proposal migration (10D-2a) runs at startup in production
        // and FREEZES the legacy writers — but these API tests exercise the legacy
        // proposal lifecycle surface (voice accept/reject/edit), which must stay
        // seedable and unfrozen. The migration is covered at the service level
        // (LegacyProposalMigrationTests), so the API host skips it.
        Environment.SetEnvironmentVariable("REQUESTS__LEGACYMIGRATION__ENABLED", "false");
        // Wave 5a (§16): the one-time todos/ → ToDo-request migration runs at startup in
        // production and CONSUMES todos/ — but these API tests seed todos through the
        // /api/todos facade (which writes ToDo requests directly; no legacy todos/
        // files are ever produced). The migration itself is covered at the service
        // level (TodoMigrationTests), so the API host skips it.
        Environment.SetEnvironmentVariable("REQUESTS__TODOMIGRATION__ENABLED", "false");
        // Same reasoning for the collector scan loop (10E-a, live by default): a
        // background collection pass must never race request-state assertions.
        Environment.SetEnvironmentVariable("REQUESTS__COLLECTORS__ENABLED", "false");
        // Wave 6: same reasoning for the built-in daily WorkLogSubmission collector loop
        // (requests:worklogSubmission:enabled, default true in production): a background
        // collection pass must never race request-state assertions. The collector itself
        // is covered at the service level (WorkLogSubmissionCollectorTests) and through
        // the E2E-gated /requests/worklog-submission/collect endpoint.
        Environment.SetEnvironmentVariable("REQUESTS__WORKLOGSUBMISSION__ENABLED", "false");
        // §16 Wave 12: the fresh-vault demo request seeding (requests:seedDemoRequests,
        // default ON) would plant 16 [Demo] requests into the shared API-test vault at
        // startup — unfiltered list/counter assertions would see them. The seeder itself
        // is covered at the service level (DemoRequestSeederTests); the API host skips it.
        Environment.SetEnvironmentVariable("REQUESTS__SEEDDEMOREQUESTS", "false");
        // Wave 3a (§6.1 idle capture): the capture service scans on a timer and files
        // idle-capture entries into the shared vault — a background write that must
        // never race worklog-state assertions (and whose PNG writes belong to the
        // opt-in service-level tests, not the API suite). Kill switch per the lead
        // decision; tests that want idle capture opt in via their own config.
        Environment.SetEnvironmentVariable("WORKLOG__IDLECAPTURE__ENABLED", "false");
        // NOTE — the backlog counter service (10E-c, requests:backlogLoop:enabled,
        // default TRUE) is deliberately NOT disabled here: the mail/teams counter
        // cache rows are part of the /api/state shape API tests assert, and the
        // service only ever READS the request vault + writes the counter cache — it
        // can never race request-state assertions.
    }

    /// <summary>Replaces the voice services with in-memory test doubles (last-write-wins DI).</summary>
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IVoiceSidecarHost>(SidecarHost);
            services.AddSingleton<VoiceSidecarClient>(_ => new VoiceSidecarClient(
                _ => Task.FromResult(StubVoiceSidecarHost.FixedUrl), SidecarStub,
                // Live STT (2026-12-31): the stub sidecar has no WebSocket - the relay
                // sees "streaming unsupported" and every Talk test takes the batch path.
                liveSocketFactory: (_, _) => throw new VoiceSidecarException(501, "stub sidecar: no live STT")));
            services.AddSingleton<IAudioPlayback>(new NoAudioPlayback());
            services.AddSingleton<ISecretStore>(new NullSecretStore());
            services.AddSingleton<IClipboardProvider>(new FakeClipboardProvider());
            services.AddSingleton<IUrlOpener>(new FakeUrlOpener());
            // Tests never capture the real desktop (§6.1).
            services.AddSingleton<IScreenCaptureProvider>(new SyntheticScreenCaptureProvider());
            // Never open the real microphone or speakers, whatever the OS default is.
            var audio = new FakeAudioCaptureProvider();
            services.AddSingleton<IAudioCaptureProvider>(audio);
            services.AddSingleton<IMicrophoneCapture>(audio);
            // …and never read or record the user's real window titles.
            services.AddSingleton<IForegroundWindowProvider>(new FakeForegroundWindowProvider());
            services.AddSingleton<IIdleDetector>(new FakeIdleDetector());
        });
    }

    public override ValueTask DisposeAsync()
    {
        foreach (var key in new[] { "EVA_CONFIG_DIR", "EVA_DATA_DIR", "EVA_VAULT_DIR", "EVA_PORT",
                                     "REQUESTS__PROPOSELOOP__ENABLED",
                                     "REQUESTS__EXECUTELOOP__ENABLED",
                                     "REQUESTS__LEGACYMIGRATION__ENABLED",
                                     "REQUESTS__TODOMIGRATION__ENABLED",
                                     "REQUESTS__COLLECTORS__ENABLED",
                                     "REQUESTS__WORKLOGSUBMISSION__ENABLED",
                                     "REQUESTS__SEEDDEMOREQUESTS",
                                     "WORKLOG__IDLECAPTURE__ENABLED" })
            Environment.SetEnvironmentVariable(key, null);
        TestDirectory.Delete(Root);
        return base.DisposeAsync();
    }
}

[CollectionDefinition("eva-api")]
public sealed class EvaApiCollection : ICollectionFixture<EvaApiFactory> { }
