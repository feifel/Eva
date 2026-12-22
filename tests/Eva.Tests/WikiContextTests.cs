using Eva.Backend.Services.Templates;
using Eva.Backend.Services.Wiki;

namespace Eva.Tests;

/// <summary>
/// {wiki_context} producer tests (§5.5 "toggled as chat context"): assembly cap,
/// ordering (updated_at desc), exclusion of inbox/untoggled entries, and the
/// TemplateRenderer + chat-send render path consuming it.
/// </summary>
public sealed class WikiContextTests : IDisposable
{
    private readonly WikiTestRig _rig = new();

    public void Dispose() => _rig.Dispose();

    [Fact]
    public async Task BuildContext_NoToggledEntries_ReturnsNull()
    {
        await _rig.SeedEntryAsync("Plain entry", "body");
        Assert.Null(await _rig.Service.BuildContextAsync());
    }

    [Fact]
    public async Task BuildContext_IncludesOnlyToggledAcceptedEntries_NewestFirst()
    {
        var old = await _rig.SeedEntryAsync("Old context", "old body", context: true);
        await _rig.SeedEntryAsync("Untoggled", "untoggled body");
        await _rig.SeedInboxFileAsync("Inbox context", "inbox body", id: "ctx-inbox");

        // A NEWER updated_at for the old entry — ordering must follow updated_at.
        // (The rig clock is explicit: patch first, then advance it, then create the
        // fresh entry — identical timestamps would make the order undefined.)
        _rig.Now = DateTimeOffset.UtcNow.AddMinutes(1);
        await _rig.Service.PatchAsync(old.Id, new WikiPatchInput(null, "old body v2", null, null, null));
        _rig.Now = _rig.Now.AddMinutes(1);
        var fresh = await _rig.SeedEntryAsync("Fresh context", "fresh body", context: true);

        var context = await _rig.Service.BuildContextAsync();

        Assert.NotNull(context);
        Assert.Contains("Fresh context", context!, StringComparison.Ordinal);
        Assert.Contains("old body v2", context, StringComparison.Ordinal);
        Assert.DoesNotContain("untoggled body", context, StringComparison.Ordinal);
        Assert.DoesNotContain("Inbox context", context, StringComparison.Ordinal);
        Assert.DoesNotContain("inbox body", context, StringComparison.Ordinal);

        // Newest-first: Fresh context appears before Old context.
        Assert.True(context!.IndexOf("Fresh context", StringComparison.Ordinal)
                  < context.IndexOf("Old context", StringComparison.Ordinal));
    }

    [Fact]
    public async Task BuildContext_RespectsMaxContextChars_Cap()
    {
        // Small budget through the options seam.
        var service = new WikiService(
            _rig.VaultService, _rig.Repository, _rig.Hub,
            options: new WikiOptions { MaxContextChars = 300 });

        for (var i = 0; i < 10; i++)
            await service.CreateAsync(new WikiCreateInput(
                $"Entry {i}", new string('x', 200), [], WikiSource.Manual));
        foreach (var row in await _rig.Repository.GetAllAsync())
            await service.SetContextAsync(row.Id, true);

        var context = await service.BuildContextAsync();

        Assert.NotNull(context);
        Assert.True(context!.Length <= 300, $"context must respect the cap (was {context.Length})");
        Assert.Contains("Entry 9", context, StringComparison.Ordinal); // newest wins the budget
    }

    [Fact]
    public async Task BuildContext_TruncatesBodyWithEllipsisMarker()
    {
        var service = new WikiService(
            _rig.VaultService, _rig.Repository, _rig.Hub,
            options: new WikiOptions { MaxContextChars = 200 });

        await service.CreateAsync(new WikiCreateInput(
            "Huge", new string('y', 5000), [], WikiSource.Manual));
        var created = await service.ListAsync(null, null, null);
        await service.SetContextAsync(created[0].Id, true);

        var context = await service.BuildContextAsync();

        Assert.NotNull(context);
        Assert.True(context!.Length <= 200);
        Assert.Contains("…", context, StringComparison.Ordinal); // the documented cut marker
    }

    [Fact]
    public void TemplateRenderer_ReplacesWikiContextPlaceholder()
    {
        var rendered = TemplateRenderer.Render(
            "Ground yourself: {wiki_context} and answer {prompt}.",
            new TemplateContext(Prompt: "what is the vault?", WikiContext: "## Vault\nGit is truth."));

        Assert.Contains("## Vault", rendered, StringComparison.Ordinal);
        Assert.Contains("what is the vault?", rendered, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ChatSend_TemplateTurn_ReceivesWikiContext_InRenderedBody()
    {
        // The chat-send render path (ChatService.RenderPromptAsync) fills
        // {wiki_context} from the wiki service — proven via the provider's request.
        // A target-"chat" template with a {wiki_context} placeholder (the real
        // "wiki-entry" template has target "wiki" and takes the draft path instead).
        using var rig = new WikiChatRig();
        await rig.SeedContextEntryAsync("Kubernetes", "pods run containers");
        var templateId = await rig.CreateContextProbeTemplateAsync();

        var provider = new RecordingLlmProvider();
        var events = await rig.RunTemplateTurnAsync(provider, templateId, "draft something");

        Assert.Contains(events, e => e.Kind == "token");
        Assert.DoesNotContain(events, e => e.Kind == "error");
        var request = provider.Requests.Last();
        var userMessage = request.Messages.Last(m => m.Role == "user").Content;
        Assert.Contains("pods run containers", userMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ChatSend_PlainTurn_ReceivesWikiContext_AsSystemMessage()
    {
        // Non-template turns carry the toggled entries as a leading SYSTEM message
        // (§5.5 "system context for local/cloud LLM calls") — MockProvider behavior is
        // untouched (its echo reads the last user message).
        using var rig = new WikiChatRig();
        await rig.SeedContextEntryAsync("Docker", "images run containers");

        var provider = new RecordingLlmProvider();
        var events = await rig.RunPlainTurnAsync(provider, "hello");

        Assert.Contains(events, e => e.Kind == "token");
        Assert.DoesNotContain(events, e => e.Kind == "error");
        var request = provider.Requests.Last();
        var system = request.Messages.FirstOrDefault(m => m.Role == "system");
        Assert.NotNull(system);
        Assert.Contains("images run containers", system!.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ChatSend_NoToggledEntries_NoSystemMessage_MockUnchanged()
    {
        using var rig = new WikiChatRig();
        var provider = new RecordingLlmProvider();
        var events = await rig.RunPlainTurnAsync(provider, "hello there");

        Assert.DoesNotContain(events, e => e.Kind == "error");
        var request = provider.Requests.Last();
        Assert.DoesNotContain(request.Messages, m => m.Role == "system");
    }
}
