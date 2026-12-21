using Microsoft.AspNetCore.Mvc.Testing;

namespace Eva.Tests;

/// <summary>
/// Shared, hermetic host fixture for every test class that drives the real API
/// (WebApplicationFactory&lt;Program&gt;). All EVA_* paths point at one temporary
/// directory so tests never touch the real user config/data/vault.
///
/// Classes using this fixture MUST declare <c>[Collection("eva-api")]</c> — the
/// factory sets process-global environment variables at construction, so only one
/// host (and one set of EVA_* variables) may exist at a time.
/// </summary>
public sealed class EvaApiFactory : WebApplicationFactory<Program>
{
    public string Root { get; } =
        Path.Combine(Path.GetTempPath(), $"eva-api-test-{Guid.NewGuid():N}");

    public EvaApiFactory()
    {
        Directory.CreateDirectory(Root);
        Environment.SetEnvironmentVariable("EVA_CONFIG_DIR", Path.Combine(Root, "config"));
        Environment.SetEnvironmentVariable("EVA_DATA_DIR", Path.Combine(Root, "data"));
        Environment.SetEnvironmentVariable("EVA_VAULT_DIR", Path.Combine(Root, "vault"));
        Environment.SetEnvironmentVariable("EVA_PORT", "5080");
    }

    public override ValueTask DisposeAsync()
    {
        foreach (var key in new[] { "EVA_CONFIG_DIR", "EVA_DATA_DIR", "EVA_VAULT_DIR", "EVA_PORT" })
            Environment.SetEnvironmentVariable(key, null);
        try { Directory.Delete(Root, true); } catch (IOException) { }
        return base.DisposeAsync();
    }
}

[CollectionDefinition("eva-api")]
public sealed class EvaApiCollection : ICollectionFixture<EvaApiFactory> { }
