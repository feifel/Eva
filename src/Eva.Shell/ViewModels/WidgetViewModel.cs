using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Eva.Shell.Services;

namespace Eva.Shell.ViewModels;

/// <summary>
/// Widget view model (§5.1) — THIN CLIENT: every rendered value arrives via the backend
/// REST API (StatePollingService → Apply); no business logic lives here. Phase 1: all
/// command buttons are present and focusable but inert except ⛶ Maximized (opens the
/// browser UI) and the window controls.
/// </summary>
public partial class WidgetViewModel : ObservableObject
{
    /// <summary>Counter id → glyph (presentation mapping; ids come from the API).</summary>
    private static readonly IReadOnlyDictionary<string, string> Glyphs = new Dictionary<string, string>
    {
        ["mail"] = "✉",
        ["teams"] = "💬",
        ["jira_new"] = "🎫",
        ["roadmap_ready"] = "🗺",
    };

    private readonly IWindowActions _window;
    private readonly IBrowserLauncher _browser;
    private readonly ShellConfig _config;

    /// <summary>True while the template collection is being rebuilt (B1): Clear()+re-Add
    /// fires OnSelectedTemplateChanged for the re-created option even though the user's
    /// selection is unchanged — without the guard that would overwrite PromptText.</summary>
    private bool _suppressPromptFill;

    public ObservableCollection<CounterTileViewModel> Counters { get; } = [];
    public ObservableCollection<TemplateOption> Templates { get; } = [];

    [ObservableProperty]
    private TemplateOption? _selectedTemplate;

    [ObservableProperty]
    private string _promptText = "";

    [ObservableProperty]
    private bool _isConnected = true;

    [ObservableProperty]
    private bool _screenRecording;

    [ObservableProperty]
    private bool _audioRecording;

    [ObservableProperty]
    private string _statusText = "";

    [ObservableProperty]
    private string _versionText = "";

    // -- Localized labels (§10) ---------------------------------------------------------
    public string AppTitle => Strings.Get("app.title");
    public string PromptPlaceholder => Strings.Get("prompt.placeholder");
    public string TemplatePlaceholder => Strings.Get("template.placeholder");
    public string SendLabel => Strings.Get("button.send");
    public string AttachPartialLabel => Strings.Get("attach.partial");
    public string AttachScreenLabel => Strings.Get("attach.screen");
    public string AttachTextLabel => Strings.Get("attach.text");
    public string AttachTalkLabel => Strings.Get("attach.talk");
    public string ToggleRecLabel => Strings.Get("toggle.rec");
    public string ToggleAudioLabel => Strings.Get("toggle.audio");
    public string ToggleMaximizedLabel => Strings.Get("toggle.maximized");
    public string TooltipMinimize => Strings.Get("tooltip.minimize");
    public string TooltipClose => Strings.Get("tooltip.close");
    public string TooltipSend => Strings.Get("tooltip.send");
    public string TooltipInert => Strings.Get("tooltip.inert");

    public WidgetViewModel(IWindowActions window, IBrowserLauncher browser, ShellConfig config)
    {
        _window = window;
        _browser = browser;
        _config = config;
    }

    /// <summary>Selecting a template fills the one-line prompt with its raw body
    /// (placeholders like {text} stay literal in Phase 1 — context filling is Phase 2).</summary>
    partial void OnSelectedTemplateChanged(TemplateOption? value)
    {
        OnPropertyChanged(nameof(HasTemplate));
        if (_suppressPromptFill)
            return;
        if (value is not null)
            PromptText = value.Body;
    }

    /// <summary>Drives the combo placeholder overlay (A2) — true once a template is picked.</summary>
    public bool HasTemplate => SelectedTemplate is not null;

    /// <summary>Applies a GET /api/state snapshot (called on the UI thread).</summary>
    public void Apply(StateSnapshotDto snapshot)
    {
        // Counters — create tiles on first sight, then update in place.
        foreach (var counter in snapshot.Counters)
        {
            var tile = Counters.FirstOrDefault(c => c.Id == counter.Id);
            if (tile is null)
            {
                tile = new CounterTileViewModel
                {
                    Id = counter.Id,
                    Glyph = Glyphs.GetValueOrDefault(counter.Id, "•"),
                };
                Counters.Add(tile);
            }

            tile.Label = counter.Label;
            tile.Value = counter.Value?.ToString() ?? "–";
            tile.IsStale = counter.Stale;
        }

        // Templates — rebuild only when the set actually changed (avoids combobox
        // flicker/selection resets on every 5 s poll); keep the selection by id.
        var incoming = snapshot.Templates
            .Select(t => new TemplateOption(t.Id, t.Name, t.Body))
            .ToList();
        if (!incoming.SequenceEqual(Templates))
        {
            var selectedId = SelectedTemplate?.Id;
            _suppressPromptFill = true;
            try
            {
                Templates.Clear();
                foreach (var t in incoming)
                    Templates.Add(t);

                SelectedTemplate = selectedId is null
                    ? null
                    : Templates.FirstOrDefault(t => t.Id == selectedId);
            }
            finally
            {
                _suppressPromptFill = false;
            }
        }

        ScreenRecording = snapshot.Recording.ScreenRecording;
        AudioRecording = snapshot.Recording.AudioRecording;

        IsConnected = true;
        StatusText = "";
        VersionText = snapshot.Version;
    }

    /// <summary>Backend unreachable — keep last known state, show the subtle hint.</summary>
    public void MarkOffline()
    {
        IsConnected = false;
        StatusText = Strings.Get("status.offline");
    }

    // -- Window controls -----------------------------------------------------------------

    [RelayCommand]
    private void Minimize() => _window.Minimize();

    [RelayCommand]
    private void CloseToTray() => _window.HideToTray();

    /// <summary>⛶ Maximized — THE active Phase 1 button: opens the Blazor UI in the
    /// default browser (same API surface as the widget consumes).</summary>
    [RelayCommand]
    private void OpenMaximized() => _browser.Open(_config.MaximizedViewUrl);

    // -- Inert Phase 1 commands (present, focusable, clickable; no-ops) -------------------

    /// <summary>Phase 2: POST the prompt (+attachments) to the backend chat API.</summary>
    [RelayCommand]
    private void Send()
    {
        // Intentionally inert in Phase 1 — no backend endpoint for prompts yet.
    }

    [RelayCommand]
    private void AttachPartial() { /* Phase 8: region-select overlay + backend crop */ }

    [RelayCommand]
    private void AttachScreen() { /* Phase 8: backend screen capture */ }

    [RelayCommand]
    private void AttachText() { /* Phase 2: clipboard attach */ }

    [RelayCommand]
    private void AttachTalk() { /* Phase 3: STT via voice sidecar */ }

    /// <summary>Phase 3+/8: recording toggles need backend endpoints (see report — API needs).</summary>
    [RelayCommand]
    private void ToggleScreenRecording() { /* inert */ }

    [RelayCommand]
    private void ToggleAudioRecording() { /* inert */ }
}
