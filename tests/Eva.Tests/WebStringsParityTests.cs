using System.Text.Json;

using WebStrings = Eva.Web.Services.Strings;

namespace Eva.Tests;

/// <summary>
/// §10 i18n parity for the maximized-view string sets: every key in Strings-en.json
/// must exist in Strings-de.json with the same format placeholders. The TODO tab
/// (Phase 5) added the largest key block so far — this test keeps the two languages
/// from drifting. Mirrors the Shell-side parity check in WidgetVoiceTests.
/// </summary>
public sealed class WebStringsParityTests
{
    [Fact]
    public void Strings_EnDe_KeepKeyAndPlaceholderParity()
    {
        var en = EmbeddedSet("en");
        var de = EmbeddedSet("de");

        Assert.NotEmpty(en);

        Assert.Equal(
            en.Keys.OrderBy(k => k, StringComparer.Ordinal),
            de.Keys.OrderBy(k => k, StringComparer.Ordinal));

        foreach (var (key, enValue) in en)
        {
            // e.g. todo.suggestionsPending keeps {0} in both languages
            Assert.Equal(
                string.Join("|", Placeholders(enValue)),
                string.Join("|", Placeholders(de[key])),
                ignoreCase: true);
        }
    }

    [Fact]
    public void Strings_TodoTabKeys_ExistInBothLanguages()
    {
        // The Phase 5 TODO-tab contract: the panel renders these keys directly, so a
        // missing key would surface as the raw key string in the UI (§10).
        var en = EmbeddedSet("en");

        foreach (var key in new[]
        {
            "todo.empty", "todo.emptyFiltered", "todo.retry", "todo.status", "todo.statusAll",
            "todo.statusOpen", "todo.statusDone", "todo.source", "todo.sourceAny",
            "todo.sourceManual", "todo.sourceVoice", "todo.sourceWorklog",
            "todo.sourceScreenshot", "todo.sourceTemplate", "todo.project", "todo.projectAny",
            "todo.search", "todo.searchPlaceholder", "todo.quickAdd", "todo.quickAddPlaceholder",
            "todo.opFailed", "todo.detail", "todo.detailHint", "todo.created", "todo.updated",
            "todo.due", "todo.overdue", "todo.attachment", "todo.attachmentKindImage",
            "todo.fieldTitle", "todo.fieldBody", "todo.fieldDue", "todo.save", "todo.saveFailed",
            "todo.cancel", "todo.delete", "todo.deleteConfirm", "todo.actions", "todo.doIt",
            "todo.actionPending", "todo.actionExecuted", "todo.actionFailed", "todo.actionRejected",
            "todo.actionTextCopy", "todo.actionScheduleReminder", "todo.actionTodoCreate",
            "todo.actionWikiCreateEntry", "todo.actionUrlOpen", "todo.suggestions",
            "todo.suggestionsPending", "todo.suggestionsToggle", "todo.accept", "todo.reject",
            "todo.edit", "todo.audioOn", "todo.audioTooltip", "notification.reminder",
        })
        {
            Assert.True(en.ContainsKey(key), $"Strings-en.json is missing '{key}'");
        }

        // The old Phase 1 placeholder copy is gone — the tab is real now.
        Assert.False(en.ContainsKey("todo.placeholder"));
    }

    [Fact]
    public void Strings_WikiTabKeys_ExistInBothLanguages()
    {
        // The Phase-6 Wiki-tab contract (§5.5 tab 4): the panel renders these keys
        // directly, so a missing key would surface as the raw key string in the UI
        // (§10). The two placeholder-style keys carry {0} and are checked by the
        // parity test above; this locks the rest in.
        var en = EmbeddedSet("en");
        var de = EmbeddedSet("de");

        foreach (var key in new[]
        {
            "wiki.search", "wiki.searchPlaceholder", "wiki.tag", "wiki.tagDisabledHint",
            "wiki.tagAny", "wiki.sort", "wiki.sortUpdated", "wiki.sortCreated",
            "wiki.sortTitle", "wiki.newEntry", "wiki.newEntryTitle", "wiki.fieldTitle",
            "wiki.fieldTags", "wiki.fieldTagsPlaceholder", "wiki.fieldBody", "wiki.create",
            "wiki.cancel", "wiki.retry", "wiki.inbox", "wiki.inboxPending",
            "wiki.inboxToggle", "wiki.inboxEmpty", "wiki.inboxLoadFailed",
            "wiki.searching", "wiki.searchFailed", "wiki.searchResults",
            "wiki.searchModeFts", "wiki.searchModeFtsHint", "wiki.searchModeHybrid",
            "wiki.searchModeHybridHint", "wiki.searchEmpty", "wiki.empty",
            "wiki.emptyFiltered", "wiki.detail", "wiki.loading", "wiki.notFound",
            "wiki.detailHint", "wiki.created", "wiki.updated", "wiki.source",
            "wiki.tags", "wiki.sourceContext", "wiki.context", "wiki.contextShort",
            "wiki.contextOn", "wiki.contextOff", "wiki.contextTooltipOn",
            "wiki.contextTooltipOff", "wiki.body", "wiki.save", "wiki.edit",
            "wiki.delete", "wiki.deleteConfirm", "wiki.opFailed", "wiki.saveFailed",
            "wiki.titleRequired", "wiki.conflictHint", "wiki.approve",
            "wiki.editApprove", "wiki.discard", "wiki.discardConfirm",
            "wiki.confidenceTooltip", "wiki.sourceManual", "wiki.sourceChat",
            "wiki.sourceTodo", "wiki.sourceScreenshot",
        })
        {
            Assert.True(en.ContainsKey(key), $"Strings-en.json is missing '{key}'");
            Assert.True(de.ContainsKey(key), $"Strings-de.json is missing '{key}'");
        }

        // The Phase-1 placeholder copy is gone — the tab is real now.
        Assert.False(en.ContainsKey("wiki.placeholder"));
        Assert.False(de.ContainsKey("wiki.placeholder"));
    }

    private static Dictionary<string, string> EmbeddedSet(string language)
    {
        var assembly = typeof(WebStrings).Assembly;
        var name = assembly.GetManifestResourceNames()
            .First(n => n.EndsWith($"Strings-{language}.json", StringComparison.OrdinalIgnoreCase));
        using var stream = assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Strings-{language}.json not embedded");
        return JsonSerializer.Deserialize<Dictionary<string, string>>(stream) ?? [];
    }

    private static string[] Placeholders(string value) =>
        System.Text.RegularExpressions.Regex.Matches(value, @"\{\d+\}")
            .Select(m => m.Value)
            .OrderBy(v => v, StringComparer.Ordinal)
            .ToArray();
}
