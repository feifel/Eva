using Eva.Backend.Services.Models;
using Microsoft.Extensions.Configuration;

namespace Eva.Tests;

/// <summary>
/// Config/env plumbing for the model manager (§6.9 + the <c>EVA_MODELS_SEED_DIR</c>
/// override) and the llama-server binary resolution order
/// (config → PATH → <c>&lt;seedDir&gt;/bin/llama/llama-server</c>).
/// Rewrites process-global env → must stay in the non-parallel <c>SerialEnv</c> collection.
/// </summary>
[Collection("SerialEnv")]
public sealed class ModelManagerEnvTests : IDisposable
{
    private readonly TempDirectory _dir = new("eva-modelenv");
    private string? _savedPath;
    private string? _savedSeedEnv;
    private bool _touchedPath;
    private bool _touchedSeedEnv;

    public void Dispose()
    {
        // Always restore — even back to null: a null sentinel cannot distinguish
        // "originally unset" from "never touched", and a leaked EVA_MODELS_SEED_DIR
        // would break Bind_Defaults_MatchSpec66 (and any later test).
        if (_touchedPath) Environment.SetEnvironmentVariable("PATH", _savedPath);
        if (_touchedSeedEnv) Environment.SetEnvironmentVariable("EVA_MODELS_SEED_DIR", _savedSeedEnv);
        _dir.Dispose();
    }

    private void SetPath(string dir)
    {
        if (!_touchedPath)
        {
            _savedPath = Environment.GetEnvironmentVariable("PATH");
            _touchedPath = true;
        }
        Environment.SetEnvironmentVariable("PATH", dir);
    }

    private void SetSeedEnv(string? value)
    {
        if (!_touchedSeedEnv)
        {
            _savedSeedEnv = Environment.GetEnvironmentVariable("EVA_MODELS_SEED_DIR");
            _touchedSeedEnv = true;
        }
        Environment.SetEnvironmentVariable("EVA_MODELS_SEED_DIR", value);
    }

    private static IConfiguration Config(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => v.Value)).Build();

    private static string MakeExecutable(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (OperatingSystem.IsWindows())
            path += ".exe"; // executability is the extension; the content is never run
        File.WriteAllText(path, "#!/bin/sh\nexit 0\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    // -- ModelManagerOptions.Bind --------------------------------------------------------

    [Fact]
    public void Bind_SeedDir_FallsBackToEnvOverride()
    {
        SetSeedEnv(_dir.Root);

        var options = ModelManagerOptions.Bind(Config());

        Assert.Equal(_dir.Root, options.SeedDir);
    }

    [Fact]
    public void Bind_SeedDir_ConfigSectionWinsOverEnv()
    {
        SetSeedEnv(_dir.Combine("from-env"));
        var configured = _dir.Combine("from-config");

        var options = ModelManagerOptions.Bind(Config(("models:seedDir", configured)));

        Assert.Equal(configured, options.SeedDir);
    }

    [Fact]
    public void Bind_SeedDir_TildeIsExpanded()
    {
        var options = ModelManagerOptions.Bind(Config(("models:seedDir", "~/eva-seed-test")));

        Assert.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), options.SeedDir);
        Assert.EndsWith(Path.Combine("eva-seed-test"), options.SeedDir);
    }

    [Fact]
    public void Bind_NumericSettings_WithInvariantParsing()
    {
        var options = ModelManagerOptions.Bind(Config(
            ("models:contextSize", "4096"),
            ("models:ngl", "3"),
            ("models:healthTimeoutSeconds", "12.5"),
            ("models:gracefulStopTimeoutSeconds", "2")));

        Assert.Equal(4096, options.ContextSize);
        Assert.Equal(3, options.Ngl);
        Assert.Equal(TimeSpan.FromSeconds(12.5), options.HealthTimeout);
        Assert.Equal(TimeSpan.FromSeconds(2), options.GracefulStopTimeout);
    }

    [Fact]
    public void Bind_Defaults_MatchSpec66()
    {
        var options = ModelManagerOptions.Bind(Config());

        Assert.Equal(8192, options.ContextSize); // §6.6 -c 8192
        Assert.Equal(0, options.Ngl);            // §8 CPU-only on the Linux dev box
        Assert.Null(options.SeedDir);
        Assert.Null(options.LlamaServerPath);
    }

    [Fact]
    public void Bind_InvalidNumbers_FallBackToDefaults()
    {
        var options = ModelManagerOptions.Bind(Config(
            ("models:contextSize", "not-a-number"),
            ("models:ngl", "-5")));

        Assert.Equal(8192, options.ContextSize);
        Assert.Equal(0, options.Ngl);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("auto")]
    [InlineData("AUTO")]
    public void Bind_NglAuto_MapsToMinusOne_LetLlamaServerFitChoose(string value)
    {
        var options = ModelManagerOptions.Bind(Config(("models:ngl", value)));

        Assert.Equal(-1, options.Ngl); // -ngl omitted at spawn → llama-server --fit decides
    }

    // -- LlamaServerPathResolver: config → PATH → seedDir ----------------------------------

    [Fact]
    public void Resolve_ConfiguredExecutablePath_Wins()
    {
        var configured = MakeExecutable(_dir.Combine("custom", "llama-server"));

        var resolved = LlamaServerPathResolver.Resolve(configured, seedDir: null);

        Assert.Equal(configured, resolved);
    }

    [Fact]
    public void Resolve_NonExecutableConfiguredPath_FallsThrough()
    {
        var configured = _dir.Combine("custom", "llama-server");
        Directory.CreateDirectory(Path.GetDirectoryName(configured)!); // WriteAllText does not create dirs
        File.WriteAllText(configured, "not executable"); // no +x
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(configured, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        var seedDir = _dir.Combine("seed");
        var seedBinary = MakeExecutable(Path.Combine(seedDir, "bin", "llama", "llama-server"));

        var resolved = LlamaServerPathResolver.Resolve(configured, seedDir);

        Assert.Equal(seedBinary, resolved);
    }

    [Fact]
    public void Resolve_FindsLlamaServerOnPath()
    {
        var pathDir = _dir.Combine("path-bin");
        var onPath = MakeExecutable(Path.Combine(pathDir, "llama-server"));
        SetPath(pathDir);

        var resolved = LlamaServerPathResolver.Resolve(configuredPath: null, seedDir: null);

        Assert.Equal(onPath, resolved);
    }

    [Fact]
    public void Resolve_SkipsNonExecutablePathEntry_ThenUsesSeedDir()
    {
        var pathDir = _dir.Combine("path-bin2");
        Directory.CreateDirectory(pathDir);
        var nonExecutable = Path.Combine(pathDir, "llama-server");
        File.WriteAllText(nonExecutable, "#!/bin/sh\nexit 0\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(nonExecutable, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        SetPath(pathDir);

        var seedDir = _dir.Combine("seed2");
        var seedBinary = MakeExecutable(Path.Combine(seedDir, "bin", "llama", "llama-server"));

        var resolved = LlamaServerPathResolver.Resolve(configuredPath: null, seedDir);

        Assert.Equal(seedBinary, resolved);
    }

    [Fact]
    public void Resolve_NothingAvailable_ReturnsNull()
    {
        SetPath(_dir.Combine("empty-bin")); // PATH with no llama-server at all

        var resolved = LlamaServerPathResolver.Resolve(configuredPath: null, seedDir: _dir.Root);

        Assert.Null(resolved); // surfaces lazily at spawn time, never at startup
    }
}
