using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Eva.Shell.Services;

namespace Eva.Shell.ViewModels;

/// <summary>
/// TEMPORARY M365 test mode: the dialog asking for a Graph Explorer token. The backend
/// decides when it shows (one revision per state change); the token is only held in
/// <see cref="Token"/> until Save or Cancel and is never read back.
/// </summary>
public sealed partial class TokenPromptViewModel(IM365TokenApiClient api, IBrowserLauncher browser) : ObservableObject
{
    public const string GraphExplorerUrl = "https://developer.microsoft.com/graph/graph-explorer";

    private string? _instance;
    private int _revision;

    [ObservableProperty]
    private bool _isOpen;

    [ObservableProperty]
    private string _token = "";

    [ObservableProperty]
    private string _reason = "";

    [ObservableProperty]
    private string? _message;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand), nameof(CancelCommand))]
    private bool _isBusy;

    private bool NotBusy => !IsBusy;

    /// <summary>Applies the backend's token state (from polling or SSE); null = mode off.</summary>
    public void Apply(M365TokenDto? status)
    {
        if (status is null)
        {
            _instance = null;
            Close();
            return;
        }
        if (status.Instance == _instance && status.Revision <= _revision)
            return; // already handled — a cancelled dialog stays closed
        _instance = status.Instance;
        _revision = status.Revision;

        if (status.Open)
        {
            Reason = Strings.Get("m365token.reason." + status.State);
            if (!IsOpen)
            {
                Token = "";
                Message = null;
                IsOpen = true;
            }
        }
        else if (status.State == "ok")
        {
            Close();
        }
    }

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task SaveAsync()
    {
        var token = Token;
        Token = "";
        if (string.IsNullOrWhiteSpace(token))
        {
            Message = Strings.Get("m365token.invalid");
            return;
        }

        IsBusy = true;
        Message = Strings.Get("m365token.checking");
        try
        {
            var status = await api.SetTokenAsync(token);
            if (status is null)
            {
                Message = Strings.Get("m365token.invalid");
                return;
            }
            Apply(status);
            if (status.State == "ok")
                Close();
            else
                Message = Strings.Get(status.State == "rejected" ? "m365token.rejected" : "m365token.unverified");
        }
        catch (Exception)
        {
            // Never the exception text: it must not be able to echo input.
            Message = Strings.Get("m365token.unreachable");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private void Cancel() => Close();

    [RelayCommand]
    private void OpenExplorer() => browser.Open(GraphExplorerUrl);

    private void Close()
    {
        Token = "";
        Message = null;
        IsOpen = false;
    }
}
