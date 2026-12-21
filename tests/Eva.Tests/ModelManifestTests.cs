using System.Security.Cryptography;
using System.Text;
using Eva.Backend.Services.Models;

namespace Eva.Tests;

/// <summary>
/// <see cref="ModelManifest"/> parsing/validation + SHA256 helpers (§6.6/§9: manifest is
/// the source of truth for downloads; every download is hash-verified). Fully offline.
/// </summary>
public sealed class ModelManifestTests : IDisposable
{
    private readonly TempDirectory _dir = new("eva-manifest");

    public void Dispose() => _dir.Dispose();

    private const string HashA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string HashB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    private const string ValidManifestJson = """
    {
      "modelId": "test-model",
      "displayName": "Test Model",
      "files": [
        {
          "fileName": "main.gguf",
          "url": "https://example.invalid/main.gguf",
          "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
          "sizeBytes": 1024
        },
        {
          "fileName": "mmproj-test.gguf",
          "url": "https://example.invalid/mmproj.gguf",
          "sha256": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
          "sizeBytes": 512
        }
      ]
    }
    """;

    private static ModelFileEntry Entry(byte[] content, string fileName = "model.gguf") => new()
    {
        FileName = fileName,
        Url = "https://example.invalid/model.gguf",
        Sha256 = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant(),
        SizeBytes = content.Length,
    };

    // -- parsing -------------------------------------------------------------------

    [Fact]
    public void Parse_ValidManifest_ProducesExpectedShape()
    {
        var manifest = ModelManifest.Parse(ValidManifestJson);

        Assert.Equal("test-model", manifest.ModelId);
        Assert.Equal("Test Model", manifest.DisplayName);
        Assert.Equal(2, manifest.Files.Count);
        Assert.Equal("main.gguf", manifest.MainFile.FileName);
        Assert.Equal(1024, manifest.MainFile.SizeBytes);
        Assert.Equal("mmproj-test.gguf", manifest.MmprojFile!.FileName);
        Assert.Equal(HashB, manifest.MmprojFile.Sha256);
    }

    [Fact]
    public void Parse_MainFile_IsFirstNonMmprojEntry()
    {
        // MainFile must skip mmproj-* entries even when they are listed first.
        var json = """
        {
          "modelId": "m",
          "displayName": "M",
          "files": [
            { "fileName": "mmproj-a.gguf", "url": "https://x.invalid/a", "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "sizeBytes": 1 },
            { "fileName": "model-a.gguf", "url": "https://x.invalid/b", "sha256": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", "sizeBytes": 2 }
          ]
        }
        """;
        var manifest = ModelManifest.Parse(json);
        Assert.Equal("model-a.gguf", manifest.MainFile.FileName);
    }

    [Fact]
    public void Parse_MainFile_OnlyMmprojEntries_Throws()
    {
        var manifest = new ModelManifest
        {
            ModelId = "m",
            DisplayName = "M",
            Files = [new ModelFileEntry
            {
                FileName = "mmproj-only.gguf",
                Url = "https://x.invalid/a",
                Sha256 = HashA,
                SizeBytes = 1,
            }],
        };
        Assert.NotNull(manifest.MmprojFile); // mmproj is found…
        Assert.Throws<InvalidOperationException>(() => manifest.MainFile); // …but there is no primary file
    }

    [Fact]
    public void Parse_InvalidJson_Throws_InvalidOperationException()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => ModelManifest.Parse("{ not json"));
        Assert.Contains("Invalid manifest JSON", ex.Message);
    }

    [Fact]
    public void Parse_MissingRequiredField_Throws()
    {
        // Missing sha256 → required-property violation, surfaced as InvalidOperationException.
        var json = """
        {
          "modelId": "m",
          "displayName": "M",
          "files": [
            { "fileName": "a.gguf", "url": "https://x.invalid/a", "sizeBytes": 1 }
          ]
        }
        """;
        Assert.Throws<InvalidOperationException>(() => ModelManifest.Parse(json));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("../evil")]
    [InlineData("a/b")]
    [InlineData("a\\\\b")] // JSON-escaped backslash → parsed modelId contains '\'
    public void Parse_UnsafeOrEmptyModelId_Throws(string modelId)
    {
        var json = $$"""
        {
          "modelId": "{{modelId}}",
          "displayName": "M",
          "files": [
            { "fileName": "a.gguf", "url": "https://x.invalid/a", "sha256": "{{HashA}}", "sizeBytes": 1 }
          ]
        }
        """;
        var ex = Assert.Throws<InvalidOperationException>(() => ModelManifest.Parse(json));
        Assert.Contains("safe directory name", ex.Message);
    }

    [Fact]
    public void Parse_NoFiles_Throws()
    {
        var json = """{"modelId":"m","displayName":"M","files":[]}""";
        var ex = Assert.Throws<InvalidOperationException>(() => ModelManifest.Parse(json));
        Assert.Contains("declares no files", ex.Message);
    }

    [Theory]
    [InlineData("""{ "fileName": "sub/a.gguf", "url": "https://x.invalid/a", "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "sizeBytes": 1 }""", "invalid fileName")]
    [InlineData("""{ "fileName": "../a.gguf", "url": "https://x.invalid/a", "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "sizeBytes": 1 }""", "invalid fileName")]
    [InlineData("""{ "fileName": "a.gguf", "url": "ftp://x.invalid/a", "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "sizeBytes": 1 }""", "non-http(s) URL")]
    [InlineData("""{ "fileName": "a.gguf", "url": "not-a-url", "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "sizeBytes": 1 }""", "non-http(s) URL")]
    [InlineData("""{ "fileName": "a.gguf", "url": "https://x.invalid/a", "sha256": "short", "sizeBytes": 1 }""", "invalid SHA256")]
    [InlineData("""{ "fileName": "a.gguf", "url": "https://x.invalid/a", "sha256": "zzzzbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", "sizeBytes": 1 }""", "invalid SHA256")]
    [InlineData("""{ "fileName": "a.gguf", "url": "https://x.invalid/a", "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "sizeBytes": 0 }""", "non-positive size")]
    [InlineData("""{ "fileName": "a.gguf", "url": "https://x.invalid/a", "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "sizeBytes": -5 }""", "non-positive size")]
    public void Parse_InvalidFileEntry_Throws(string fileJson, string expectedMessagePart)
    {
        var json = $$"""
        {
          "modelId": "m",
          "displayName": "M",
          "files": [ {{fileJson}} ]
        }
        """;
        var ex = Assert.Throws<InvalidOperationException>(() => ModelManifest.Parse(json));
        Assert.Contains(expectedMessagePart, ex.Message);
    }

    [Fact]
    public void Parse_DuplicateFileName_Throws()
    {
        var json = """
        {
          "modelId": "m",
          "displayName": "M",
          "files": [
            { "fileName": "a.gguf", "url": "https://x.invalid/a", "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "sizeBytes": 1 },
            { "fileName": "A.GGUF", "url": "https://x.invalid/b", "sha256": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", "sizeBytes": 2 }
          ]
        }
        """;
        var ex = Assert.Throws<InvalidOperationException>(() => ModelManifest.Parse(json));
        Assert.Contains("duplicate fileName", ex.Message);
    }

    // -- hash helpers ----------------------------------------------------------------

    [Fact]
    public async Task ComputeSha256Async_MatchesKnownHash_LowerCaseHex()
    {
        var path = _dir.Combine("blob.bin");
        var content = Encoding.UTF8.GetBytes("eva manifest hash test");
        await File.WriteAllBytesAsync(path, content);

        var hash = await ModelManifest.ComputeSha256Async(path);

        Assert.Equal(Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant(), hash);
        Assert.Matches("^[0-9a-f]{64}$", hash);
    }

    [Fact]
    public async Task VerifySha256Async_MatchingFile_Passes_CaseInsensitive()
    {
        var path = _dir.Combine("blob.bin");
        var content = new byte[] { 1, 2, 3, 4, 5 };
        await File.WriteAllBytesAsync(path, content);
        var expected = Convert.ToHexString(SHA256.HashData(content)); // upper-case on purpose

        await ModelManifest.VerifySha256Async(path, expected); // must not throw
    }

    [Fact]
    public async Task VerifySha256Async_TamperedFile_ThrowsModelIntegrityException()
    {
        var path = _dir.Combine("model.gguf");
        await File.WriteAllBytesAsync(path, new byte[] { 1, 2, 3 });
        var wrongHash = Convert.ToHexString(SHA256.HashData(new byte[] { 9, 9, 9 }));

        var ex = await Assert.ThrowsAsync<ModelIntegrityException>(
            () => ModelManifest.VerifySha256Async(path, wrongHash));

        Assert.Equal("model.gguf", ex.FileName);
        Assert.Contains("SHA256 mismatch", ex.Message);
        Assert.Contains(wrongHash.ToLowerInvariant(), ex.Message);
    }

    // -- round trip --------------------------------------------------------------------

    [Fact]
    public async Task WriteToDirectoryAsync_WritesManifest_ReloadsIdentically()
    {
        var manifest = ModelManifest.Parse(ValidManifestJson);
        var dir = _dir.Combine("model-dir");

        await manifest.WriteToDirectoryAsync(dir);

        var reloaded = await ModelManifest.LoadFileAsync(Path.Combine(dir, ModelManifest.ManifestFileName));
        Assert.Equal(manifest.ModelId, reloaded.ModelId);
        Assert.Equal(manifest.Files.Count, reloaded.Files.Count);
        Assert.Equal(manifest.MainFile.FileName, reloaded.MainFile.FileName);
        Assert.Equal(manifest.MainFile.Sha256, reloaded.MainFile.Sha256);
        Assert.Equal(manifest.MainFile.SizeBytes, reloaded.MainFile.SizeBytes);
    }
}
