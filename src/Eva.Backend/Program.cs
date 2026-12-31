using Eva.Backend.Abstractions;
using Eva.Backend.Api;
using Eva.Backend.Services.Actions;
using Eva.Backend.Services.Attachments;
using Eva.Backend.Services.Audio;
using Eva.Backend.Services.Capture;
using Eva.Backend.Services.Chat;
using Eva.Backend.Services.Counters;
using Eva.Backend.Services.Embeddings;
using Eva.Backend.Services.Jira;
using Eva.Backend.Services.Llm;
using Eva.Backend.Services.M365;
using Eva.Backend.Services.Secrets;
using Eva.Backend.Services.Models;
using Eva.Backend.Services.Processes;
using Eva.Backend.Services.Requests;
using Eva.Backend.Services.State;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Storage.Vault;
using Eva.Backend.Services.Todos;
using Eva.Backend.Services.Vision;
using Eva.Backend.Services.Voice;
using Eva.Backend.Services.Wiki;
using Eva.Backend.Services.Worklog;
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
    // Keep the Tavily key in Eva's memory only, before configuration or any process spawns.
    var tavilyKey = Environment.GetEnvironmentVariable(TavilySearchClient.KeyEnvironmentVariable);
    Environment.SetEnvironmentVariable(TavilySearchClient.KeyEnvironmentVariable, null);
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
    //    env vars  >  user config.json  >  appsettings.json defaults.
    //    The generic PORT env var is deliberately NOT consulted (must not hijack us).
    //    NOTE: the explicit AddJsonFile calls below are appended AFTER the builder's
    //    default environment-variable source, so env vars are re-added LAST to keep
    //    the documented precedence (otherwise appsettings.json would shadow them).
    builder.Configuration
        .SetBasePath(AppContext.BaseDirectory)
        .AddJsonFile("appsettings.json", optional: true, reloadOnChange: false)
        .AddJsonFile(paths.UserConfigPath, optional: true, reloadOnChange: false)
        .AddEnvironmentVariables();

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

    // QA-MAJOR-2 (review round): cap the graceful-shutdown drain at 5 s. An open SSE
    // connection used to hold the drain for the full 30 s default after SIGTERM —
    // singleton disposal (sidecar/player/model-server kill-by-PID) never ran before
    // an external kill orphaned the child. The /events handler ALSO links the hub's
    // shutdown token (see below), so the drain normally ends in milliseconds; this
    // is the backstop for any other in-flight request (e.g. a long chat turn).
    builder.Services.Configure<HostOptions>(options =>
        options.ShutdownTimeout = TimeSpan.FromSeconds(5));

    builder.Services.AddSingleton<SettingsRepository>();
    builder.Services.AddSingleton<TodoRepository>();
    builder.Services.AddSingleton<ConversationRepository>();
    builder.Services.AddSingleton<WorklogRepository>();
    builder.Services.AddSingleton<CountersRepository>();
    builder.Services.AddSingleton<SettingsService>();

    builder.Services.AddSingleton<IRecordHashStore>(sp => new SqliteRecordHashStore(sp.GetRequiredService<EvaCache>()));
    builder.Services.AddSingleton(sp => new VaultStore(paths.VaultDir, hashes: sp.GetRequiredService<IRecordHashStore>()));
    builder.Services.AddSingleton<VaultCacheBuilder>();
    // Explicit completion signal for the async startup reconciliation below (review
    // 10D-m7): tests that corrupt/inspect cache state wait for it instead of guessing
    // a proxy table — the rebuild replaces every rebuildable cache table from the
    // vault and would otherwise repair such state mid-assertion.
    var startupRebuildSignal = new StartupRebuildSignal();
    builder.Services.AddSingleton(startupRebuildSignal);
    builder.Services.AddSingleton<ConversationStore>();
    builder.Services.AddSingleton(new Eva.Web.Services.ChatWebSearchAccess(new Uri($"http://127.0.0.1:{port}")));

    // LLM provider — selected by config (`llm:provider`; default mock, §13). Dev/E2E on
    // the Linux box never starts a second model server: MockProvider stays the default.
    builder.Services.AddSingleton(sp => SecretStoreFactory.Create(sp.GetRequiredService<ILoggerFactory>()));
    if (OperatingSystem.IsLinux() && !string.IsNullOrWhiteSpace(tavilyKey))
        builder.Services.AddSingleton(_ => new TavilySearchClient(tavilyKey.Trim()));
    builder.Services.AddSingleton<ILlmProvider>(sp => LlmProviderFactory.Create(
        sp.GetRequiredService<IConfiguration>(),
        sp.GetRequiredService<ILoggerFactory>().CreateLogger("Eva.Llm"),
        sp.GetRequiredService<ISecretStore>(),
        m365: () => new M365GraphProvider(
            sp.GetRequiredService<M365Options>(), sp.GetRequiredService<GraphClient>()),
        m365SignedIn: IsM365SignedIn(sp),
        modelManager: sp.GetRequiredService<IModelManager>(),
        gitHubCopilot: () => new GitHubCopilotProvider(
            sp.GetRequiredService<GitHubCopilotOptions>(),
            sp.GetRequiredService<GitHubAuthService>(),
            sp.GetRequiredService<ICopilotRuntime>(),
            OperatingSystem.IsWindows() ? sp.GetRequiredKeyedService<ICopilotRuntime>(CopilotRuntimeProfile.GitHubSearch) : null,
            OperatingSystem.IsWindows() ? sp.GetRequiredKeyedService<ICopilotRuntime>(CopilotRuntimeProfile.GitHubFetch) : null),
        strataSearch: () => sp.GetRequiredKeyedService<ICopilotRuntime>(CopilotRuntimeProfile.StrataSearch),
        tavily: sp.GetService<TavilySearchClient>(),
        strataFetch: () => sp.GetRequiredKeyedService<ICopilotRuntime>(CopilotRuntimeProfile.StrataFetch)));

    // ▾ "Refine the prompt text with AI" (§5.2, Wave 4-prep) — bounded 15 s leg with
    // the honest fallback (original text + note); MockProvider parity via marker
    // dispatch (§13), so tests/demos run it without a model.
    builder.Services.AddSingleton(sp => new PromptRefineService(
        sp.GetRequiredService<ILlmProvider>(),
        sp.GetRequiredService<ILoggerFactory>().CreateLogger<PromptRefineService>()));

    // Microsoft 365 (§6.4): off by default; MSAL and Graph are only touched once enabled.
    builder.Services.AddSingleton(sp => M365Options.Bind(sp.GetRequiredService<IConfiguration>()));
    builder.Services.AddSingleton<IM365Auth>(sp =>
    {
        var options = sp.GetRequiredService<M365Options>();
        if (!options.TokenMode)
            return new MsalM365Auth(options, paths.DataDir,
                sp.GetRequiredService<ILoggerFactory>().CreateLogger("Eva.M365"));

        // TEMPORARY test mode (§16). The variable is read once and removed, so child
        // processes do not inherit the token.
        var initial = Environment.GetEnvironmentVariable(GraphExplorerTokenAuth.EnvironmentVariable);
        Environment.SetEnvironmentVariable(GraphExplorerTokenAuth.EnvironmentVariable, null);
        var hub = sp.GetRequiredService<EvaEventHub>();
        return new GraphExplorerTokenAuth(initial,
            status => hub.Publish(new ServerEvent("m365-token-state", status, DateTimeOffset.UtcNow)));
    });
    builder.Services.AddSingleton(sp => new GraphClient(
        sp.GetRequiredService<IM365Auth>(),
        baseAddress: FakeGraphForTests(Environment.GetEnvironmentVariable, sp.GetRequiredService<M365Options>())));
    builder.Services.AddSingleton<M365SignIn>();

    // GitHub Copilot (§6.3): own OAuth app + device flow; the runtime is the installed Copilot CLI,
    // spawned lazily on the first chat turn.
    builder.Services.AddSingleton(sp => GitHubCopilotOptions.Bind(sp.GetRequiredService<IConfiguration>()));
    builder.Services.AddSingleton(sp => new GitHubAuthService(
        sp.GetRequiredService<GitHubCopilotOptions>(),
        sp.GetRequiredService<ISecretStore>(),
        logger: sp.GetRequiredService<ILoggerFactory>().CreateLogger<GitHubAuthService>()));
    builder.Services.AddSingleton<ICopilotRuntime>(sp => new SdkCopilotRuntime(
        sp.GetRequiredService<GitHubCopilotOptions>(),
        paths.DataDir,
        sp.GetRequiredService<ILoggerFactory>().CreateLogger("Eva.Copilot")));
    foreach (var profile in Enum.GetValues<CopilotRuntimeProfile>().Where(p => p != CopilotRuntimeProfile.Plain))
        builder.Services.AddKeyedSingleton<ICopilotRuntime>(profile, (sp, _) => new SdkCopilotRuntime(
            sp.GetRequiredService<GitHubCopilotOptions>(), paths.DataDir,
            sp.GetRequiredService<ILoggerFactory>().CreateLogger(profile is CopilotRuntimeProfile.GitHubFetch or CopilotRuntimeProfile.StrataFetch
                ? "Eva.Copilot.Fetch" : "Eva.Copilot.Search"), profile));

    // -- Vision pipeline (§6.3 image turns, §6.6 local VLM) -----------------------------
    //    MockProvider discipline (§13): `vision:useLocalVisionOnly` (legacy:
    //    `vision:enabled`) defaults to false → MockVisionProvider (IsAvailable=false) —
    //    the app runs with zero models and nothing spawns; chat images ride to the
    //    configured LLM provider. When true, LocalVisionProvider answers EVERY chat
    //    image locally (the LLM provider never sees them), talking to the ModelManager's
    //    local llama-server (VisionPsy2), spawned lazily on the first vision call.
    builder.Services.AddSingleton<IModelManager>(sp => sp.GetRequiredService<ModelManager>());
    builder.Services.AddSingleton<VisionOptions>(sp => VisionOptions.Bind(sp.GetRequiredService<IConfiguration>()));
    builder.Services.AddSingleton<IVisionProvider>(sp => VisionProviderFactory.Create(
        sp.GetRequiredService<VisionOptions>(),
        sp.GetRequiredService<IModelManager>(),
        sp.GetRequiredService<ILoggerFactory>().CreateLogger("Eva.Vision")));

    // -- Screen capture (§6.2/§5.2): WGC on Windows; screenshots stay in RAM (§6.1).
    builder.Services.AddSingleton<IScreenCaptureProvider>(sp => ScreenCaptureFactory.Create(
        sp.GetRequiredService<IConfiguration>(),
        sp.GetRequiredService<ILoggerFactory>().CreateLogger("Eva.Capture")));
    builder.Services.AddSingleton(sp => CaptureOptions.Bind(sp.GetRequiredService<IConfiguration>()));
    builder.Services.AddSingleton<RamAttachmentStore>();

    // -- Worklog pipeline (§6.1, Phase 4 Units 1+3) ------------------------------------------
    //    Platform seams are selected by the OS session (WorklogPlatformFactory): on Linux
    //    the REAL stage-0 (X11 libX11 window titles), the real idle gate (ScreenSaver
    //    D-Bus) and the honest degraded-state environment are registered; Windows gets
    //    user32 + WGC. Wayland/unknown sessions degrade stage 0 visibly
    //    (§6.2). Everything stays model-free: no seam spawns a model, and the degradations
    //    only ever suppress work — they never invent it. The fakes remain settable via the
    //    same DI override pattern tests use (ConfigureTestServices).
    builder.Services.AddSingleton(sp => WorklogOptions.Bind(sp.GetRequiredService<IConfiguration>()));
    builder.Services.AddSingleton(sp => WorklogPlatformFactory.Create(
        sp.GetRequiredService<IConfiguration>(),
        sp.GetRequiredService<ILoggerFactory>().CreateLogger("Eva.Worklog"),
        screen: sp.GetRequiredService<IScreenCaptureProvider>()));
    builder.Services.AddSingleton<IForegroundWindowProvider>(sp => sp.GetRequiredService<WorklogPlatform>().Foreground);
    builder.Services.AddSingleton<IIdleDetector>(sp => sp.GetRequiredService<WorklogPlatform>().Idle);
    // One environment instance backs both interfaces (the probe extends the environment).
    builder.Services.AddSingleton<IWorklogCaptureProbe>(sp => sp.GetRequiredService<WorklogPlatform>().Environment);
    builder.Services.AddSingleton<IWorklogEnvironment>(sp => sp.GetRequiredService<WorklogPlatform>().Environment);
    builder.Services.AddSingleton<WorklogVaultService>(sp => new WorklogVaultService(
        sp.GetRequiredService<VaultStore>(),
        sp.GetRequiredService<WorklogRepository>(),
        sp.GetRequiredService<ILoggerFactory>().CreateLogger<WorklogVaultService>()));
    builder.Services.AddSingleton<WorklogSessionService>(sp => new WorklogSessionService(
        sp.GetRequiredService<WorklogVaultService>(),
        sp.GetRequiredService<EvaEventHub>(),
        sp.GetRequiredService<WorklogRepository>(),
        logger: sp.GetRequiredService<ILoggerFactory>().CreateLogger<WorklogSessionService>(),
        interactionClock: sp.GetRequiredService<AppInteractionClock>()));
    builder.Services.AddSingleton<WorklogQueryService>(sp => new WorklogQueryService(
        sp.GetRequiredService<WorklogRepository>()));

    // -- Wave 3a (CR 2026-12-25): interaction-based time tracking (§6.1) -------------------
    //    AppInteractionClock — when the user last interacted with EVA itself (idle-capture
    //    trigger); WorklogInteractionLogger — the fire-and-forget funnel for interaction
    //    entries (bounded queue, never throws, batched commits per §6.7);
    //    WorklogInactivityService — one `inactivity` entry per OS-idle period
    //    (Worklog:InactivityThresholdSeconds, default 120 s); WorklogIdleCaptureService —
    //    the 10-minute "active at OS / idle in app" screenshot rule with 5-day retention
    //    OUTSIDE the vault (§6.1, §15 risk 15; kill switch worklog:idleCapture:enabled).
    builder.Services.AddSingleton(sp => new AppInteractionClock());
    builder.Services.AddSingleton(sp => new WorklogInteractionLogger(
        sp.GetRequiredService<WorklogVaultService>(),
        sp.GetRequiredService<EvaEventHub>(),
        sp.GetRequiredService<IForegroundWindowProvider>(),
        sp.GetRequiredService<WorklogOptions>(),
        sp.GetRequiredService<AppInteractionClock>(),
        logger: sp.GetRequiredService<ILoggerFactory>().CreateLogger<WorklogInteractionLogger>()));
    builder.Services.AddHostedService(sp => sp.GetRequiredService<WorklogInteractionLogger>());
    builder.Services.AddHostedService(sp => new WorklogInactivityService(
        sp.GetRequiredService<IIdleDetector>(),
        sp.GetRequiredService<WorklogVaultService>(),
        sp.GetRequiredService<EvaEventHub>(),
        sp.GetRequiredService<WorklogOptions>(),
        logger: sp.GetRequiredService<ILoggerFactory>().CreateLogger<WorklogInactivityService>()));
    // Review NIT: a contrived misconfig that resolves the vault INSIDE the data dir
    // would let idle-capture PNGs land under Git — file writes are disabled then
    // (metadata-only entries keep flowing; the service logs the loud warning).
    var vaultInsideDataDir = IsInsideDirectory(paths.VaultDir, paths.DataDir);
    builder.Services.AddHostedService(sp => new WorklogIdleCaptureService(
        sp.GetRequiredService<IIdleDetector>(),
        sp.GetRequiredService<IScreenCaptureProvider>(),
        sp.GetRequiredService<IVisionProvider>(),
        sp.GetRequiredService<VisionOptions>(),
        sp.GetRequiredService<IForegroundWindowProvider>(),
        sp.GetRequiredService<AppInteractionClock>(),
        sp.GetRequiredService<EvaEventHub>(),
        sp.GetRequiredService<WorklogVaultService>(),
        paths.DataDir,
        sp.GetRequiredService<WorklogOptions>(),
        logger: sp.GetRequiredService<ILoggerFactory>().CreateLogger<WorklogIdleCaptureService>(),
        allowCaptureFiles: !vaultInsideDataDir));

    static bool IsInsideDirectory(string candidate, string parent)
    {
        var rel = Path.GetRelativePath(Path.GetFullPath(parent), Path.GetFullPath(candidate));
        return !Path.IsPathRooted(rel) && !rel.StartsWith("..", StringComparison.Ordinal);
    }
    // Wave 2b (CR 2026-12-25): the pipeline is interim ALWAYS-ON — no recording-toggle
    // gate, no EvaStateService dependency (the §5.4 toggle is retired; Wave 3 replaces
    // the interim behavior with the interaction/inactivity/idle-capture segment model).
    builder.Services.AddHostedService(sp => new WorklogPipelineService(
        sp.GetRequiredService<IIdleDetector>(),
        sp.GetRequiredService<IForegroundWindowProvider>(),
        sp.GetRequiredService<IWorklogCaptureProbe>(),
        sp.GetRequiredService<IVisionProvider>(),
        sp.GetRequiredService<VisionOptions>(),
        sp.GetRequiredService<WorklogSessionService>(),
        sp.GetRequiredService<WorklogVaultService>(),
        sp.GetRequiredService<WorklogOptions>(),
        logger: sp.GetRequiredService<ILoggerFactory>().CreateLogger<WorklogPipelineService>()));

    // Chat pipeline (§5.5 tab 3): stream → assemble → persist to vault + FTS index.
    builder.Services.AddSingleton<ChatService>();

    // -- Todo domain core (§5.5 tab 1, Phase 5 Unit 1a) --------------------------------------
    //    Durable vault-first persistence (one Markdown + YAML frontmatter file per todo
    //    under todos/, conflict-checked RMW) over the rebuildable SQLite cache; the
    //    action-persistence seam (AddAction/SetActionOutcome) is the Unit-1b boundary
    //    for proposals + action-handler execution.
    builder.Services.AddSingleton<TodoVaultService>(sp => new TodoVaultService(
        sp.GetRequiredService<VaultStore>(),
        sp.GetRequiredService<TodoRepository>(),
        sp.GetRequiredService<ILoggerFactory>().CreateLogger<TodoVaultService>()));
    // Wave 5a (§16): todos ARE ToDo REQUESTS — the wire-stable /api/todos contract is
    // served by a FACADE over the request pipeline (durable form: ToDo request data
    // folders; todo-owned fields ride the optional `todo` metadata extension). The
    // legacy TodoService/TodoVaultService pair stays registered for the ONE-SHOT
    // TodoMigrationService (consumes todos/ at startup) — new writes never touch it.
    // The facade ALSO gets the legacy vault + hub (review MAJOR-1): the migration is
    // kill-switchable/per-todo-isolated, so failed/skipped todos keep their todos/
    // files + cache rows, and the legacy consumers (ActionExecutionService, the
    // reminder sweep) inject the facade — its legacy outcome writes route to the
    // legacy store's durable RMW instead of dropping the outcome on the floor.
    builder.Services.AddSingleton<ITodoService>(sp => new TodoRequestFacade(
        sp.GetRequiredService<RequestPipelineService>(),
        sp.GetRequiredService<RequestRepository>(),
        sp.GetRequiredService<ILoggerFactory>().CreateLogger<TodoRequestFacade>(),
        sp.GetRequiredService<TodoVaultService>(),
        sp.GetRequiredService<EvaEventHub>()));

    // -- Todo actions, proposals, reminders (§5.5 tab 1, Phase 5 Unit 1b) -------------------
    //    Action-handler registry (the five platform-independent v1 handlers, §6.8) + the
    //    single execution path behind "Do it" and the chat confirmation; proposals are
    //    generated after EVERY todo creation (LLM path → deterministic fallback, §13:
    //    the MockProvider answers proposal requests with valid JSON — no models needed).
    //    Platform seams (clipboard/URL opener) are OS-selected; Windows swaps behind the
    //    same interfaces in Phase 7/8.
    builder.Services.AddSingleton(sp => TodosOptions.Bind(sp.GetRequiredService<IConfiguration>()));
    builder.Services.AddSingleton<IClipboardProvider>(sp =>
        ActionPlatformFactory.CreateClipboard(sp.GetRequiredService<ILoggerFactory>()));
    builder.Services.AddSingleton<IUrlOpener>(sp =>
        ActionPlatformFactory.CreateUrlOpener(sp.GetRequiredService<ILoggerFactory>()));

    builder.Services.AddSingleton<TodoProposalService>(sp => new TodoProposalService(
        sp.GetRequiredService<ILlmProvider>(),
        sp.GetRequiredService<ITodoService>(),
        // Wave 5a (§16): the ≥1-proposal guarantee targets the todo's OWN ToDo request
        // (requested → proposed via ProposeAsync, or AttachActionAsync when already
        // proposed). The legacy todo_actions frontmatter store is no longer written by
        // this producer (the shared AddActionAsync seam stays alive for the manual
        // action API + handlers — deliberately not frozen).
        sp.GetRequiredService<RequestPipelineService>(),
        sp.GetRequiredService<RequestRepository>(),
        sp.GetRequiredService<ILoggerFactory>().CreateLogger<TodoProposalService>(),
        sp.GetRequiredService<M365Options>(),
        // Wave 4-prep (§5.2 "Add to Todo list"): image attachments persist into the
        // ToDo request's data folder via the outbound writer seam.
        sp.GetRequiredService<VaultStore>()));

    builder.Services.AddSingleton<IActionHandler>(sp => new TodoCreateActionHandler(
        sp.GetRequiredService<ITodoService>(),
        sp.GetRequiredService<TodoProposalService>(),
        sp.GetRequiredService<ILoggerFactory>().CreateLogger<TodoCreateActionHandler>()));
    builder.Services.AddSingleton<IActionHandler, TodoReminderActionHandler>();
    // wiki.create_entry now writes the FINAL ACCEPTED entry directly (lead decision
    // 10D-2a-1: the request approval IS the review gate) — the handler depends on the
    // WikiService (durable + mirror + SSE), not the raw VaultStore.
    builder.Services.AddSingleton<IActionHandler>(sp => new WikiInboxActionHandler(
        sp.GetRequiredService<WikiService>(),
        sp.GetRequiredService<ILoggerFactory>().CreateLogger<WikiInboxActionHandler>()));
    builder.Services.AddSingleton<IActionHandler>(sp => new TextCopyActionHandler(
        sp.GetRequiredService<IClipboardProvider>()));
    builder.Services.AddSingleton<IActionHandler>(sp => new UrlOpenActionHandler(
        sp.GetRequiredService<IUrlOpener>(),
        sp.GetRequiredService<ILoggerFactory>().CreateLogger<UrlOpenActionHandler>()));

    builder.Services.AddSingleton<IActionHandler, MailDraftActionHandler>();
    builder.Services.AddSingleton<IActionHandler, TeamsDraftActionHandler>();
    // Wave 6 (§16 WorkLogSubmission): the two daily-submission handlers — jira.tempo.submit
    // is a REAL Tempo submission since Wave 7a (§14.1 row 7: per-ticket worklogs,
    // idempotent via the action-id marker, honest outcomes); worklog.report creates a REAL
    // wiki entry for target "wiki" (the end-to-end proof path) and an honest stub for
    // target "easystep" until that adapter lands.
    builder.Services.AddSingleton<IActionHandler>(sp => new JiraTempoSubmitActionHandler(
        sp.GetRequiredService<JiraClient>(),
        sp.GetRequiredService<TempoClient>(),
        sp.GetRequiredService<ILoggerFactory>().CreateLogger<JiraTempoSubmitActionHandler>()));
    builder.Services.AddSingleton<IActionHandler>(sp => new WorkLogReportActionHandler(
        sp.GetRequiredService<WikiService>(),
        sp.GetRequiredService<ILoggerFactory>().CreateLogger<WorkLogReportActionHandler>()));
    // Wave 7a (§14.1 row 7): the REAL jira.create_issue handler — the program's first
    // extensibility proof pair with the jira collector (a new Jira task type runs with
    // only config.json + skill files).
    builder.Services.AddSingleton<IActionHandler>(sp => new JiraCreateIssueActionHandler(
        sp.GetRequiredService<JiraClient>(),
        sp.GetRequiredService<JiraOptions>(),
        sp.GetRequiredService<ILoggerFactory>().CreateLogger<JiraCreateIssueActionHandler>()));

    builder.Services.AddSingleton(sp => new ActionHandlerRegistry(
        sp.GetRequiredService<IEnumerable<IActionHandler>>(),
        sp.GetRequiredService<ILoggerFactory>().CreateLogger<ActionHandlerRegistry>()));
    builder.Services.AddSingleton<ActionExecutionService>(sp => new ActionExecutionService(
        sp.GetRequiredService<TodoRepository>(),
        sp.GetRequiredService<ITodoService>(),
        sp.GetRequiredService<ActionHandlerRegistry>(),
        sp.GetRequiredService<ILoggerFactory>().CreateLogger<ActionExecutionService>()));

    // Wave 5a (§16): DIRECT execution of ONE proposed action of a ToDo request — the
    // chat confirmation ("ok, please do this" runs ONLY the conversation-bound action)
    // and the reminder sweep run through here. Single-flight per action; the request's
    // stage does NOT move (siblings stay proposed for Tab 5 review). The LEGACY
    // ActionExecutionService above stays as the interim for pending legacy records.
    builder.Services.AddSingleton(sp => new RequestActionExecutionService(
        sp.GetRequiredService<RequestVaultStore>(),
        sp.GetRequiredService<RequestRepository>(),
        sp.GetRequiredService<RequestPipelineService>(),
        sp.GetRequiredService<RequestExecutorService>(),
        sp.GetRequiredService<ILoggerFactory>().CreateLogger<RequestActionExecutionService>()));

    // Reminder sweep (§6.8 scheduler): BackgroundService + PeriodicTimer, host-kill-safe.
    // Wave 5a: DUAL SOURCE — legacy todo_actions (interim) + ToDo request actions.
    builder.Services.AddHostedService(sp => new ReminderSchedulerService(
        sp.GetRequiredService<TodoRepository>(),
        sp.GetRequiredService<ITodoService>(),
        sp.GetRequiredService<EvaEventHub>(),
        sp.GetRequiredService<TodosOptions>().ReminderTickSeconds,
        logger: sp.GetRequiredService<ILoggerFactory>().CreateLogger<ReminderSchedulerService>(),
        requestRepository: sp.GetRequiredService<RequestRepository>(),
        requestActions: sp.GetRequiredService<RequestActionExecutionService>()));

    // -- Wiki domain core (§5.5 tab 4, Phase 6 Unit 1) ------------------------------------------
    //    Durable vault-first persistence (accepted entries: Markdown + YAML frontmatter
    //    under wiki/, conflict-checked RMW, one commit per user-driven mutation) over the
    //    rebuildable SQLite cache (wiki_entries + FTS). The inbox review gate (approve =
    //    ONE-commit move inbox → accepted, discard = committed delete) keeps AI-generated
    //    drafts out of search/context until a user approves them (§6.7/§16). The
    //    wiki-draft flow (WikiDraftService, armed by the chat turn's explicit DraftWiki
    //    flag — Wave 2b) bounds its LLM leg at 15 s and ALWAYS ends with a durable
    //    born-proposed WikiDraft request (strict parse → deterministic fallback).
    //    Embeddings (Unit 2): BLOB + manual cosine (sqlite-vec spike verdict, see
    //    EvaCache.WikiSchemaStatements); the lifecycle is gated by wiki:embeddings:enabled
    //    below — DEFAULT OFF (§13: search stays searchMode:"fts", nothing spawns).
    builder.Services.AddSingleton(sp => WikiOptions.Bind(sp.GetRequiredService<IConfiguration>()));
    builder.Services.AddSingleton<WikiRepository>();
    builder.Services.AddSingleton<WikiVaultService>(sp => new WikiVaultService(
        sp.GetRequiredService<VaultStore>(),
        sp.GetRequiredService<WikiRepository>(),
        sp.GetRequiredService<ILoggerFactory>().CreateLogger<WikiVaultService>()));
    builder.Services.AddSingleton<WikiService>(sp => new WikiService(
        sp.GetRequiredService<WikiVaultService>(),
        sp.GetRequiredService<WikiRepository>(),
        sp.GetRequiredService<EvaEventHub>(),
        sp.GetRequiredService<WikiOptions>(),
        logger: sp.GetRequiredService<ILoggerFactory>().CreateLogger<WikiService>(),
        // null when embeddings are disabled → the hybrid leg is structurally absent.
        embeddings: sp.GetService<WikiEmbeddingService>(),
        // LAZY freeze gate (Phase 10D-2a): GetService (never RequiredService) + the
        // factory is only CALLED at write time — resolving it eagerly here would be a DI
        // cycle (WikiService ← ILegacyProposalFreeze ← LegacyProposalMigrationService ←
        // WikiService). The service's own guard fails OPEN on any problem.
        freezeFactory: () => sp.GetService<ILegacyProposalFreeze>()));
    builder.Services.AddSingleton<WikiDraftService>(sp => new WikiDraftService(
        sp.GetRequiredService<ILlmProvider>(),
        // Phase 10D-2a: the wiki draft turn lands as a born-proposed WikiDraft
        // request (02-AiActionProposals) instead of a legacy wiki/inbox proposal.
        sp.GetRequiredService<RequestPipelineService>(),
        sp.GetRequiredService<ILoggerFactory>().CreateLogger<WikiDraftService>()));

    // -- Request pipeline core (§6.10, Phase 10B + 10C + 10D) --------------------------------------------
    //    The in-process state machine over the SPECS2 file contract: pointer workflow
    //    folders (01/02/03) + per-request data folders (metadata.json/request.md/
    //    log.jsonl/action-NN.md) in the Git vault — vault-first, one commit per
    //    transition, atomic-rename pointer moves. ADDITIVE: the legacy proposal stores
    //    (todo actions:/wiki inbox/voice proposals) stay untouched until the 10D
    //    switch-over. Phase 10C adds the real proposer (vault skill contracts +
    //    Agents.md policy + the configured LLM provider, MockProvider default per §13)
    //    and its trigger loop; Phase 10D-1 adds the real executor (runtime skill
    //    resolution → §6.8 handler registry, SPECS2 §7.3 retry/backoff + dead-letter);
    //    the config-gated requests:e2e seam (DEFAULT OFF, §13) exposes the pipeline
    //    drives so it stays testable/demoable without models. No adapters yet (10E/11).
    builder.Services.AddSingleton(sp => RequestOptions.Bind(sp.GetRequiredService<IConfiguration>()));
    builder.Services.AddSingleton<RequestRepository>();
    builder.Services.AddSingleton(sp => new RequestVaultStore(
        sp.GetRequiredService<VaultStore>(),
        sp.GetRequiredService<ILoggerFactory>().CreateLogger<RequestVaultStore>()));
    builder.Services.AddSingleton(sp => new RequestPipelineService(
        sp.GetRequiredService<RequestVaultStore>(),
        sp.GetRequiredService<RequestRepository>(),
        sp.GetRequiredService<EvaEventHub>(),
        sp.GetRequiredService<RequestOptions>(),
        logger: sp.GetRequiredService<ILoggerFactory>().CreateLogger<RequestPipelineService>(),
        interaction: sp.GetRequiredService<WorklogInteractionLogger>(),
        // Wave 12 (Phase 6): the typed refine/add paths validate skills against the
        // task type + their machine-readable field schema through discovery.
        skills: sp.GetRequiredService<Eva.Backend.Services.Skills.SkillDiscoveryService>()));

    // §16 Wave 12: fresh-vault demo request seeding — TWO demo requests per known UI
    // task type (one pending, one done) so every request-type UI state is exercisable
    // on a fresh vault. FRESH-ONLY (marker + zero-existing-requests rule) + idempotent;
    // the startup wiring wraps it in a never-throw guard. Kill-switch:
    // requests:seedDemoRequests (default true).
    builder.Services.AddSingleton(sp => new DemoRequestSeeder(
        sp.GetRequiredService<RequestPipelineService>(),
        sp.GetRequiredService<VaultStore>(),
        sp.GetRequiredService<RequestOptions>(),
        sp.GetRequiredService<ILoggerFactory>().CreateLogger<DemoRequestSeeder>()));

    // -- Skills + Proposer (§6.10, Phase 10C) -----------------------------------------------------------
    //    Skill contracts live in the vault (skills/<Name>/Skill.md + Agents.md policy —
    //    user-extensible, versioned, portable, §16). Discovery scans at proposal time
    //    (content-hash-cached); the seeder fills an empty skills/ with the v1 contracts. The proposer reads the pointers in 01,
    //    builds the prompt from Agents.md + the task-type-filtered skills + the request,
    //    calls the configured ILlmProvider (MockProvider default per §13) and validates
    //    the answer against the skill contracts before it rides the pipeline transition.
    builder.Services.AddSingleton(sp => new Eva.Backend.Services.Skills.SkillDiscoveryService(
        sp.GetRequiredService<VaultStore>(),
        sp.GetRequiredService<ILoggerFactory>().CreateLogger<Eva.Backend.Services.Skills.SkillDiscoveryService>()));
    builder.Services.AddSingleton(sp => new Eva.Backend.Services.Skills.SkillVaultSeeder(
        sp.GetRequiredService<VaultStore>(),
        sp.GetRequiredService<ILoggerFactory>().CreateLogger<Eva.Backend.Services.Skills.SkillVaultSeeder>()));
    builder.Services.AddSingleton(sp => new RequestProposerService(
        sp.GetRequiredService<RequestVaultStore>(),
        sp.GetRequiredService<RequestPipelineService>(),
        sp.GetRequiredService<Eva.Backend.Services.Skills.SkillDiscoveryService>(),
        sp.GetRequiredService<ILlmProvider>(),
        sp.GetRequiredService<RequestOptions>(),
        logger: sp.GetRequiredService<ILoggerFactory>().CreateLogger<RequestProposerService>()));

    //    Trigger loop (§6.10: in-process trigger, no FileSystemWatcher bus) —
    //    BackgroundService + PeriodicTimer in the Eva scheduler pattern; the interval
    //    is config-bound (requests:proposeScanSeconds, default 60). Live by default:
    //    MockProvider answers deterministically (§13), and with a real provider
    //    configured auto-proposing is the intended behavior. Kill-switch:
    //    requests:proposeLoop:enabled=false (the test factory uses it).
    builder.Services.AddHostedService(sp => new RequestProposerLoopService(
        sp.GetRequiredService<RequestProposerService>(),
        sp.GetRequiredService<RequestOptions>().ProposeScanSeconds,
        enabled: sp.GetRequiredService<RequestOptions>().ProposeLoopEnabled,
        logger: sp.GetRequiredService<ILoggerFactory>().CreateLogger<RequestProposerLoopService>()));

    // -- Executor (§6.10/SPECS2 §7, Phase 10D-1) ---------------------------------------------------------
    //    Real execution: for every action pointer in 03-ApprovedActions the skill is
    //    resolved AT RUN TIME (vault contracts — "adding a skill = adding a folder"),
    //    bridged into the §6.8 handler form (thin: Summary→Title, Payload→Body+Context,
    //    handler validation stays authoritative) and executed with SPECS2 §7.3 failure
    //    handling (exponential backoff, max 5 attempts per action per run; permanent
    //    failures are terminal until a manual retry). The handler leg runs OUTSIDE the
    //    pipeline gate (bounded backoff sleeps must not serialize the workflow); the
    //    gated, conflict-checked apply is RequestPipelineService.ApplyExecutionAsync.
    //    Unprocessable pointers dead-letter into 03-ApprovedActions/_deadletter/.
    builder.Services.AddSingleton(sp => new RequestExecutorService(
        sp.GetRequiredService<RequestVaultStore>(),
        sp.GetRequiredService<RequestPipelineService>(),
        sp.GetRequiredService<Eva.Backend.Services.Skills.SkillDiscoveryService>(),
        sp.GetRequiredService<ActionHandlerRegistry>(),
        sp.GetRequiredService<RequestOptions>(),
        logger: sp.GetRequiredService<ILoggerFactory>().CreateLogger<RequestExecutorService>()));

    //    Trigger loop — the proposer-loop pattern: requests:executeScanSeconds
    //    (default 10, clamped 1..3600). Live by default: the v1 handlers are
    //    local/deterministic (todo/wiki file writes, clipboard, URL). Kill-switch:
    //    requests:executeLoop:enabled=false (the test factory uses it).
    builder.Services.AddHostedService(sp => new RequestExecutorLoopService(
        sp.GetRequiredService<RequestExecutorService>(),
        sp.GetRequiredService<RequestOptions>().ExecuteScanSeconds,
        enabled: sp.GetRequiredService<RequestOptions>().ExecuteLoopEnabled,
        logger: sp.GetRequiredService<ILoggerFactory>().CreateLogger<RequestExecutorLoopService>()));

    // -- Collector engine (§6.10/SPECS2 §5, Phase 10E-a + 10E-b) -------------------------------------------
    //    Adapter registry (resolved by AdapterId) + the scan service: config.json per
    //    task type drives the poll (re-read every tick — user edits need no restart);
    //    due types are collected through their adapter, .seen.json-deduped and filed
    //    via RequestPipelineService.CreateAsync (ONE commit each, SSE included).
    //    Inbound attachments (10E-b) are written AFTER the request exists — one
    //    batched commit per request ("requests: attachments for <id>").
    //    Adapters: manual (no-op poller) + graph (10E-b: settings.kind mail/teams —
    //    REQUIRED; unread inbox mails / unread Teams chat messages; no sign-in →
    //    GraphCollectorUnavailableException, whose log the service throttles).
    //    Unregistered adapters (jira/gitlab) are logged + skipped, never a crash.
    //    Kill-switch: requests:collectors:enabled=false (the test factory uses it).
    builder.Services.AddSingleton<IRequestCollector, ManualRequestCollector>();
    //    Graph adapter — REAL client by default (MSAL auth + GraphClient, sign-in
    //    required). Config-gated FAKE (§13 E2E-gate discipline, DEFAULT OFF):
    //    requests:collectors:graphFake:enabled=true swaps in deterministic canned
    //    data (fake auth + fake handler — no cloud, no sign-in) for xUnit/EvaApiFactory/
    //    the QA harness. Real Graph traffic is verified on Windows (Phase 10/11).
    builder.Services.AddSingleton<IRequestCollector>(sp =>
    {
        var logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger<GraphRequestCollector>();
        return sp.GetRequiredService<RequestOptions>().GraphFakeEnabled
            ? new GraphRequestCollector(
                GraphCollectorFake.FakeM365Options(),
                new GraphCollectorFake.Auth(),
                GraphCollectorFake.CreateFakeGraphClient(new GraphCollectorFake.Handler()),
                logger)
            : new GraphRequestCollector(
                sp.GetRequiredService<M365Options>(),
                sp.GetRequiredService<IM365Auth>(),
                sp.GetRequiredService<GraphClient>(),
                logger);
    });
    // -- JIRA + GitLab adapters (Wave 7a, §14.1 row 7) ------------------------------------------------
    //    App-level options (jira:*/tempo:* config sections — base URLs, auth mode, default
    //    project; SECRETS NEVER RIDE OPTIONS, §9). The clients resolve credentials from
    //    ISecretStore per call. Config-gated FAKES (§13 E2E-gate discipline, DEFAULT OFF):
    //    requests:collectors:jiraFake:enabled=true swaps in deterministic canned answers
    //    (fake secret store + fake handler) for xUnit/EvaApiFactory/the QA harness — the
    //    handler code path is IDENTICAL; real JIRA/Tempo/GitLab traffic verifies on
    //    Windows (real traffic is never faked in production config).
    builder.Services.AddSingleton(sp => JiraOptions.Bind(sp.GetRequiredService<IConfiguration>()));
    builder.Services.AddSingleton(sp => TempoOptions.Bind(sp.GetRequiredService<IConfiguration>()));
    builder.Services.AddSingleton(sp =>
    {
        var options = sp.GetRequiredService<JiraOptions>();
        return sp.GetRequiredService<RequestOptions>().JiraFakeEnabled
            ? new JiraClient(options, new JiraCollectorFake.FakeSecretStore(),
                new JiraCollectorFake.Handler(),
                sp.GetRequiredService<ILoggerFactory>().CreateLogger<JiraClient>())
            : new JiraClient(options, sp.GetRequiredService<ISecretStore>(),
                handler: null,
                logger: sp.GetRequiredService<ILoggerFactory>().CreateLogger<JiraClient>());
    });
    builder.Services.AddSingleton(sp =>
    {
        var options = sp.GetRequiredService<TempoOptions>();
        return sp.GetRequiredService<RequestOptions>().JiraFakeEnabled
            ? new TempoClient(options, new JiraCollectorFake.FakeSecretStore(),
                new TempoClientFake.Handler(),
                sp.GetRequiredService<ILoggerFactory>().CreateLogger<TempoClient>())
            : new TempoClient(options, sp.GetRequiredService<ISecretStore>(),
                handler: null,
                logger: sp.GetRequiredService<ILoggerFactory>().CreateLogger<TempoClient>());
    });
    //    JIRA adapter — config-driven saved views (settings.views map or view.<key>
    //    entries; per-task-type baseUrl/authMode overrides). No credentials in the store
    //    → JiraCollectorUnavailableException, whose log the service throttles.
    builder.Services.AddSingleton<IRequestCollector>(sp =>
        new JiraRequestCollector(
            sp.GetRequiredService<JiraOptions>(),
            sp.GetRequiredService<RequestOptions>().JiraFakeEnabled
                ? new JiraCollectorFake.FakeSecretStore()
                : sp.GetRequiredService<ISecretStore>(),
            sp.GetRequiredService<RequestOptions>().JiraFakeEnabled
                ? new JiraCollectorFake.Handler()
                : null,
            sp.GetRequiredService<ILoggerFactory>().CreateLogger<JiraRequestCollector>()));
    //    GitLab adapter — staleness watch (old unmerged MRs + old branches per configured
    //    project). No PAT in the store → GitLabCollectorUnavailableException (throttled).
    builder.Services.AddSingleton<IRequestCollector>(sp =>
        new GitLabRequestCollector(
            sp.GetRequiredService<RequestOptions>().GitLabFakeEnabled
                ? new GitLabCollectorFake.FakeSecretStore()
                : sp.GetRequiredService<ISecretStore>(),
            sp.GetRequiredService<RequestOptions>().GitLabFakeEnabled
                ? new GitLabCollectorFake.Handler()
                : null,
            sp.GetRequiredService<ILoggerFactory>().CreateLogger<GitLabRequestCollector>()));
    builder.Services.AddSingleton(sp => new RequestCollectorRegistry(
        sp.GetRequiredService<IEnumerable<IRequestCollector>>(),
        sp.GetRequiredService<ILoggerFactory>().CreateLogger<RequestCollectorRegistry>()));
    builder.Services.AddSingleton(sp => new RequestCollectorService(
        sp.GetRequiredService<VaultStore>(),
        sp.GetRequiredService<RequestPipelineService>(),
        sp.GetRequiredService<RequestCollectorRegistry>(),
        sp.GetRequiredService<RequestVaultStore>(),
        logger: sp.GetRequiredService<ILoggerFactory>().CreateLogger<RequestCollectorService>()));
    builder.Services.AddHostedService(sp => new RequestCollectorLoopService(
        sp.GetRequiredService<RequestCollectorService>(),
        sp.GetRequiredService<RequestOptions>().CollectorsScanSeconds,
        enabled: sp.GetRequiredService<RequestOptions>().CollectorsEnabled,
        startup: sp.GetRequiredService<StartupRebuildSignal>(),
        logger: sp.GetRequiredService<ILoggerFactory>().CreateLogger<RequestCollectorLoopService>()));
    builder.Services.AddSingleton(sp => new RequestCollectorConfigSeeder(
        sp.GetRequiredService<VaultStore>(),
        sp.GetRequiredService<ILoggerFactory>().CreateLogger<RequestCollectorConfigSeeder>()));

    // -- WorkLogSubmission built-in daily collector (Wave 6, §6.10 + §16 row 1092) ----------
    //    One request per day at/after the config's local hour (default 18:00) from the
    //    day's worklog: born-proposed (02 pointer, fixed sequence 00000, ONE commit)
    //    with proposal.md = the AI cleanup (bounded LLM leg, fallback = the worklog
    //    text itself) + TWO deterministic actions (jira.tempo.submit / worklog.report —
    //    honest stubs until Wave 7 / the EasyStep adapter; wiki target is REAL).
    //    The generic collector engine stays untouched (it files via CreateAsync —
    //    requested/01 — which cannot carry this shape); the "worklog" adapter marker
    //    keeps the seeded config resolvable. Loop: requests:worklogSubmission:scanSeconds
    //    (default 60), kill-switch requests:worklogSubmission:enabled (default true).
    builder.Services.AddSingleton<IRequestCollector, WorkLogSubmissionAdapter>();
    builder.Services.AddSingleton(sp => new WorkLogSubmissionCollectorService(
        sp.GetRequiredService<VaultStore>(),
        sp.GetRequiredService<RequestPipelineService>(),
        sp.GetRequiredService<WorklogQueryService>(),
        sp.GetRequiredService<ILlmProvider>(),
        logger: sp.GetRequiredService<ILoggerFactory>().CreateLogger<WorkLogSubmissionCollectorService>()));
    builder.Services.AddHostedService(sp => new WorkLogSubmissionLoopService(
        sp.GetRequiredService<WorkLogSubmissionCollectorService>(),
        sp.GetRequiredService<RequestOptions>().WorkLogSubmissionScanSeconds,
        enabled: sp.GetRequiredService<RequestOptions>().WorkLogSubmissionLoopEnabled,
        startup: sp.GetRequiredService<StartupRebuildSignal>(),
        logger: sp.GetRequiredService<ILoggerFactory>().CreateLogger<WorkLogSubmissionLoopService>()));

    // -- Legacy proposal migration + freeze (§6.10, Phase 10D-2a) ---------------------------------
    //    One-time, idempotent migration of the PENDING legacy proposals (voice/proposals.json,
    //    wiki/inbox/, todo actions: frontmatter) into the request pipeline, then FREEZE of the
    //    two producer-only legacy writers (WikiService.AddInboxProposalAsync +
    //    VoiceTodoProposalService.AppendProposalsAsync → warn + no-op). Runs once at startup,
    //    AFTER the vault rebuild (the todo/wiki legacy enumeration reads the rebuilt cache) —
    //    see the reconcile task below. It is ALSO the ILegacyProposalFreeze that the two
    //    writers consult LAZILY (freezeFactory) — resolving it eagerly in their registrations
    //    would be a DI cycle, so it is bound here and pulled on demand at write time.
    builder.Services.AddSingleton(sp => new LegacyProposalMigrationService(
        sp.GetRequiredService<SettingsRepository>(),
        sp.GetRequiredService<RequestPipelineService>(),
        sp.GetRequiredService<RequestRepository>(),
        sp.GetRequiredService<VoiceTodoProposalService>(),
        sp.GetRequiredService<WikiService>(),
        sp.GetRequiredService<WikiVaultService>(),
        sp.GetRequiredService<WikiRepository>(),
        sp.GetRequiredService<TodoVaultService>(),
        sp.GetRequiredService<TodoRepository>(),
        sp.GetRequiredService<ILoggerFactory>().CreateLogger<LegacyProposalMigrationService>()));
    builder.Services.AddSingleton<ILegacyProposalFreeze>(
        sp => sp.GetRequiredService<LegacyProposalMigrationService>());

    // -- Wave 5a todo migration (§16) ------------------------------------------------------
    //    One-time, idempotent migration of the durable todos/ store into ToDo REQUESTS
    //    with CONSUMPTION semantics (every todo leaves todos/ for good — the marker
    //    requests.todoMigration.v1 is set LAST). Runs at startup AFTER the legacy
    //    proposal migration (which strips pending todo `actions:` into TodoFollowUp
    //    requests first; the todo migration then consumes the whole record) and
    //    BEFORE StartupRebuildSignal completes. Kill-switch
    //    (requests:todoMigration:enabled, default true): the API test factory disables
    //    it so the API surface stays seedable while the migration itself is covered at
    //    the service level (TodoMigrationTests).
    builder.Services.AddSingleton(sp => new TodoMigrationService(
        sp.GetRequiredService<SettingsRepository>(),
        sp.GetRequiredService<VaultStore>(),
        sp.GetRequiredService<TodoVaultService>(),
        sp.GetRequiredService<TodoRepository>(),
        sp.GetRequiredService<RequestPipelineService>(),
        sp.GetRequiredService<RequestRepository>(),
        // MINOR-2 (CR f3bf529): action-less migrated todos ride the SAME inline
        // proposal pass the live creation paths run — the proposer scan skips ToDo
        // requests, so this is the only path that gives a migrated todo its §5.5
        // ≥1-proposal guarantee.
        sp.GetRequiredService<TodoProposalService>(),
        sp.GetRequiredService<ILoggerFactory>().CreateLogger<TodoMigrationService>()));

    // -- Wiki embeddings (§6.7 contract, Phase 6 Unit 2) -------------------------------------------
    //    DEFAULT OFF — matches the vision:useLocalVisionOnly=false precedent (§13: the app runs
    //    without models; the production default is decided in Phase 7). Disabled →
    //    EmbeddingProviderFactory returns null, no rebuild pass exists, search stays
    //    searchMode:"fts" and NOTHING spawns. Enabled → mock (deterministic 2048D
    //    vectors, no model) or nemotron (the §6.7 dedicated llama-server, lazy spawn on
    //    first use, -ngl 0 CPU-only on this box, dynamic port, api-key via 0600 file).
    var embeddingOptions = EmbeddingOptions.Bind(builder.Configuration);
    builder.Services.AddSingleton(embeddingOptions);
    if (embeddingOptions.Enabled)
    {
        builder.Services.AddSingleton<IEmbeddingProvider>(sp => EmbeddingProviderFactory.Create(
            embeddingOptions,
            sp.GetRequiredService<IModelManager>(),
            handler: null,
            sp.GetRequiredService<ILoggerFactory>().CreateLogger("Eva.Embeddings"))!);
        builder.Services.AddSingleton<WikiEmbeddingService>(sp => new WikiEmbeddingService(
            sp.GetRequiredService<WikiRepository>(),
            sp.GetRequiredService<SettingsRepository>(),
            sp.GetRequiredService<IEmbeddingProvider>(),
            embeddingOptions,
            sp.GetRequiredService<ILoggerFactory>().CreateLogger<WikiEmbeddingService>()));
        builder.Services.AddHostedService(sp => new WikiEmbeddingRebuildService(
            sp.GetRequiredService<WikiEmbeddingService>(),
            sp.GetRequiredService<WikiRepository>(),
            embeddingOptions,
            sp.GetRequiredService<ILoggerFactory>().CreateLogger<WikiEmbeddingRebuildService>()));
    }

    // Phase 10E-c (§5.6/§16): the mail/teams tiles are PIPELINE BACKLOG counts —
    // RequestBacklogCounterService (below) is their SINGLE writer (it counts the
    // 01-Requests pointers). The M365 unread counters (M365MailCounter/M365TeamsCounter)
    // and their mock stand-ins are therefore NO LONGER registered as ICounterProvider —
    // the classes stay (tests + the graph collector's query reference them; see the
    // superseded notes there). Wave 7a (§14.1 row 7): jira_new/roadmap_ready JOIN the
    // backlog-owned tiles (JiraTickets/RoadmapReady task types — RequestBacklogCounterService
    // is their single writer too); the mock JIRA providers are retired the same way.

    builder.Services.AddSingleton<EvaStateService>();
    builder.Services.AddSingleton<EvaEventHub>();

    // -- ModelManager + llama-server lifecycle (§6.6) --------------------------------
    //    Lazy by contract: no model download/spawn happens until the first
    //    EnsureServerAsync — the app runs fully on MockProviders without models (§13).
    //    Dev seed: models:seedDir (or EVA_MODELS_SEED_DIR) copies hash-verified files
    //    from the spike seed instead of downloading; the download path stays the product
    //    path. On host shutdown every running server is stopped gracefully (kill by PID).
    builder.Services.AddSingleton(sp => ModelManagerOptions.Bind(sp.GetRequiredService<IConfiguration>()));
    builder.Services.AddSingleton(sp => new ModelManager(
        sp.GetRequiredService<ModelManagerOptions>(),
        paths.ModelsDir,
        sp.GetRequiredService<ILoggerFactory>().CreateLogger("Eva.Models")));

    // -- Managed child processes (§6.5 sidecar lifecycle) ------------------------------
    //    Generic host: lazy start, dynamic 127.0.0.1 port, health gate, idle auto-stop,
    //    restart-on-crash, kill-by-PID shutdown. The voice sidecar (next Phase-3 unit)
    //    plugs in here; nothing is started until something asks for one.
    builder.Services.AddSingleton<ManagedProcessHostFactory>();

    // -- Voice sidecar client + lifecycle (§6.5, Phase 3 Unit B2) ---------------------
    //    Lazy by contract: no sidecar process exists until the first Talk/Read-aloud
    //    use (§13 MockProvider discipline — the app runs with zero sidecars otherwise).
    //    Paths come from `voice:sidecar` config / EVA_VOICE_SIDECAR_* env / repo walk.
    builder.Services.AddSingleton(sp => VoiceSidecarOptions.Bind(
        sp.GetRequiredService<IConfiguration>(), AppContext.BaseDirectory));
    // §6.5 GPU seam (CR 2026-12-25): voice:stt:device/computeType → the sidecar's
    // EVA_STT_DEVICE / EVA_STT_COMPUTE_TYPE env (VoiceSidecarHost).
    // m3 (review follow-up): bound EAGERLY during host setup (EmbeddingOptions
    // pattern) — a lazy singleton factory would only throw on the first voice
    // request (unhandled 500). An invalid device now crashes startup with the
    // actionable Bind message instead.
    var voiceSttOptions = VoiceSttOptions.Bind(builder.Configuration);
    builder.Services.AddSingleton(voiceSttOptions);
    // 2026-12-31: ONE shared voice language (STT + TTS), runtime-changeable via
    // PUT /api/settings {"voiceLanguage":"en"|"de"} — see VoiceLanguageSetting.
    builder.Services.AddSingleton(sp => VoiceLanguageSetting.Bind(sp.GetRequiredService<IConfiguration>()));
    builder.Services.AddSingleton(sp => new VoiceNameSetting(
        sp.GetRequiredService<IConfiguration>()["voice:name"]));
    builder.Services.AddSingleton<IVoiceSidecarHost, VoiceSidecarHost>();
    builder.Services.AddSingleton(sp => new VoiceSidecarClient(
        sp.GetRequiredService<IVoiceSidecarHost>().EnsureRunningAsync,
        handler: null,
        timeout: sp.GetRequiredService<VoiceSidecarOptions>().RequestTimeout));
    // IAsyncDisposable: on app shutdown every tracked player is killed by PID (§9).
    //    audio:playback=silent discards (tests/QA); Windows plays from RAM via WASAPI.
    builder.Services.AddSingleton<IAudioPlayback>(sp =>
    {
        if (string.Equals(sp.GetRequiredService<IConfiguration>()["audio:playback"], "silent",
                StringComparison.OrdinalIgnoreCase))
            return new SilentAudioPlayback();
        var loggers = sp.GetRequiredService<ILoggerFactory>();
        return OperatingSystem.IsWindows()
            ? new WasapiAudioPlayback(loggers.CreateLogger<WasapiAudioPlayback>())
            : new AudioPlaybackService(
                sp.GetRequiredService<VoiceSidecarOptions>(), loggers.CreateLogger<AudioPlaybackService>());
    });
    builder.Services.AddSingleton(sp => new VoiceService(
        sp.GetRequiredService<IMicrophoneCapture>(),
        sp.GetRequiredService<IVoiceSidecarHost>(),
        sp.GetRequiredService<VoiceSidecarClient>(),
        sp.GetRequiredService<IAudioPlayback>(),
        sp.GetRequiredService<VoiceSidecarOptions>(),
        sp.GetRequiredService<VoiceSttOptions>(),
        sp.GetRequiredService<ILogger<VoiceService>>(),
        sp.GetRequiredService<VoiceLanguageSetting>(),
        sp.GetRequiredService<EvaEventHub>(),
        sp.GetRequiredService<VoiceNameSetting>()));

    // -- Microphone capture (§6.2/§6.5/§5.2 Talk) -------------------------------------
    //    REAL capture by default on every platform (Windows: WASAPI; Linux: pw-record/
    //    arecord "external"); "fake" (synthetic 440 Hz WAV, §13) stays an explicit
    //    opt-in — EvaApiFactory registers it directly for xUnit, qa/run.sh exports
    //    Audio__Provider=fake (the harness never opens the real mic). The old silent
    //    fake-default on Linux made Talk transcribe synthetic audio instead of the mic
    //    (2.0 s tone → 0 chars on audible speech — 2026-12-25 live-report root cause).
    //    One shared instance backs both interfaces (the OS gives one capture stream);
    //    creation is LAZY so the HOST's Serilog factory (file sink) logs the selected
    //    provider — the previous eager bridge used the console-only bootstrap Log.Logger,
    //    which silently swallowed every "Audio capture: …" line from the file log.
    builder.Services.AddSingleton<IMicrophoneCapture>(sp =>
        AudioProviderFactory.Create(
            builder.Configuration,
            sp.GetRequiredService<ILoggerFactory>().CreateLogger("Eva.Audio")).Recorder);
    builder.Services.AddSingleton<IAudioCaptureProvider>(sp =>
        sp.GetRequiredService<IMicrophoneCapture>() is IAudioCaptureProvider shared
            ? shared
            : throw new InvalidOperationException(
                "The configured audio provider must implement both IAudioCaptureProvider " +
                "and IMicrophoneCapture (see AudioProviderFactory)."));

    // -- Wave 2a: RAM-only attachment list + record/screenshot/bullseye (§5.2/§5.4,
    //    CR 2026-12-25) --------------------------------------------------------------------
    //    Wave 2b (CR 2026-12-25): the Phase-4/5 recording toggles are RETIRED (worklog
    //    interim always-on) and the template system is REMOVED; the /api/capture/screen
    //    chat-attachment flow stays. The attachment list never persists (§6.1 — no
    //    vault/disk/SQLite/cache); record/bullseye drive the SAME shared mic provider
    //    instances registered above (one mic owner — MicOwnerArbiter serializes the two
    //    new owners against each other; Talk contention surfaces through the providers).
    //    The E2E seam
    //    (attachments:e2e, DEFAULT OFF, §13) swaps a fixture audio source + synthetic
    //    screenshots into the NEW endpoints only — the DI providers above keep serving
    //    Talk/Audio→TODO/worklog unchanged.
    builder.Services.AddSingleton(sp => AttachmentOptions.Bind(sp.GetRequiredService<IConfiguration>()));
    builder.Services.AddSingleton<MicOwnerArbiter>();
    builder.Services.AddSingleton(sp => new AttachmentStore(
        sp.GetRequiredService<AttachmentOptions>(),
        sp.GetRequiredService<EvaEventHub>()));
    builder.Services.AddSingleton(sp => AttachmentMediaSeam.Create(
        sp.GetRequiredService<AttachmentOptions>(),
        sp.GetRequiredService<IAudioCaptureProvider>(),
        sp.GetRequiredService<IMicrophoneCapture>(),
        sp.GetRequiredService<IScreenCaptureProvider>(),
        sp.GetRequiredService<ILoggerFactory>().CreateLogger("Eva.Attachments")));
    // §5.4 system-audio loopback opt-in — the SAME consent file AudioTodoService uses
    // (it constructs its own instance inline; the file is the source of truth).
    builder.Services.AddSingleton(_ => new SystemAudioOptIn(Path.Combine(paths.DataDir, "system-audio-optin")));
    builder.Services.AddSingleton(sp => new RecordingService(
        sp.GetRequiredService<AttachmentMediaSeam>(),
        sp.GetRequiredService<AttachmentStore>(),
        sp.GetRequiredService<AttachmentOptions>(),
        sp.GetRequiredService<MicOwnerArbiter>(),
        sp.GetRequiredService<EvaEventHub>(),
        sp.GetRequiredService<ILoggerFactory>().CreateLogger<RecordingService>(),
        sp.GetRequiredService<SystemAudioOptIn>()));
    builder.Services.AddSingleton(sp => new BullseyeService(
        sp.GetRequiredService<AttachmentMediaSeam>(),
        sp.GetRequiredService<AttachmentStore>(),
        sp.GetRequiredService<AttachmentOptions>(),
        sp.GetRequiredService<CaptureOptions>(),
        sp.GetRequiredService<MicOwnerArbiter>(),
        sp.GetRequiredService<EvaEventHub>(),
        sp.GetRequiredService<ILoggerFactory>().CreateLogger<BullseyeService>(),
        sp.GetRequiredService<SystemAudioOptIn>()));

    // -- Audio→TODO pipeline (§5.4, Phase 5 Unit 2) ---------------------------------------
    //    Toggle-ON arms a rolling mic capture (~voicetodo:chunkSeconds chunks, trailing
    //    silence trimmed) → STT via the sidecar → transcripts persisted vault-first
    //    (voice/transcripts/*.jsonl) + FTS-indexed cache → the extraction pass proposes
    //    voice todos (voice/proposals.json) → one-click accept/edit/reject creates the
    //    real todo (source=voice) with ≥1 proposed action. Default OFF; the sidecar
    //    lazy-starts on the first enable (§6.5/§13).
    builder.Services.AddSingleton(sp => VoiceTodoOptions.Bind(sp.GetRequiredService<IConfiguration>()));
    builder.Services.AddSingleton<VoiceTodoRepository>();
    builder.Services.AddSingleton<TranscriptVaultService>(sp => new TranscriptVaultService(
        sp.GetRequiredService<VaultStore>(),
        sp.GetRequiredService<VoiceTodoRepository>(),
        sp.GetRequiredService<ILoggerFactory>().CreateLogger<TranscriptVaultService>()));
    builder.Services.AddSingleton<VoiceTodoProposalService>(sp => new VoiceTodoProposalService(
        sp.GetRequiredService<VaultStore>(),
        sp.GetRequiredService<VoiceTodoRepository>(),
        sp.GetRequiredService<ITodoService>(),
        sp.GetRequiredService<TodoProposalService>(),
        sp.GetRequiredService<EvaEventHub>(),
        sp.GetRequiredService<ILoggerFactory>().CreateLogger<VoiceTodoProposalService>(),
        // LAZY freeze gate (Phase 10D-2a) — see the WikiService registration for the
        // cycle rationale; the service's guard fails OPEN on any problem.
        freezeFactory: () => sp.GetService<ILegacyProposalFreeze>()));
    builder.Services.AddSingleton(sp => new AudioTodoService(
        sp.GetRequiredService<IAudioCaptureProvider>(),
        sp.GetRequiredService<IMicrophoneCapture>(),
        sp.GetRequiredService<VoiceSidecarClient>(),
        sp.GetRequiredService<VoiceSidecarOptions>(),
        sp.GetRequiredService<VoiceSttOptions>(),
        sp.GetRequiredService<VoiceTodoOptions>(),
        sp.GetRequiredService<TranscriptVaultService>(),
        sp.GetRequiredService<EvaStateService>(),
        sp.GetRequiredService<EvaEventHub>(),
        sp.GetRequiredService<ILoggerFactory>().CreateLogger<AudioTodoService>(),
        new SystemAudioOptIn(Path.Combine(paths.DataDir, "system-audio-optin")),
        sp.GetRequiredService<VoiceLanguageSetting>()));
    builder.Services.AddHostedService(sp => sp.GetRequiredService<AudioTodoService>());
    builder.Services.AddHostedService(sp => new VoiceTodoExtractionService(
        sp.GetRequiredService<VoiceTodoRepository>(),
        sp.GetRequiredService<ILlmProvider>(),
        sp.GetRequiredService<VoiceTodoOptions>(),
        // Wave 5a (§16): extraction files ToDo requests DIRECTLY (source=voice);
        // the ≥1-proposal guarantee rides TodoProposalService (best effort); the
        // legacy voice/proposals.json store stays frozen (consumed once by
        // LegacyProposalMigrationService).
        sp.GetRequiredService<RequestPipelineService>(),
        sp.GetRequiredService<RequestRepository>(),
        sp.GetRequiredService<TodoProposalService>(),
        sp.GetRequiredService<ILoggerFactory>().CreateLogger<VoiceTodoExtractionService>()));

    // Counters are refreshed by the scheduler (§5.6); /api/state only reads the cache.
    // Phase 10E-c: the mail/teams tiles are pipeline BACKLOG counts (RequestBacklogCounterService
    // below) — the provider list no longer contains them and the owned-id skip is
    // defense-in-depth. The counter-todo bridge (onIncrement → CounterTodoCreator) is
    // UNWIRED: a counter increment no longer creates a todo (§16 superseded rows).
    builder.Services.AddHostedService(sp => new CounterRefreshService(
        sp.GetRequiredService<IEnumerable<ICounterProvider>>(),
        sp.GetRequiredService<CountersRepository>(),
        logger: sp.GetRequiredService<ILoggerFactory>().CreateLogger<CounterRefreshService>(),
        recheckStale: sp.GetRequiredService<M365Options>().TokenMode,
        pipelineOwnedIds: RequestBacklogCounterService.OwnedTileIds));

    // -- Pipeline backlog counters (§5.6, Phase 10E-c) ------------------------------------------------
    //    The mail/teams tiles count their task type's 01-Requests pointers (top-level
    //    *.ptr only — the _failed/ quarantine is EXCLUDED): one number, one source,
    //    derived from the vault, cached in SQLite for the widget strip. Triggers:
    //    startup + EVERY request-updated transition (event-driven, single-flight) + a
    //    ~60 s safety-net tick. Kill-switch: requests:backlogLoop:enabled=false.
    //    Registered as a CONCRETE singleton (Wave 4-prep: GET /api/requests/counts
    //    injects it) — AddHostedService(factory) alone only registers IHostedService.
    builder.Services.AddSingleton(sp => new RequestBacklogCounterService(
        sp.GetRequiredService<CountersRepository>(),
        sp.GetRequiredService<RequestVaultStore>(),
        sp.GetRequiredService<RequestPipelineService>(),
        sp.GetRequiredService<RequestOptions>().BacklogScanSeconds,
        enabled: sp.GetRequiredService<RequestOptions>().BacklogLoopEnabled,
        logger: sp.GetRequiredService<ILoggerFactory>().CreateLogger<RequestBacklogCounterService>()));
    builder.Services.AddHostedService(sp => sp.GetRequiredService<RequestBacklogCounterService>());

    builder.Services.AddRazorComponents()
        .AddInteractiveServerComponents();

    var app = builder.Build();

    // QA-MAJOR-2: cancel every SSE subscription the moment ApplicationStopping fires
    // (SIGTERM / Ctrl-C) so Kestrel's graceful drain finishes immediately and the
    // hosted-service/singleton disposal chain — sidecar, players, model servers —
    // actually runs before the process exits.
    app.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.Register(() =>
        app.Services.GetRequiredService<EvaEventHub>().Shutdown());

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
    app.MapCaptureApi();
    // Wave 2a: attachment list + record/screenshot/bullseye (loopback + origin guard, §9).
    app.MapAttachmentApi();
    app.MapLlmApi();
    app.MapM365Api();
    if (app.Services.GetRequiredService<M365Options>().TokenMode)
    {
        app.Services.GetRequiredService<IM365Auth>(); // read the initial token at startup
        app.MapM365TestTokenApi();
        Log.Warning("Microsoft 365: TEMPORARY Graph Explorer token test mode is on (m365:testTokenMode)");
    }

    // Blazor maximized view (§5.5) — served at / with interactive server rendering (§16).
    app.MapRazorComponents<App>()
        .AddInteractiveServerRenderMode();

    // §6.1: nothing an earlier Copilot run left behind survives a start.
    (app.Services.GetRequiredService<ICopilotRuntime>() as SdkCopilotRuntime)?.SweepLeftovers();
    foreach (var profile in Enum.GetValues<CopilotRuntimeProfile>().Where(p => p != CopilotRuntimeProfile.Plain))
        (app.Services.GetRequiredKeyedService<ICopilotRuntime>(profile) as SdkCopilotRuntime)?.SweepLeftovers();

    // -- Startup (synchronous, fast): cache schema → vault repo → vault seeds.
    //    Deterministic for API consumers and tests; the vault must exist before the
    //    seeds can write durable files.
    try
    {
        var cache = app.Services.GetRequiredService<EvaCache>();
        await cache.InitializeAsync();

        // 2026-12-31: restore the runtime-chosen shared voice language (settings table
        // wins over config voice:language); failures keep the configured default.
        try
        {
            var stored = await app.Services.GetRequiredService<SettingsRepository>().GetAllAsync();
            if (stored.TryGetValue(VoiceLanguageSetting.SettingsKey, out var storedLanguage))
                app.Services.GetRequiredService<VoiceLanguageSetting>().TryApply(storedLanguage);
            if (stored.TryGetValue(VoiceNameSetting.SettingsKey, out var storedVoice))
                app.Services.GetRequiredService<VoiceNameSetting>().TryApply(storedVoice);
        }
        catch (Exception ex)
        {
            app.Logger.LogWarning(ex, "Could not restore the stored voice language — using the configured default");
        }

        var vault = app.Services.GetRequiredService<VaultStore>();
        await vault.EnsureRepositoryAsync();

        // §6.10 (Phase 10C): seed the v1 skill contracts + Agents.md when the vault
        // has none — BEFORE the rebuild below (the cache rebuild imports the skills
        // table from disk; the seeding must be durable first). Idempotent: a user's
        // edited/extended skills are never touched.
        var skillSeeder = app.Services.GetRequiredService<Eva.Backend.Services.Skills.SkillVaultSeeder>();
        await skillSeeder.SeedDefaultsAsync();

        // §6.10 (Phase 10E-a/b): seed the default collector configs (Mails/Teams —
        // incl. the graph adapter's kind + attachment-limit settings) when missing —
        // user-edited configs are never touched. Idempotent; the graph adapter polls
        // only with M365 sign-in (otherwise GraphCollectorUnavailableException → the
        // service's throttled log, nothing crashes).
        var collectorSeeder = app.Services.GetRequiredService<RequestCollectorConfigSeeder>();
        await collectorSeeder.SeedDefaultsAsync();
    }
    catch (Exception ex)
    {
        Log.Warning(ex, "Cache/vault initialization failed — continuing with empty cache");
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

            // §6.10 (Phase 10D-2a): one-time migration of the PENDING legacy proposals into
            // the request pipeline + freeze of the legacy writers. AFTER the vault rebuild
            // (the todo/wiki legacy enumeration reads the rebuilt cache) and BEFORE the
            // StartupRebuildSignal completes (so tests/waiters observe the post-migration
            // state). NON-FATAL: a failure leaves the stores unfrozen and the next startup
            // retries — consumption makes every step re-runnable. The producers are already
            // re-pointed at the pipeline, so this only consumes pre-existing legacy records.
            // Kill-switch (requests:legacyMigration:enabled, default true): the API test
            // factory disables it so the legacy lifecycle surface stays seedable/unfrozen.
            if (app.Services.GetRequiredService<RequestOptions>().LegacyMigrationEnabled)
            {
                try
                {
                    var migration = app.Services.GetRequiredService<LegacyProposalMigrationService>();
                    var (voice, wiki, todos) = await migration.MigratePendingAsync();
                    if (voice + wiki + todos > 0)
                        Log.Information(
                            "Legacy proposal migration: {Voice} voice, {Wiki} wiki inbox, {Todos} todo action(s) " +
                            "moved into the request pipeline — legacy writers frozen",
                            voice, wiki, todos);
                }
                catch (Exception ex)
                {
                    Log.Warning(ex,
                        "Legacy proposal migration failed — legacy stores stay unfrozen, will retry on the next startup");
                }
            }

            // Wave 5a (§16): one-time migration of the durable todos/ store into ToDo
            // REQUESTS (consumption semantics — todos/ dissolves for good). AFTER the
            // legacy-proposal migration (pending todo actions moved to TodoFollowUp
            // requests first), BEFORE the signal completes. NON-FATAL: a failure
            // leaves todos/ in place and the next startup retries (consumption makes
            // every step re-runnable). Kill-switch: requests:todoMigration:enabled.
            if (app.Services.GetRequiredService<RequestOptions>().TodoMigrationEnabled)
            {
                try
                {
                    var todoMigration = app.Services.GetRequiredService<TodoMigrationService>();
                    var (migrated, allSucceeded) = await todoMigration.MigrateAsync();
                    if (allSucceeded && migrated > 0)
                        Log.Information(
                            "Todo migration: {Migrated} todo(s) dissolved into ToDo requests — todos/ consumed",
                            migrated);
                    else if (!allSucceeded)
                        Log.Warning(
                            "Todo migration INCOMPLETE — marker NOT set, the next startup retries");
                }
                catch (Exception ex)
                {
                    Log.Warning(ex,
                        "Todo migration failed — todos/ stays in place, will retry on the next startup");
                }
            }

            // §16 Wave 12: fresh-vault demo request seeding — exactly TWO demo requests
            // per known UI task type (one pending in 02-AiActionProposals, one done/
            // rejected) so every request-type UI state is exercisable immediately.
            // FRESH-ONLY: the seeder checks BOTH the vault-level marker
            // (requests/.demoSeed.json) AND the absence of any existing request — the
            // user's production vault is never touched. Idempotent (marker present →
            // skip). NON-FATAL: a demo seed must never brick the app. Kill-switch:
            // requests:seedDemoRequests (default true; the API test factory disables it
            // so demo data never pollutes API assertions).
            try
            {
                var demoSeeder = app.Services.GetRequiredService<DemoRequestSeeder>();
                var seeded = await demoSeeder.SeedIfFreshAsync();
                if (seeded > 0)
                    Log.Information(
                        "Demo request seeding: {Count} demo request(s) in the fresh vault — marked with the '[Demo] ' subject prefix",
                        seeded);
            }
            catch (Exception ex)
            {
                Log.Warning(ex,
                    "Demo request seeding failed — continuing (the vault keeps its real content)");
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Vault/cache startup reconciliation failed — continuing with empty cache");
        }
        finally
        {
            // Review 10D-m7: signal completion on BOTH outcomes — a failed rebuild
            // degrades to the empty-cache state (logged above) and must never hang
            // waiters (tests wait on StartupRebuildSignal.Completed).
            startupRebuildSignal.MarkCompleted();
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
public partial class Program
{
    /// <summary>
    /// QA seam: a fake Graph, honoured only from the environment (never a config file), only
    /// in the test-token mode and only on loopback.
    /// </summary>
    internal static Uri? FakeGraphForTests(Func<string, string?> environment, M365Options options)
    {
        if (!options.TokenMode ||
            !Uri.TryCreate(environment("M365__E2e__GraphBaseUrl"), UriKind.Absolute, out var url) || !url.IsLoopback)
            return null;
        Log.Warning("Microsoft 365: Graph calls go to the test double {Url}, not to graph.microsoft.com", url);
        return url;
    }

    /// <summary>
    /// For <c>llm:provider=auto</c> only (§6.3): a cached account means M365 Copilot.
    /// Reads the local token cache; no interactive sign-in, decided once at startup.
    /// </summary>
    private static bool IsM365SignedIn(IServiceProvider services)
    {
        if (!string.Equals(services.GetRequiredService<IConfiguration>()["llm:provider"], "auto",
                StringComparison.OrdinalIgnoreCase))
            return false;
        try
        {
            return services.GetRequiredService<IM365Auth>().GetAccountAsync().GetAwaiter().GetResult() is not null;
        }
        catch (Exception ex)
        {
            Log.Warning("Microsoft 365 token cache unavailable ({Error})", ex.GetType().Name);
            return false;
        }
    }
}
