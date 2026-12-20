namespace Eva.Shell.ViewModels;

/// <summary>Template dropdown row (§5.3) — Name is shown, Body fills the prompt on select.</summary>
public sealed record TemplateOption(string Id, string Name, string Body);
