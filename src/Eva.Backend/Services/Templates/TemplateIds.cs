namespace Eva.Backend.Services.Templates;

/// <summary>
/// Stable ids of the §5.3 default templates that have a dedicated pipeline beyond
/// plain LLM rendering. Templates are user-editable but their ID never changes, so
/// behavior is keyed on these constants (renaming a template keeps its behavior;
/// replacing the body does not disable the pipeline — the pipeline intercepts before
/// the body is rendered).
/// </summary>
public static class TemplateIds
{
    /// <summary>#6 "Extract the text from the Screenshot" — VLM extraction IS the chat answer.</summary>
    public const string ExtractText = "extract-text";

    /// <summary>#8 "Add this screenshot to my Todo List" — VLM extraction feeds an LLM todo proposal.</summary>
    public const string ScreenshotTodo = "screenshot-todo";
}
