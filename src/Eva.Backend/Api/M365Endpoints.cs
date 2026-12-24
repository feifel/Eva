using Eva.Backend.Services.M365;

namespace Eva.Backend.Api;

public sealed record M365StatusDto(
    bool Enabled, bool Configured, bool Supported, bool SignedIn, string? Account,
    bool SigningIn, bool ConsentRequired, bool BackgroundPolling, IReadOnlyList<string> Scopes, string? Error, string? TokenState = null);

/// <summary>State of the one interactive sign-in; holds no token.</summary>
public sealed class M365SignIn(M365Options options, IM365Auth auth, GraphClient graph)
{
    private readonly object _lock = new();
    private CancellationTokenSource? _cancel;

    public Task Completion { get; private set; } = Task.CompletedTask;
    public M365AuthException? LastError { get; private set; }
    public bool Running => !Completion.IsCompleted;

    public bool Start()
    {
        lock (_lock)
        {
            if (Running || !options.Enabled || !options.Configured || !auth.Supported || options.Scopes.Count == 0 && !options.TokenMode)
                return Running;
            LastError = null;
            graph.ClearAuthErrors();
            var cancel = _cancel = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            var token = cancel.Token;
            Completion = Task.Run(async () =>
            {
                try
                {
                    await auth.SignInAsync(options.Scopes, token);
                }
                catch (M365AuthException ex)
                {
                    LastError = ex;
                }
                catch (Exception ex)
                {
                    LastError = new M365AuthException($"Microsoft 365 sign-in failed ({ex.GetType().Name}).");
                }
                finally
                {
                    lock (_lock)
                    {
                        if (ReferenceEquals(_cancel, cancel))
                            _cancel = null;
                        cancel.Dispose();
                    }
                }
            });
            return true;
        }
    }

    public async Task SignOutAsync(CancellationToken ct)
    {
        Task running;
        lock (_lock)
        {
            _cancel?.Cancel();
            running = Completion;
        }
        // Wait, so that a sign-in finishing late cannot undo the sign-out.
        await running.WaitAsync(ct);
        await auth.SignOutAsync(ct);
        LastError = null;
        graph.ClearAuthErrors();
    }
}

/// <summary>/api/m365 — state and sign-in; cross-origin calls are rejected by the middleware (§9).</summary>
public static class M365Endpoints
{
    public static IEndpointRouteBuilder MapM365Api(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api/m365");

        api.MapGet("/status", async (M365Options options, IM365Auth auth, M365SignIn signIn, GraphClient graph,
            CancellationToken ct) =>
        {
            M365Account? account = null;
            var last = signIn.LastError ?? graph.LastAuthError;
            string? error = last?.Message;
            try
            {
                account = await auth.GetAccountAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                error = $"The token cache cannot be read ({ex.GetType().Name}).";
            }
            return Results.Json(new M365StatusDto(
                options.Enabled, options.Configured, auth.Supported, account is not null, account?.Name,
                signIn.Running, last?.ConsentRequired == true, options.BackgroundPolling,
                options.Scopes, error, (auth as GraphExplorerTokenAuth)?.Status.State));
        });

        api.MapPost("/signin", (M365SignIn signIn) => signIn.Start()
            ? Results.Accepted()
            : Results.Json(new { error = "Microsoft 365 is off, not configured or not supported here." },
                statusCode: StatusCodes.Status409Conflict));

        api.MapPost("/signout", async (M365SignIn signIn, CancellationToken ct) =>
        {
            await signIn.SignOutAsync(ct);
            return Results.NoContent();
        });

        return app;
    }
}
