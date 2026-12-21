using System.Diagnostics;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Models;
using Eva.Backend.Services.Vision;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace Eva.Tests;

/// <summary>
/// OPT-IN real smoke (NOT part of the default run — §13: CI stays hermetic, no model
/// server): set <c>EVA_VISION_SMOKE_SEED_DIR</c> to the Phase-0 spike seed directory
/// (e.g. <c>/home/roman/Projects/Eva/spike</c>) and the fact runs the real pipeline
/// end-to-end: ModelManager materializes VisionPsy2 from the seed (hash-verified copy,
/// dynamic loopback port, random in-memory API key, <c>-ngl 0</c> CPU-only), spawns
/// llama-server, classifies ONE golden fixture and reports the wall latency. The server
/// is stopped gracefully (SIGTERM → wait → kill by PID) in the finally — the test never
/// touches foreign processes and never binds :8080 (PortAllocator picks an OS-assigned
/// ephemeral port).
///
/// Run:  EVA_VISION_SMOKE_SEED_DIR=$PWD/spike dotnet test Eva.slnx --filter VisionRealSmoke
/// </summary>
public sealed class VisionRealSmokeTests(ITestOutputHelper output)
{
    /// <summary>Default fixture: GitHub repo page — the §6.1 guide makes "coding" unambiguous.</summary>
    private const string DefaultFixture = "02-github-llama.png";

    [Fact]
    public async Task RealVision_GoldenFixture_Classifies()
    {
        var seedDir = Environment.GetEnvironmentVariable("EVA_VISION_SMOKE_SEED_DIR");
        if (string.IsNullOrWhiteSpace(seedDir))
            return; // opt-in — absent in default runs (documented above)

        if (!Directory.Exists(seedDir))
            throw new DirectoryNotFoundException($"EVA_VISION_SMOKE_SEED_DIR '{seedDir}' does not exist");

        var fixtureName = Environment.GetEnvironmentVariable("EVA_VISION_SMOKE_FIXTURE") ?? DefaultFixture;
        var fixturePath = Path.Combine(seedDir, "fixtures", "golden", fixtureName);
        if (!File.Exists(fixturePath))
            throw new FileNotFoundException($"golden fixture not found: {fixturePath}");

        var golden = System.Text.Json.JsonDocument.Parse(
            await File.ReadAllTextAsync(Path.Combine(seedDir, "fixtures", "golden.json")));
        var expectedActivity = golden.RootElement.TryGetProperty(fixtureName, out var entry) &&
                               entry.TryGetProperty("activity", out var activity)
            ? activity.GetString()
            : null;

        var root = Path.Combine(Path.GetTempPath(), $"eva-vision-smoke-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        ModelManager? manager = null;
        try
        {
            var options = new ModelManagerOptions
            {
                SeedDir = seedDir,
                Ngl = 0, // CPU-only on the Linux dev box (§8) — never touches the Strata GPU
                HealthTimeout = TimeSpan.FromSeconds(300),
            };

            manager = new ModelManager(options, Path.Combine(root, "models"), NullLogger<ModelManager>.Instance);

            // Materialize + spawn (dynamic loopback port, per-run API key — §6.6/§9).
            var endpoint = await manager.EnsureServerAsync(ModelCatalog.VisionPsy2_850MId);
            output.WriteLine($"llama-server ready: {endpoint.BaseUrl} (pid {endpoint.ProcessId})");

            var vision = new LocalVisionProvider(
                new VisionOptions { Enabled = true, TimeoutSeconds = 300 },
                manager);

            var image = new ImageInput(await File.ReadAllBytesAsync(fixturePath), "image/png");

            var sw = Stopwatch.StartNew();
            var classification = await vision.ClassifyAsync(image);
            sw.Stop();

            output.WriteLine($"fixture={fixtureName} expected={expectedActivity ?? "?"} " +
                             $"activity={classification.Activity} confidence={classification.Confidence:F2} " +
                             $"project={classification.Project ?? "-"} task={classification.Task ?? "-"}");
            output.WriteLine($"summary: {classification.Summary}");
            output.WriteLine($"LATENCY wall={sw.ElapsedMilliseconds} ms (cold-start-inclusive, CPU-only)");

            // The spike gate (§14 Phase 0): schema-valid JSON. Activity match is a
            // quality signal — assert it only when the golden label is known.
            Assert.Contains(classification.Activity, VisionPrompts.Activities);
            if (expectedActivity is not null)
                Assert.Equal(expectedActivity, classification.Activity);

            // Sanity gate: generous, but a hung inference must fail the test.
            Assert.True(sw.ElapsedMilliseconds < 120_000, $"vision inference exceeded 120 s: {sw.ElapsedMilliseconds} ms");
        }
        finally
        {
            if (manager is not null)
            {
                await manager.DisposeAsync(); // graceful stop: SIGTERM → wait → kill by PID
                output.WriteLine("llama-server stopped");
            }
            try { Directory.Delete(root, true); } catch (IOException) { /* best effort */ }
        }
    }
}
