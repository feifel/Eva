namespace Eva.Backend.Services.M365;

/// <summary>What clients may know about the temporary test token — never the token.</summary>
/// <param name="State"><c>missing</c>, <c>unverified</c>, <c>ok</c> or <c>rejected</c>.</param>
/// <param name="Revision">Grows with every change or "open the dialog" request.</param>
/// <param name="Instance">New per backend run, so revisions of a restarted backend count.</param>
/// <param name="Open">The widget should show the token dialog for this revision.</param>
public sealed record M365TokenStatus(string State, int Revision, string Instance, bool Open);

/// <summary>
/// TEMPORARY TEST MODE (§6.4, §16) — not a replacement for MSAL. Uses a Graph Explorer
/// access token the user pastes into the widget. The token lives in this object only:
/// never parsed, persisted, refreshed, returned or logged.
/// </summary>
public sealed class GraphExplorerTokenAuth : IM365Auth
{
    public const string EnvironmentVariable = "EVA_M365_ACCESS_TOKEN";
    public const string AccountName = "Graph Explorer token (temporary)";
    public const string AccountPrefix = "test-token-";
    public const int MaxTokenLength = 16 * 1024;

    private readonly object _lock = new();
    private readonly string _instance = Guid.NewGuid().ToString("N");
    private readonly Action<M365TokenStatus>? _onChange;
    private string? _token;
    private string _userId = "";
    private M365TokenStatus _status;
    private int _generation;

    public GraphExplorerTokenAuth(string? initialToken = null, Action<M365TokenStatus>? onChange = null)
    {
        _onChange = onChange;
        _status = new M365TokenStatus("missing", 1, _instance, Open: true);
        if (Normalize(initialToken) is { } token)
        {
            _token = token;
            _userId = AccountPrefix + Guid.NewGuid().ToString("N");
            _status = new M365TokenStatus("unverified", 1, _instance, Open: false);
        }
    }

    public bool Supported => true;

    public int Generation
    {
        get { lock (_lock) return _generation; }
    }

    public M365TokenStatus Status
    {
        get { lock (_lock) return _status; }
    }

    /// <summary>Trimmed token, or null when blank, too long or not usable in an HTTP header.</summary>
    public static string? Normalize(string? value)
    {
        var token = value?.Trim();
        if (token?.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) == true)
            token = token[7..].Trim();
        return token is { Length: > 0 and <= MaxTokenLength } && token.All(c => c is > ' ' and < (char)127)
            ? token
            : null;
    }

    public bool SetToken(string? value)
    {
        if (Normalize(value) is not { } token)
            return false;
        Change(() =>
        {
            _token = token;
            _generation++;
            // Possibly another account: a new id means no counter baseline carries over.
            _userId = AccountPrefix + Guid.NewGuid().ToString("N");
            return ("unverified", false);
        });
        return true;
    }

    /// <summary>Graph's verdict on a call made with <paramref name="token"/>: only 401 invalidates.</summary>
    public void ReportStatus(string token, int status) => Change(() =>
    {
        if (token != _token)
            return null; // an answer for a replaced token says nothing about the new one
        if (status == 401 && _status.State != "rejected")
            return ("rejected", true);
        if (status is >= 200 and < 300 && _status.State == "unverified")
            return ("ok", false);
        return null;
    });

    public Task<M365Account?> GetAccountAsync(CancellationToken ct = default)
    {
        lock (_lock)
            return Task.FromResult(Usable ? new M365Account(_userId, AccountName) : null);
    }

    public Task<string> GetTokenAsync(IReadOnlyList<string> scopes, CancellationToken ct = default)
    {
        lock (_lock)
        {
            return Usable
                ? Task.FromResult(_token!)
                : Task.FromException<string>(new M365AuthException(
                    "Temporary test mode: enter a new Graph Explorer token in the Eva widget."));
        }
    }

    /// <summary>"Sign in" in this mode asks the widget to show the dialog.</summary>
    public Task SignInAsync(IReadOnlyList<string> scopes, CancellationToken ct = default)
    {
        Change(() => (_status.State, true));
        return Task.CompletedTask;
    }

    public Task SignOutAsync(CancellationToken ct = default)
    {
        Change(() =>
        {
            if (_token is null)
                return null;
            _token = null;
            _generation++;
            return ("missing", true);
        });
        return Task.CompletedTask;
    }

    private bool Usable => _token is not null && _status.State != "rejected";

    private void Change(Func<(string State, bool Open)?> mutate)
    {
        M365TokenStatus changed;
        lock (_lock)
        {
            if (mutate() is not { } next)
                return;
            changed = _status = new M365TokenStatus(next.State, _status.Revision + 1, _instance, next.Open);
        }
        _onChange?.Invoke(changed);
    }
}
