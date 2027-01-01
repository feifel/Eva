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
            // e.g. request.suggestionsPendingMany keeps {0} in both languages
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
        var de = EmbeddedSet("de");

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
            "todo.cancel", "todo.delete", "todo.deleteConfirm", "todo.doIt",
            "todo.confirmDraft",
            "todo.actionTextCopy", "todo.actionScheduleReminder", "todo.actionTodoCreate",
            "todo.actionWikiCreateEntry", "todo.actionUrlOpen", "todo.actionMailDraft",
            "todo.actionTeamsDraft",
            // m1 (Wave-5b fix round): the approved-but-unbooked cue in the band/strip.
            "todo.actionApprovedWaiting",
            "todo.audioOn", "todo.audioTooltip", "notification.reminder",
        })
        {
            Assert.True(en.ContainsKey(key), $"Strings-en.json is missing '{key}'");
        }

        // The old Phase 1 placeholder copy is gone — the tab is real now.
        Assert.False(en.ContainsKey("todo.placeholder"));

        // Phase 10D-2b: the legacy proposal surfaces (todo `actions:` strip + voice
        // suggestion band) are retired — their keys must not linger in either set.
        foreach (var key in new[]
        {
            "todo.actions", "todo.actionPending", "todo.actionExecuted", "todo.actionFailed",
            "todo.actionRejected", "todo.suggestions", "todo.suggestionsPending",
            "todo.suggestionsToggle", "todo.accept", "todo.reject", "todo.edit",
            "todo.draftTo", "todo.draftSubject", "todo.draftNoRecipient",
        })
        {
            Assert.False(en.ContainsKey(key), $"Strings-en.json still carries dead key '{key}'");
            Assert.False(de.ContainsKey(key), $"Strings-de.json still carries dead key '{key}'");
        }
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
            "wiki.cancel", "wiki.retry",
            "wiki.searching", "wiki.searchFailed", "wiki.searchResults",
            "wiki.searchModeFts", "wiki.searchModeFtsHint", "wiki.searchModeHybrid",
            "wiki.searchModeHybridHint", "wiki.searchEmpty", "wiki.empty",
            "wiki.emptyFiltered", "wiki.detail", "wiki.loading", "wiki.notFound",
            "wiki.detailHint", "wiki.created", "wiki.updated", "wiki.source",
            "wiki.tags", "wiki.sourceContext", "wiki.context", "wiki.contextShort",
            "wiki.contextOn", "wiki.contextOff", "wiki.contextTooltipOn",
            "wiki.contextTooltipOff", "wiki.body", "wiki.save", "wiki.edit",
            "wiki.delete", "wiki.deleteConfirm", "wiki.opFailed", "wiki.saveFailed",
            "wiki.titleRequired", "wiki.conflictHint",
            "wiki.sourceManual", "wiki.sourceChat",
            "wiki.sourceTodo", "wiki.sourceScreenshot",
        })
        {
            Assert.True(en.ContainsKey(key), $"Strings-en.json is missing '{key}'");
            Assert.True(de.ContainsKey(key), $"Strings-de.json is missing '{key}'");
        }

        // The Phase-1 placeholder copy is gone — the tab is real now.
        Assert.False(en.ContainsKey("wiki.placeholder"));
        Assert.False(de.ContainsKey("wiki.placeholder"));

        // Phase 10D-2b: the wiki inbox band is retired — `wiki/inbox/` was replaced by
        // the request pipeline (WikiDraft requests are reviewed in Tab 5).
        foreach (var key in new[]
        {
            "wiki.inbox", "wiki.inboxPending", "wiki.inboxToggle", "wiki.inboxEmpty",
            "wiki.inboxLoadFailed", "wiki.approve", "wiki.editApprove", "wiki.discard",
            "wiki.discardConfirm", "wiki.confidenceTooltip",
        })
        {
            Assert.False(en.ContainsKey(key), $"Strings-en.json still carries dead key '{key}'");
            Assert.False(de.ContainsKey(key), $"Strings-de.json still carries dead key '{key}'");
        }
    }

    [Fact]
    public void Strings_RequestsTabKeys_ExistInBothLanguages()
    {
        // The Wave-5b Requests-tab contract (§5.5 Tab 1 — one subtab per task type,
        // per-file detail tabs): RequestsPanel + the ToDo band render these keys
        // directly, so a missing key would surface as the raw key string in the UI
        // (§10). The placeholder-style keys carry {0}/{1} and are checked by the
        // parity test.
        var en = EmbeddedSet("en");
        var de = EmbeddedSet("de");

        foreach (var key in new[]
        {
            "tab.requests",
            "request.stageAll", "request.stageQueue", "request.stageReview",
            "request.stageExecuting", "request.stageTerminal",
            "request.status",
            "request.statusRequested", "request.statusProposed", "request.statusApproved",
            "request.statusCompleted", "request.statusFailed", "request.statusRejected",
            "request.actionExecuted", "request.count", "request.empty", "request.emptyFiltered",
            "request.retry", "request.loading", "request.notFound", "request.detailHint",
            "request.detail", "request.created", "request.priority",
            "request.source", "request.participants",
            "request.actionsOne", "request.actionsMany",
            "request.logEmpty", "request.logActions", "request.approveAll", "request.approveSelected",
            "request.reject", "request.rejectConfirm", "request.retryAction", "request.payload",
            "request.refine", "request.fieldSummary", "request.fieldPayload", "request.save",
            "request.cancel", "request.approvedAt", "request.executedAt", "request.opFailed",
            "request.skillNoAction", "request.approveSubsetHint", "request.approveAction",
            // Wave-5b fix round: two-step per-action approve confirm (M1), the NN
            // backlog-count tooltip (B10) and the request.md empty body (n5).
            "request.approveActionConfirmNone",
            "request.approveActionConfirmOne", "request.approveActionConfirmMany",
            "request.subtabCountHint", "request.bodyEmpty",
            "request.suggestions",
            "request.suggestionsPendingOne", "request.suggestionsPendingMany",
            "request.suggestionsToggle",
            // Wave 5b (§5.5 CR 2026-12-25): subtab bar + honest not-configured states.
            "request.subtabs",
            "request.subtabTodo", "request.subtabMails", "request.subtabTeams",
            "request.subtabJira", "request.subtabGitlab", "request.subtabToBeDocumented",
            "request.subtabWorklogSubmissions", "request.subtabWikiDraft",
            "request.notConfigured", "request.viewHint", "request.viewChipHint",
            "request.stateFilter",
            "request.jiraViewOpenVeracode", "request.jiraViewUnassignedMp",
            "request.jiraViewSprintWithoutEpic", "request.jiraViewUnresolvedBlocker",
            "request.gitlabViewOldMrs", "request.gitlabViewOldBranches",
            "request.metadataEmpty", "request.proposalEmpty",
            // Body prefill round (§6.8/§6.10 UI half): the authoring-time
            // prefill hint + the execution-time body_resolved provenance cue.
            "request.prefilledFromBody", "request.bodyResolved",
            "request.bodyResolvedTruncated",
        })
        {
            Assert.True(en.ContainsKey(key), $"Strings-en.json is missing '{key}'");
            Assert.True(de.ContainsKey(key), $"Strings-de.json is missing '{key}'");
        }

        // Wave 5b (CR 2026-12-25): the app title, the dedicated TODO tab and the old
        // stage/type/status filter controls are GONE — their keys must not linger.
        // n2 (Wave-5b fix round): request.updated was never rendered (the request
        // detail shows only `request.created`) — dead key, removed.
        foreach (var key in new[]
        {
            "app.subtitle", "tab.todo",
            "request.stage", "request.taskType", "request.taskTypeAny", "request.statusAll",
            "request.body", "request.actions", "request.actionsHint", "request.actionsEmpty",
            "request.log", "request.updated",
        })
        {
            Assert.False(en.ContainsKey(key), $"Strings-en.json still carries dead key '{key}'");
            Assert.False(de.ContainsKey(key), $"Strings-de.json still carries dead key '{key}'");
        }
    }

    [Fact]
    public void Strings_TemplateKeys_AreGone()
    {
        // Wave 2b (CR 2026-12-25): the template system is REMOVED (§5.3 retired) —
        // the chat template picker/manager keys must not linger in either set.
        // `todo.sourceTemplate` STAYS on purpose: it labels historical vault data
        // whose `TodoSource.Template` value is kept (no producer, historical only).
        var en = EmbeddedSet("en");
        var de = EmbeddedSet("de");

        foreach (var key in new[]
        {
            "chat.templatePlaceholder", "chat.manageTemplates", "chat.newTemplate",
            "chat.templateManager", "chat.templateName", "chat.templateBody",
            "chat.templatePreview", "chat.templatePreviewNew", "chat.templatePreviewHint",
            "chat.templateSave", "chat.templateCreate", "chat.templateCancel",
            "chat.templateDelete", "chat.templateEdit", "chat.templateUp",
            "chat.templateDown", "chat.templateDeleteConfirm", "chat.templateSaved",
            "chat.templateError",
        })
        {
            Assert.False(en.ContainsKey(key), $"Strings-en.json still carries dead template key '{key}'");
            Assert.False(de.ContainsKey(key), $"Strings-de.json still carries dead template key '{key}'");
        }

        // Belt-and-braces: no surviving key may still point at the template UI.
        Assert.DoesNotContain(en.Keys, k => k.StartsWith("chat.template", StringComparison.Ordinal));
        Assert.DoesNotContain(de.Keys, k => k.StartsWith("chat.template", StringComparison.Ordinal));

        // …and the REPLACEMENT composer control must exist in both sets (Wave 2b:
        // the wiki-draft mode toggle sends draftWiki: true).
        foreach (var key in new[] { "chat.wikiDraft", "chat.wikiDraftTooltip" })
        {
            Assert.True(en.ContainsKey(key), $"Strings-en.json is missing the wiki-draft key '{key}'");
            Assert.True(de.ContainsKey(key), $"Strings-de.json is missing the wiki-draft key '{key}'");
        }
    }

    [Fact]
    public void Strings_WorklogTabKeys_ExistInBothLanguages()
    {
        // The Wave-3b WorkLog-tab contract (§5.5 tab 4 / §6.1): kind facet, Jira
        // ticket, manual add and the idle-capture note render these keys directly,
        // so a missing key would surface as the raw key string in the UI (§10).
        var en = EmbeddedSet("en");
        var de = EmbeddedSet("de");

        foreach (var key in new[]
        {
            "worklog.kind", "worklog.kindAny",
            "worklog.kind.interaction", "worklog.kind.inactivity",
            "worklog.kind.idleCapture", "worklog.kind.manual", "worklog.kind.activity",
            "worklog.fieldJira", "worklog.jiraPlaceholder",
            "worklog.addEntry", "worklog.addPlaceholder", "worklog.add",
            "worklog.addFailed", "worklog.textRequired",
            "worklog.captureNote", "worklog.showMore",
            "worklog.recAudioOn", "worklog.recAudioTooltip",
        })
        {
            Assert.True(en.ContainsKey(key), $"Strings-en.json is missing '{key}'");
            Assert.True(de.ContainsKey(key), $"Strings-de.json is missing '{key}'");
        }

        // Wave 3b / QA MINOR-1: the screen-recording chip is gone — the §5.4 toggle
        // is retired and the worklog pipeline is always-on, so a "Screen recording
        // off" state must not be rendered (and its keys must not linger).
        foreach (var key in new[] { "worklog.recOn", "worklog.recOff", "worklog.recTooltip" })
        {
            Assert.False(en.ContainsKey(key), $"Strings-en.json still carries dead key '{key}'");
            Assert.False(de.ContainsKey(key), $"Strings-de.json still carries dead key '{key}'");
        }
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
