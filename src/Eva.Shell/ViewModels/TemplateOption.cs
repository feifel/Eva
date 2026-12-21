namespace Eva.Shell.ViewModels;

/// <summary>
/// Template dropdown row (§5.3) — Name is shown, Body fills the prompt on select.
/// <see cref="Target"/> is the backend-owned routing hint (storage model §5.3):
/// "audio" templates are spoken via /api/voice/speak instead of the chat stream.
/// </summary>
public sealed record TemplateOption(string Id, string Name, string Body, string? Target = null);
