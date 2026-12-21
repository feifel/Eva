using Eva.Backend.Services.Models;

namespace Eva.Tests;

/// <summary>
/// <see cref="ModelCatalog"/> (§6.6): the built-in resident VisionPsy2 manifest plus
/// user manifests from <c>models:manifestDir</c> — invalid ones are skipped, never fatal.
/// </summary>
public sealed class ModelCatalogTests : IDisposable
{
    private readonly TempDirectory _dir = new("eva-catalog");

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void BuiltIn_VisionPsy2_850M_IsKnown()
    {
        var catalog = new ModelCatalog();

        Assert.Contains(ModelCatalog.VisionPsy2_850MId, catalog.ModelIds);
        var manifest = catalog.Find(ModelCatalog.VisionPsy2_850MId);
        Assert.Equal("VisionPsy2-850M-q4_k_m-imat.gguf", manifest.MainFile.FileName);
        Assert.Equal("mmproj-VisionPsy2-850M-q8.gguf", manifest.MmprojFile!.FileName);
        Assert.All(manifest.Files, f =>
        {
            Assert.Equal(64, f.Sha256.Length);
            Assert.True(f.SizeBytes > 0);
        });
    }

    [Fact]
    public void Find_IsCaseInsensitive()
    {
        var catalog = new ModelCatalog();
        Assert.Equal(ModelCatalog.VisionPsy2_850MId, catalog.Find("VISIONPSY2-850M").ModelId);
    }

    [Fact]
    public void Find_UnknownId_ThrowsModelNotFoundException_ListingKnown()
    {
        var catalog = new ModelCatalog();

        var ex = Assert.Throws<ModelNotFoundException>(() => catalog.Find("no-such-model"));

        Assert.Equal("no-such-model", ex.ModelId);
        Assert.Contains(ModelCatalog.VisionPsy2_850MId, ex.Message);
    }

    [Fact]
    public void ManifestDir_LoadsValidManifests_SkipsInvalidOnes()
    {
        var manifestDir = _dir.Combine("manifests");
        Directory.CreateDirectory(manifestDir);
        File.WriteAllText(Path.Combine(manifestDir, "valid.json"), """
        {
          "modelId": "extra-model",
          "displayName": "Extra",
          "files": [
            { "fileName": "extra.gguf", "url": "https://x.invalid/e", "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "sizeBytes": 10 }
          ]
        }
        """);
        File.WriteAllText(Path.Combine(manifestDir, "broken.json"), "{ not json");
        File.WriteAllText(Path.Combine(manifestDir, "unsafe.json"), """{"modelId":"../evil","displayName":"E","files":[]}""");

        var catalog = new ModelCatalog(manifestDir); // must not throw on the invalid ones

        Assert.Contains("extra-model", catalog.ModelIds);
        Assert.Contains(ModelCatalog.VisionPsy2_850MId, catalog.ModelIds);
        Assert.Equal("extra.gguf", catalog.Find("extra-model").MainFile.FileName);
    }

    [Fact]
    public void ManifestDir_Missing_IsHarmless()
    {
        var catalog = new ModelCatalog(_dir.Combine("does-not-exist"));
        Assert.Contains(ModelCatalog.VisionPsy2_850MId, catalog.ModelIds);
    }
}
