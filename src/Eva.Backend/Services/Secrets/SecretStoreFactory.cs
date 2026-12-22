using Eva.Backend.Abstractions;
using Microsoft.Extensions.Logging;

namespace Eva.Backend.Services.Secrets;

/// <summary>OS-selected <see cref="ISecretStore"/>: Credential Manager on Windows; elsewhere
/// no store, so keys keep coming from the environment / user config.</summary>
public static class SecretStoreFactory
{
    public static ISecretStore Create(ILoggerFactory loggerFactory) =>
        OperatingSystem.IsWindows()
            ? new WindowsCredentialSecretStore(loggerFactory.CreateLogger<WindowsCredentialSecretStore>())
            : new NullSecretStore();
}

/// <summary>Platforms without a credential-store implementation.</summary>
public sealed class NullSecretStore : ISecretStore
{
    public string? TryRead(string name) => null;
}
