using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Eva.Backend.Services.Models;

namespace Eva.Tests;

/// <summary>
/// <see cref="ModelManager"/> end-to-end, hermetic: the dev seed-copy materialization
/// path (§6.6) and the exact llama-server spawn shape — driven through a fake
/// llama-server shell script, so no download and no real server is involved.
/// </summary>
public sealed class ModelManagerSeedAndSpawnTests : IDisposable
{
    private readonly TempDirectory _dir = new("eva-modelmanager");
    private readonly string _modelsRoot = string.Empty;
    private readonly string _manifestDir;
    private readonly string _seedDir;
    private readonly string _fakeServerPath;
    private readonly string _argsFile;
    private readonly string _pidFile;

    private const string MainContent = "GGUF-TEST-MAIN-CONTENT";
    private const string MmprojContent = "GGUF-TEST-MMPROJ-CONTENT-0123456789";

    public ModelManagerSeedAndSpawnTests()
    {
        _modelsRoot = _dir.Combine("models");
        _manifestDir = _dir.Combine("manifests");
        _seedDir = _dir.Combine("seed");
        Directory.CreateDirectory(_manifestDir);
        Directory.CreateDirectory(Path.Combine(_seedDir, "models"));
        Directory.CreateDirectory(Path.Combine(_seedDir, "bin", "llama"));

        File.WriteAllText(Path.Combine(_seedDir, "models", "test-main.gguf"), MainContent);
        File.WriteAllText(Path.Combine(_seedDir, "models", "mmproj-test.gguf"), MmprojContent);

        _argsFile = _dir.Combine("llama-args.txt");
        _pidFile = _dir.Combine("llama.pid");
        _fakeServerPath = OperatingSystem.IsWindows()
            ? FakeChild.Create(_dir.Root, "fake-llama-server", _pidFile, _argsFile)
            : MakeExecutable(
            _dir.Combine("fake-llama-server"),
            $"#!/bin/sh\necho $$ > '{_pidFile}'\nprintf '%s\\n' \"$@\" > '{_argsFile}'\nexec sleep 60\n");

        WriteManifest();
    }

    public void Dispose() => _dir.Dispose();

    private static string MakeExecutable(string path, string content)
    {
        File.WriteAllText(path, content);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    private void WriteManifest()
    {
        var manifest = new ModelManifest
        {
            ModelId = "test-model",
            DisplayName = "Test Model",
            Files =
            [
                new ModelFileEntry
                {
                    FileName = "test-main.gguf",
                    Url = "https://example.invalid/test-main.gguf",
                    Sha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(MainContent))).ToLowerInvariant(),
                    SizeBytes = Encoding.UTF8.GetByteCount(MainContent),
                },
                new ModelFileEntry
                {
                    FileName = "mmproj-test.gguf",
                    Url = "https://example.invalid/mmproj-test.gguf",
                    Sha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(MmprojContent))).ToLowerInvariant(),
                    SizeBytes = Encoding.UTF8.GetByteCount(MmprojContent),
                },
            ],
        };
        manifest.WriteToDirectoryAsync(_manifestDir).GetAwaiter().GetResult();
    }

    private ModelManager CreateManager(ModelManagerOptions? options = null) =>
        new(options ?? new ModelManagerOptions
        {
            LlamaServerPath = _fakeServerPath,
            SeedDir = _seedDir,
            ManifestDir = _manifestDir,
            HttpHandler = new StubHttpHandler(_ => StubHttpHandler.Ok()),
        }, _modelsRoot);

    // -- seed materialization (§6.6 dev path) -------------------------------------------

    [Fact]
    public async Task EnsureModel_SeedDir_CopiesFiles_HashVerifies_WritesManifest()
    {
        var manager = CreateManager();
        var server = manager.GetServer("test-model");

        await server.EnsureModelAsync();

        var modelDir = Path.Combine(_modelsRoot, "test-model");
        Assert.Equal(MainContent, File.ReadAllText(Path.Combine(modelDir, "test-main.gguf")));
        Assert.Equal(MmprojContent, File.ReadAllText(Path.Combine(modelDir, "mmproj-test.gguf")));
        var reloaded = await ModelManifest.LoadFileAsync(Path.Combine(modelDir, ModelManifest.ManifestFileName));
        Assert.Equal("test-model", reloaded.ModelId);

        // The seed itself is untouched (copy, not move).
        Assert.True(File.Exists(Path.Combine(_seedDir, "models", "test-main.gguf")));
    }

    [Fact]
    public async Task EnsureModel_CorruptSeed_ThrowsIntegrity_AndLeavesNoPartialCopy()
    {
        var corruptSeed = Path.Combine(_seedDir, "models", "test-main.gguf");
        File.WriteAllText(corruptSeed, MainContent + "-TAMPERED"); // right prefix, wrong hash

        var manager = CreateManager();
        var server = manager.GetServer("test-model");

        var ex = await Assert.ThrowsAsync<ModelIntegrityException>(() => server.EnsureModelAsync());

        Assert.Contains("SHA256 mismatch", ex.Message);
        Assert.False(File.Exists(Path.Combine(_modelsRoot, "test-model", "test-main.gguf")));
        Assert.Empty(Directory.GetFiles(Path.Combine(_modelsRoot, "test-model"), "*.seedcopy", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task EnsureModel_SecondRun_ShortCircuits_EvenIfSeedTurnsCorrupt()
    {
        var manager = CreateManager();
        var server = manager.GetServer("test-model");
        await server.EnsureModelAsync();

        // The destination exists with the right size → no re-copy, no re-hash (§6.6 idempotence).
        File.WriteAllText(Path.Combine(_seedDir, "models", "test-main.gguf"), "corrupted after first run");

        await server.EnsureModelAsync(); // must not throw

        Assert.Equal(MainContent,
            File.ReadAllText(Path.Combine(_modelsRoot, "test-model", "test-main.gguf")));
    }

    /// <summary>
    /// m3 (review round): the cross-run skip path is hash-based, not size-only. With the
    /// <c>.verified</c> marker missing (e.g. model dir from an older build) and the SEED
    /// corrupt, a fresh manager must still succeed: it hash-verifies the destination ONCE
    /// and rewrites the marker — it must not blindly trust the size, nor blindly re-copy
    /// from the corrupt seed.
    /// </summary>
    [Fact]
    public async Task EnsureModel_MarkerMissing_HashVerifiesOnceAndRewritesMarker()
    {
        var manager = CreateManager();
        await manager.GetServer("test-model").EnsureModelAsync();

        var mainPath = Path.Combine(_modelsRoot, "test-model", "test-main.gguf");
        File.Delete(mainPath + ".verified"); // simulate a pre-marker model dir
        File.WriteAllText(Path.Combine(_seedDir, "models", "test-main.gguf"), "corrupted after first run");

        var freshManager = CreateManager(); // fresh instance → _materialized flag empty
        await freshManager.GetServer("test-model").EnsureModelAsync(); // must not throw

        Assert.Equal(MainContent, File.ReadAllText(mainPath)); // untouched — verified, not re-copied
        Assert.Equal(MainContent.Length, new FileInfo(mainPath).Length);
        Assert.True(File.Exists(mainPath + ".verified")); // marker rewritten for future starts
    }

    /// <summary>
    /// m3 (review round): a same-size tampered destination without a valid marker is
    /// caught by the hash check and re-materialized from the (intact) seed — the old
    /// size-only skip would have kept the corrupt bytes forever.
    /// </summary>
    [Fact]
    public async Task EnsureModel_SameSizeTamperedDestination_IsReMaterialized()
    {
        var manager = CreateManager();
        await manager.GetServer("test-model").EnsureModelAsync();

        var mainPath = Path.Combine(_modelsRoot, "test-model", "test-main.gguf");
        File.WriteAllText(mainPath, new string('X', MainContent.Length)); // same size, wrong bytes
        File.Delete(mainPath + ".verified");

        var freshManager = CreateManager();
        await freshManager.GetServer("test-model").EnsureModelAsync();

        Assert.Equal(MainContent, File.ReadAllText(mainPath)); // repaired from seed
        Assert.True(File.Exists(mainPath + ".verified"));
    }

    // -- spawn shape (§6.6): BuildLlamaArguments end-to-end -------------------------------

    [Fact]
    public async Task EnsureServer_SpawnsLlamaServer_WithExactArgumentShape()
    {
        await using var manager = CreateManager();

        var endpoint = await manager.EnsureServerAsync("test-model");
        var args = (await TestWait.ReadLinesWhenReadyAsync(_argsFile, "fake llama-server to record its arguments")).ToList();

        // -m <gguf> --mmproj <mmproj> --host 127.0.0.1 --port <n> -c 8192 -ngl 0 --api-key-file <0600 path>
        Assert.Equal("-m", args[0]);
        Assert.Equal(Path.Combine(_modelsRoot, "test-model", "test-main.gguf"), args[1]);
        Assert.Equal("--mmproj", args[2]);
        Assert.Equal(Path.Combine(_modelsRoot, "test-model", "mmproj-test.gguf"), args[3]);
        Assert.Equal("--host", args[4]);
        Assert.Equal("127.0.0.1", args[5]);
        Assert.Equal("--port", args[6]);
        var port = int.Parse(args[7]);
        Assert.InRange(port, 1024, 65_534);
        Assert.Equal("-c", args[8]);
        Assert.Equal("8192", args[9]); // §6.6 default context size
        Assert.Equal("-ngl", args[10]);
        Assert.Equal("0", args[11]); // CPU-only on the Linux dev box (§8)
        Assert.Equal("--api-key-file", args[12]); // M3/§9: key via 0600 file, NEVER argv
        var keyFilePath = args[13];
        Assert.EndsWith(".key", keyFilePath, StringComparison.Ordinal);
        Assert.DoesNotContain("--api-key", args); // no bare-argv key form at all

        // Endpoint reflects the same run: loopback base URL, the random key (in memory), the live PID.
        Assert.Equal("test-model", endpoint.ModelId);
        // Uri comparison, not string: Uri.ToString() normalizes to "http://host:port/"
        // (trailing slash) while the spawn argument carries the bare authority.
        Assert.Equal(new Uri($"http://127.0.0.1:{port}"), new Uri(endpoint.BaseUrl));
        Assert.Matches("^[0-9a-f]{64}$", endpoint.ApiKey); // 32 random bytes, in memory only
        Assert.True(manager.IsServerRunning("test-model"));

        // The key file served its purpose (llama-server reads --api-key-file at startup)
        // and the health gate passed → it is gone; the key itself never touched argv.
        Assert.False(File.Exists(keyFilePath));

        var pid = int.Parse(await TestWait.ReadWhenReadyAsync(_pidFile, "fake llama-server PID"));
        Assert.Equal(pid, endpoint.ProcessId);

        // Graceful stop → kill by PID confirmed, nothing left behind.
        await manager.StopServerAsync("test-model");
        await TestWait.UntilAsync(() => TestWait.IsProcessGone(pid), $"pid {pid} to exit after StopServerAsync");
        Assert.False(manager.IsServerRunning("test-model"));
    }

    /// <summary>
    /// The dedicated embedding runtime (§6.6/§6.7): the Nemotron manifest's spawn shape
    /// carries <c>--embedding</c> (dedicated embedding server — never a chat/VLM server)
    /// and NO mmproj; the vision manifest carries neither.
    /// </summary>
    [Fact]
    public void BuildLlamaArguments_EmbeddingManifest_AddsEmbeddingFlag_NoMmproj()
    {
        var args = ModelManager.BuildLlamaArguments(
            ModelCatalog.NemotronEmbed1B, "/models/nemotron-embed-1b", 4321, "/tmp/eva-key.key",
            ModelCatalog.NemotronEmbed1B.ContextSize ?? 8192, 0);

        Assert.Equal("-m", args[0]);
        Assert.EndsWith(Path.Combine("nemotron-embed-1b", "nemotron-3-embed-1b-q4_k_m.gguf"), args[1],
            StringComparison.Ordinal);
        Assert.DoesNotContain("--mmproj", args); // text-only — no projector
        Assert.Contains("--host", args);
        Assert.Contains("--embedding", args);    // dedicated embedding runtime
        Assert.Equal("--embedding", args[^3]);   // … after -ngl, before the key file
        Assert.Equal("--api-key-file", args[^2]);
        Assert.Equal("/tmp/eva-key.key", args[^1]);

        // The vision manifest (not embedding-only) never gets the flag.
        var visionArgs = ModelManager.BuildLlamaArguments(
            ModelCatalog.VisionPsy2_850M, "/models/v", 1, null, 8192, 0);
        Assert.DoesNotContain("--embedding", visionArgs);
    }

    /// <summary>
    /// Gemma 4 E4B-it spawn shape: Q4_K_M + mmproj-F16, -c 16384, GPU ngl from the
    /// machine config, q8_0 KV cache, flash attention and --jinja (AddGemmaE4B.md).
    /// The per-model manifest ngl=0 on VisionPsy2/Nemotron keeps background models on
    /// CPU even when models:ngl is set for the chat LLM.
    /// </summary>
    [Fact]
    public void BuildLlamaArguments_Gemma4E4BIt_AddsQ8KvFlashAttnJinja()
    {
        var args = ModelManager.BuildLlamaArguments(
            ModelCatalog.Gemma4E4BIt, "/models/gemma4-e4b-it", 4321, "/tmp/eva-key.key",
            ModelCatalog.Gemma4E4BIt.ContextSize!.Value, ngl: 99);

        Assert.Equal("-m", args[0]);
        Assert.EndsWith(Path.Combine("gemma4-e4b-it", "gemma-4-E4B-it-Q4_K_M.gguf"), args[1], StringComparison.Ordinal);
        Assert.Equal("--mmproj", args[2]);
        Assert.EndsWith(Path.Combine("gemma4-e4b-it", "mmproj-F16.gguf"), args[3], StringComparison.Ordinal);
        Assert.Equal("-c", args[8]);
        Assert.Equal("16384", args[9]);
        Assert.Equal("-ngl", args[10]);
        Assert.Equal("99", args[11]);
        Assert.Equal("--flash-attn", args[12]);
        Assert.Equal("on", args[13]);
        Assert.Equal("--cache-type-k", args[14]);
        Assert.Equal("q8_0", args[15]);
        Assert.Equal("--cache-type-v", args[16]);
        Assert.Equal("q8_0", args[17]);
        Assert.Equal("--jinja", args[18]);
        Assert.Equal("--api-key-file", args[19]);
        Assert.Equal("/tmp/eva-key.key", args[20]);
        Assert.DoesNotContain("--embedding", args);
    }

    [Fact]
    public void BuildLlamaArguments_NglAuto_OmitsNglFlag()
    {
        var args = ModelManager.BuildLlamaArguments(
            ModelCatalog.Gemma4E4BIt, "/models/gemma4-e4b-it", 4321, null,
            ModelCatalog.Gemma4E4BIt.ContextSize!.Value, ngl: -1);

        Assert.DoesNotContain("-ngl", args); // llama-server --fit chooses the offload
        Assert.Contains("--jinja", args);
    }

    /// <summary>
    /// The manifest's own ngl wins over the shared models:ngl (VisionPsy2 pinned 0
    /// while the chat LLM gets the GPU setting).
    /// </summary>
    [Fact]
    public void ResolveEffectiveNgl_ManifestOverrideWinsOverGlobal()
    {
        Assert.Equal(0, ModelManager.ResolveEffectiveNgl(ModelCatalog.VisionPsy2_850M, 99));
        Assert.Equal(0, ModelManager.ResolveEffectiveNgl(ModelCatalog.NemotronEmbed1B, 99));
        Assert.Equal(99, ModelManager.ResolveEffectiveNgl(ModelCatalog.Gemma4E4BIt, 99));
        Assert.Equal(-1, ModelManager.ResolveEffectiveNgl(ModelCatalog.Gemma4E4BIt, -1));
    }

    /// <summary>
    /// M3/§9: while the health gate is still open, the key file exists with 0600
    /// (owner-only) permissions and its content IS the run's API key; once the gate
    /// passes, EnsureRunningAsync deletes it.
    /// </summary>
    [Fact]
    public async Task EnsureServer_ApiKeyFile_0600_ContentIsApiKey_DeletedAfterHealthGate()
    {
        using var keyFileSeen = new SemaphoreSlim(0, 1);
        var handler = new CapturingHealthHandler(async ct =>
        {
            // Hold the probe until the test has inspected the key file mid-startup.
            await keyFileSeen.WaitAsync(TimeSpan.FromSeconds(10), ct);
        });

        await using var manager = new ModelManager(new ModelManagerOptions
        {
            LlamaServerPath = _fakeServerPath,
            SeedDir = _seedDir,
            ManifestDir = _manifestDir,
            HttpHandler = handler,
        }, _modelsRoot);

        var ensureTask = manager.EnsureServerAsync("test-model");

        var args = (await TestWait.ReadLinesWhenReadyAsync(_argsFile, "fake llama-server to record its arguments")).ToList();
        var keyFilePath = args[args.IndexOf("--api-key-file") + 1];

        var capturedKey = await TestWait.ReadWhenReadyAsync(keyFilePath, "API key file to appear");
        if (!OperatingSystem.IsWindows())
        {
            // 0600 on Unix (§9): owner read+write only — no group/other bits at all.
            var mode = File.GetUnixFileMode(keyFilePath);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
        }
        keyFileSeen.Release();

        var endpoint = await ensureTask;

        Assert.Equal(capturedKey, endpoint.ApiKey); // the file held exactly the run's key
        Assert.Matches("^[0-9a-f]{64}$", capturedKey);
        Assert.False(File.Exists(keyFilePath)); // deleted once the health gate passed
    }

    [Fact]
    public async Task EnsureServer_AfterStop_Restarts_WithFreshPortAndFreshApiKey()
    {
        await using var manager = CreateManager();

        var first = await manager.EnsureServerAsync("test-model");
        await TestWait.ReadWhenReadyAsync(_argsFile, "first run arguments");
        await manager.StopServerAsync("test-model");
        File.Delete(_argsFile);
        File.Delete(_pidFile);

        var second = await manager.EnsureServerAsync("test-model");
        var secondArgs = await TestWait.ReadLinesWhenReadyAsync(_argsFile, "second run arguments");

        Assert.NotEqual(first.BaseUrl, second.BaseUrl); // dynamic port per allocation
        Assert.NotEqual(first.ApiKey, second.ApiKey);   // random key per start (§9)

        var args = secondArgs.ToList();
        Assert.Contains("-ngl", args); // still CPU-only after restart
        var nglIndex = args.IndexOf("-ngl");
        Assert.Equal("0", args[nglIndex + 1]);
        Assert.Equal(new Uri(second.BaseUrl), new Uri($"http://127.0.0.1:{args[args.IndexOf("--port") + 1]}"));

        var pid = int.Parse(await TestWait.ReadWhenReadyAsync(_pidFile, "fake llama-server PID"));
        await manager.StopServerAsync("test-model");
        await TestWait.UntilAsync(() => TestWait.IsProcessGone(pid), $"pid {pid} to exit");
    }

    [Fact]
    public async Task GetServer_UnknownModelId_Throws()
    {
        await using var manager = CreateManager();
        Assert.Throws<ModelNotFoundException>(() => manager.GetServer("does-not-exist"));
    }

    [Fact]
    public async Task GetServer_LlamaServerUnresolvable_FailsWithActionableMessage()
    {
        await using var manager = new ModelManager(new ModelManagerOptions
        {
            ManifestDir = _manifestDir,
            SeedDir = _seedDir,
            // no LlamaServerPath, no seed binary → must fail with guidance, not silently
        }, _modelsRoot);

        // PATH may or may not carry a real llama-server on a given machine; only assert
        // the contract when it does not.
        if (ProcessPathResolverProbe.IsOnPath("llama-server"))
            return;

        var ex = Assert.Throws<InvalidOperationException>(() => manager.GetServer("test-model"));
        Assert.Contains("llama-server not found", ex.Message);
        Assert.Contains("models:llamaServerPath", ex.Message);
    }

    private static class ProcessPathResolverProbe
    {
        public static bool IsOnPath(string command) =>
            (Environment.GetEnvironmentVariable("PATH") ?? "")
                .Split(Path.PathSeparator)
                .Select(dir => Path.Combine(dir, command))
                .Any(File.Exists);
    }

    /// <summary>
    /// Health probe that holds its answer until a gate is released — keeps the startup
    /// window open so a test can inspect the per-run API key file BEFORE the health
    /// gate passes (and its deletion afterwards).
    /// </summary>
    private sealed class CapturingHealthHandler(Func<CancellationToken, Task> holdUntil) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await holdUntil(cancellationToken);
            return StubHttpHandler.Ok();
        }
    }
}
