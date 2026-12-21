using Eva.Backend.Abstractions;
using Eva.Backend.Api;
using Eva.Backend.Services.Chat;
using Eva.Backend.Services.Counters;
using Eva.Backend.Services.Llm;
using Eva.Backend.Services.State;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Storage.Vault;
using Eva.Web.Components;
using Microsoft.AspNetCore.Hosting.StaticWebAssets;
using Serilog;
using Serilog.Events;

Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .Enrich.FromLogContext()
    .WriteTo.Console()
    .CreateBootstrapLogger();

try
{
    var paths = EvaPaths.Resolve();

    // `vaultPath` in the user config.json overrides the default vault location (§6.9/§6.7);
    // EVA_VAULT_DIR (env) still wins — it is the hermetic/test override. `~` is expanded.
    var userConfig = SettingsService.TryReadUserConfig(paths.UserConfigPath);
    if (userConfig.TryGetValue("vaultPath", out var vaultPathValue) &&
        !string.IsNullOrWhiteSpace(vaultPathValue) &&
        Environment.GetEnvironmentVariable("EVA_VAULT_DIR") is null)
    {
        paths = paths with { VaultDir = EvaPaths.ExpandUserPath(vaultPathValue) };
    }

    var builder = WebApplication.CreateBuilder(args);

    builder.Host.UseSerilog((context, services, configuration) => configuration
        .MinimumLevel.Information()
        .Enrich.FromLogContext()
        .WriteTo.Console()
        .WriteTo.File(
            Path.Combine(paths.LogDir, "eva-.log"),
            rollingInterval: RollingInterval.Day,
            retainedFileCountLimit: 14,
            restrictedToMinimumLevel: LogEventLevel.Information));

    // -- Config layering (§6.9), precedence (highest first):
    //    EVA_PORT env  >  user config.json  >  appsettings.json defaults.
    //    The generic PORT env var is deliberately NOT consulted (must not hijack us).
    builder.Configuration
        .SetBasePath(AppContext.BaseDirectory)
        .AddJsonFile("appsettings.json", optional: true, reloadOnChange: false)
        .AddJsonFile(paths.UserConfigPath, optional: true, reloadOnChange: false);

    var port = paths.Port; // EVA_PORT env, else default 5080
    if (int.TryParse(userConfig.GetValueOrDefault("port"), out var configuredPort) &&
        configuredPort is > 0 and <= 65535)
    {
        port = configuredPort;
    }

    // Bind to 127.0.0.1 ONLY (§9 security).
    builder.WebHost.UseUrls($"http://127.0.0.1:{port}");

    // -- Services -------------------------------------------------------------------
    builder.Services.AddSingleton(paths);
    builder.Services.AddSingleton(_ => new EvaCache(paths.CacheDbPath));

    builder.Services.AddSingleton<SettingsRepository>();
    builder.Services.AddSingleton<TemplateRepository>();
    builder.Services.AddSingleton<TodoRepository>();
    builder.Services.AddSingleton<ConversationRepository>();
    builder.Services.AddSingleton<WorklogRepository>();
    builder.Services.AddSingleton<CountersRepository>();
    builder.Services.AddSingleton<SettingsService>();

    builder.Services.AddSingleton<IRecordHashStore>(sp => new SqliteRecordHashStore(sp.GetRequiredService<EvaCache>()));
    builder.Services.AddSingleton(sp => new VaultStore(paths.VaultDir, hashes: sp.GetRequiredService<IRecordHashStore>()));
    builder.Services.AddSingleton<VaultCacheBuilder>();
    builder.Services.AddSingleton<TemplateStore>();
    builder.Services.AddSingleton<ConversationStore>();

    // LLM provider — selected by config (`llm:provider`; default mock, §13). Dev/E2E on
    // the Linux box never starts a second model server: MockProvider stays the default.
    builder.Services.AddSingleton<ILlmProvider>(sp =>
        LlmProviderFactory.Create(sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<ILoggerFactory>().CreateLogger("Eva.Llm")));

    // Chat pipeline (§5.5 tab 3): stream → assemble → persist to vault + FTS index.
    builder.Services.AddSingleton<ChatService>();

    builder.Services.AddSingleton<ICounterProvider, MockMailCounterProvider>();
    builder.Services.AddSingleton<ICounterProvider, MockTeamsCounterProvider>();
    builder.Services.AddSingleton<ICounterProvider, MockJiraNewCounterProvider>();
    builder.Services.AddSingleton<ICounterProvider, MockRoadmapReadyCounterProvider>();

    builder.Services.AddSingleton<EvaStateService>();
    builder.Services.AddSingleton<EvaEventHub>();

    // Counters are refreshed by the scheduler (§5.6); /api/state only reads the cache.
    builder.Services.AddHostedService<CounterRefreshService>();

    builder.Services.AddRazorComponents()
        .AddInteractiveServerComponents();

    var app = builder.Build();

    app.UseMiddleware<LocalOriginMiddleware>();
    app.UseAntiforgery();

    // Serve static web assets (incl. the Eva.Web RCL's eva.css) in every environment:
    // manifest-based in build/dev output, embedded-manifest based in published output.
    try
    {
        StaticWebAssetsLoader.UseStaticWebAssets(app.Environment, app.Configuration);
    }
    catch (Exception ex)
    {
        Log.Warning(ex, "Static web assets manifest not loadable — RCL assets may not be served");
    }
    app.MapStaticAssets();

    app.MapEvaApi();

    // Blazor maximized view (§5.5) — served at / with interactive server rendering (§16).
    app.MapRazorComponents<App>()
        .AddInteractiveServerRenderMode();

    // -- Startup (synchronous, fast): cache schema → vault repo → template seed.
    //    Deterministic for API consumers and tests; the vault must exist before the
    //    seed can write durable template files (§5.3: defaults live in the vault).
    try
    {
        var cache = app.Services.GetRequiredService<EvaCache>();
        await cache.InitializeAsync();

        var vault = app.Services.GetRequiredService<VaultStore>();
        await vault.EnsureRepositoryAsync();

        var templateStore = app.Services.GetRequiredService<TemplateStore>();
        await templateStore.SeedDefaultsAsync();
    }
    catch (Exception ex)
    {
        Log.Warning(ex, "Cache/vault/template initialization failed — continuing with empty cache");
    }

    // -- Startup reconciliation (§6.7), async + non-fatal.
    //    Reconcile FIRST, then rebuild: RebuildFromVaultAsync re-hashes every record
    //    from disk, so running it first would hide externally-changed records from
    //    VaultStore.DetectExternalChangesAsync — their edits would never be committed
    //    to the vault history. Reconcile commits external changes, then the rebuild
    //    refreshes the cache from the (now consistent) vault.
    _ = Task.Run(async () =>
    {
        try
        {
            var vault = app.Services.GetRequiredService<VaultStore>();
            var reconciled = await vault.ReconcileAsync();
            if (reconciled.Count > 0)
                Log.Information("Vault reconciliation: {Count} externally changed record(s) re-hashed and committed",
                    reconciled.Count);

            // §6.7: startup "commits any previously uncommitted durable changes" — e.g.
            // a conversation file written by a batched (uncommitted) turn that crashed
            // before its commit boundary.
            var flushed = await vault.CommitPendingAsync("startup: commit pending durable changes");
            if (flushed is not null)
                Log.Information("Vault startup flush committed pending changes ({Commit})", flushed);

            var builderCache = app.Services.GetRequiredService<VaultCacheBuilder>();
            var result = await builderCache.RebuildFromVaultAsync();
            Log.Information("Eva cache ready (vault rebuild: {Records} records hashed)", result.RecordsHashed);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Vault/cache startup reconciliation failed — continuing with empty cache");
        }
    });

    Log.Information("Eva backend starting on http://127.0.0.1:{Port} (vault: {Vault})", port, paths.VaultDir);
    app.Run();
    return 0;
}
catch (Exception ex)
{
    Log.Fatal(ex, "Eva backend terminated unexpectedly");
    return 1;
}
finally
{
    Log.CloseAndFlush();
}

/// <summary>Marker for Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory&lt;Program&gt;.</summary>
public partial class Program { }
