using CommunityToolkit.Mvvm.ComponentModel;

namespace Eva.Shell.ViewModels;

/// <summary>One tile of the counter strip (§5.1/§5.6). Values come from GET /api/state;
/// a click deep-links to the maximized view — pipeline-backlog tiles (§16, Phase 10E-c/d)
/// open the Requests tab filtered to their task type, all other tiles open the TODO list
/// filtered by the counter's category.</summary>
public sealed partial class CounterTileViewModel : ObservableObject
{
    public required string Id { get; init; }

    /// <summary>Display glyph mapped from the counter id (presentation only).</summary>
    public required string Glyph { get; init; }

    public System.Windows.Input.ICommand? OpenCommand { get; init; }

    [ObservableProperty]
    private string _label = "";

    [ObservableProperty]
    private string _value = "–";

    /// <summary>True when the value is a cached fallback (provider failed — §5.6).</summary>
    [ObservableProperty]
    private bool _isStale;

    /// <summary>Dimmed when stale so the offline/cached state is visible at a glance.</summary>
    public double TileOpacity => IsStale ? 0.55 : 1.0;

    partial void OnIsStaleChanged(bool value) => OnPropertyChanged(nameof(TileOpacity));
}
