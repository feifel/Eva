using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Broker;
using Microsoft.Identity.Client.Extensions.Msal;

namespace Eva.Backend.Services.M365;

/// <summary>Sign-in missing or the tenant has not consented. The message is safe to show.</summary>
public sealed class M365AuthException(string message, bool consentRequired = false) : Exception(message)
{
    public bool ConsentRequired { get; } = consentRequired;
}

public sealed record M365Account(string UserId, string Name);

/// <summary>Delegated Entra ID tokens. Implementations never log or expose them elsewhere.</summary>
public interface IM365Auth
{
    /// <summary>False where no encrypted token cache exists (everything but Windows).</summary>
    bool Supported { get; }

    Task<M365Account?> GetAccountAsync(CancellationToken ct = default);

    /// <summary>Silent only (cache / refresh token); never opens a window.</summary>
    Task<string> GetTokenAsync(IReadOnlyList<string> scopes, CancellationToken ct = default);

    /// <summary>Interactive, user-initiated: Windows broker, else the system browser.</summary>
    Task SignInAsync(IReadOnlyList<string> scopes, CancellationToken ct = default);

    Task SignOutAsync(CancellationToken ct = default);

    /// <summary>Graph's HTTP status for a call made with <paramref name="token"/>.</summary>
    void ReportStatus(string token, int status) { }

    /// <summary>Grows when the token is replaced; answers for an older one are not recorded.</summary>
    int Generation => 0;
}

/// <summary>
/// MSAL public client. The token cache is DPAPI-encrypted
/// (Microsoft.Identity.Client.Extensions.Msal); there is no plaintext fallback, so
/// platforms other than Windows are unsupported. MSAL logging stays off.
/// </summary>
public sealed class MsalM365Auth(M365Options options, string dataDir, ILogger logger) : IM365Auth
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IPublicClientApplication? _app;

    public bool Supported => OperatingSystem.IsWindows();

    public async Task<M365Account?> GetAccountAsync(CancellationToken ct = default)
    {
        if (!Supported || !options.Enabled || !options.Configured)
            return null;
        var app = await GetAppAsync(ct).ConfigureAwait(false);
        var account = (await app.GetAccountsAsync().ConfigureAwait(false)).FirstOrDefault();
        return account is null
            ? null
            : new M365Account(account.HomeAccountId?.ObjectId ?? "", account.Username);
    }

    public async Task<string> GetTokenAsync(IReadOnlyList<string> scopes, CancellationToken ct = default)
    {
        var app = await GetAppAsync(ct).ConfigureAwait(false);
        var account = (await app.GetAccountsAsync().ConfigureAwait(false)).FirstOrDefault()
            ?? throw new M365AuthException("Not signed in to Microsoft 365.");
        try
        {
            return (await app.AcquireTokenSilent(scopes, account).ExecuteAsync(ct).ConfigureAwait(false)).AccessToken;
        }
        catch (MsalException ex)
        {
            throw Describe(ex, ex is MsalUiRequiredException
                ? "Microsoft 365 needs a new sign-in or consent."
                : "Microsoft 365 token request failed.");
        }
    }

    public async Task SignInAsync(IReadOnlyList<string> scopes, CancellationToken ct = default)
    {
        var app = await GetAppAsync(ct).ConfigureAwait(false);
        try
        {
            await app.AcquireTokenInteractive(scopes)
                .WithUseEmbeddedWebView(false)
                .WithPrompt(Prompt.SelectAccount)
                .ExecuteAsync(ct).ConfigureAwait(false);
        }
        catch (MsalException ex)
        {
            throw Describe(ex, "Microsoft 365 sign-in failed or was cancelled.");
        }
    }

    public async Task SignOutAsync(CancellationToken ct = default)
    {
        if (!Supported || !options.Configured)
            return;
        var app = await GetAppAsync(ct).ConfigureAwait(false);
        foreach (var account in await app.GetAccountsAsync().ConfigureAwait(false))
            await app.RemoveAsync(account).ConfigureAwait(false);
    }

    /// <summary>Error code only — MSAL messages may carry account and tenant details.</summary>
    internal M365AuthException Describe(MsalException ex, string message)
    {
        var consent = IsConsentError(ex.Message) || ex.ErrorCode == "consent_required";
        logger.LogWarning("Microsoft 365 token request failed ({Code})", ex.ErrorCode);
        return new M365AuthException(
            consent ? "Admin consent is required for Eva's Microsoft 365 permissions." : $"{message} ({ex.ErrorCode})",
            consent);
    }

    internal static bool IsConsentError(string message) =>
        message.Contains("AADSTS65001", StringComparison.Ordinal) ||
        message.Contains("AADSTS65004", StringComparison.Ordinal) ||
        message.Contains("AADSTS90094", StringComparison.Ordinal);

    private async Task<IPublicClientApplication> GetAppAsync(CancellationToken ct)
    {
        if (!Supported)
            throw new M365AuthException("Microsoft 365 sign-in is only available on Windows.");
        if (!options.Enabled || !options.Configured)
            throw new M365AuthException("Microsoft 365 is not configured (m365:enabled, tenantId, clientId).");

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_app is not null)
                return _app;

            var builder = PublicClientApplicationBuilder.Create(options.ClientId)
                .WithAuthority(AzureCloudInstance.AzurePublic, options.TenantId)
                .WithRedirectUri("http://localhost");
            if (options.Broker)
                builder = builder
                    .WithParentActivityOrWindow(() => GetForegroundWindow())
                    .WithBroker(new BrokerOptions(BrokerOptions.OperatingSystems.Windows) { Title = "Eva" });
            var app = builder.Build();

            var cache = new StorageCreationPropertiesBuilder("m365.tokens.bin", dataDir).Build();
            var helper = await MsalCacheHelper.CreateAsync(cache).ConfigureAwait(false);
            helper.VerifyPersistence();
            helper.RegisterCache(app.UserTokenCache);
            return _app = app;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The broker dialog's parent: the window the user just clicked "Sign in" in.</summary>
    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();
}
