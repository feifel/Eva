using Eva.Backend.Abstractions;
using Eva.Backend.Services.Todos;

namespace Eva.Backend.Services.Actions;

/// <summary>
/// <c>text.copy</c> (§6.8: "put result text on the clipboard") — picks the text to
/// copy (context <c>text</c> → proposal body → proposal title, first non-empty wins)
/// and hands it to the <see cref="IClipboardProvider"/> seam. The backend is headless,
/// so production shells out to the desktop clipboard tool (wl-copy → xclip on Linux);
/// tests inject a fake, Windows swaps implementations (Phase 7/8). A missing/failing
/// tool surfaces as a FAILED outcome — never an exception.
/// </summary>
public sealed class TextCopyActionHandler : IActionHandler
{
    public const string HandlerId = ActionHandlerIds.TextCopy;

    private readonly IClipboardProvider _clipboard;

    public TextCopyActionHandler(IClipboardProvider clipboard)
    {
        _clipboard = clipboard;
    }

    public string Id => HandlerId;

    public async Task<ActionOutcome> ExecuteAsync(ActionProposal proposal, CancellationToken ct = default)
    {
        var context = proposal.Context ?? EmptyContext;

        var text = TodoActionContext.TryGet(context, "text", out var contextText)
            ? contextText
            : !string.IsNullOrWhiteSpace(proposal.Body)
                ? proposal.Body.Trim()
                : proposal.Title?.Trim() ?? string.Empty;

        if (string.IsNullOrEmpty(text))
            return new ActionOutcome(false, Error: "text.copy has no text to copy (context 'text', body or title)");
        if (text.Length > TodoLimits.MaxActionBodyLength)
            return new ActionOutcome(false, Error: "text.copy text exceeds the size limit");

        return await _clipboard.CopyAsync(text, ct);
    }

    private static readonly IReadOnlyDictionary<string, string> EmptyContext =
        new Dictionary<string, string>(StringComparer.Ordinal);
}
