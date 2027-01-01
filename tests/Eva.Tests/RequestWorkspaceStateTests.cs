using System.Text.Json;
using Eva.Web.Components.Requests;
using Eva.Web.Services;
using EvaBackendSkills = Eva.Backend.Services.Skills;

namespace Eva.Tests;

// Pure client-side logic of the Wave-12 shared request workspace
// (RequestWorkspaceState.cs) — no host, no rendering: the typed-field wire-shape
// decision (review M1: empty optional non-text fields must NOT ride the wire) and
// the card-draft sync discipline (review n2's collapsed branch). The Blazor-only
// fixes (the overview generation guard, the checkbox DOM reconciliation) have no
// component-test seam in this repo — see the Wave-12 review-fix report.

/// <summary>
/// <see cref="ActionCardSync.BuildFields"/> — the single wire-shape decision of the
/// refine/add typed-field paths: empty drafts for non-text types are skipped (absent
/// = no value, the server validator applies the schema default), text types keep ""
/// as a legitimate value, an untouched boolean never rides as an explicit false.
/// </summary>
public sealed class RequestWorkspaceFieldTests
{
    private static SkillFieldDefinitionDto Field(
        string key, string type, bool required = false, string? defaultValue = null) =>
        new(key, key, type, required, null, defaultValue, null, null);

    // -- M1: empty optional non-text fields must NOT ride the wire ---------------------

    [Theory]
    [InlineData("number")]
    [InlineData("date")]
    [InlineData("datetime")]
    [InlineData("email")]
    [InlineData("url")]
    [InlineData("json")]
    [InlineData("boolean")]
    public void BuildFields_EmptyOptionalNonTextField_KeyAbsent(string type)
    {
        var schema = new[] { Field("opt", type) };
        var drafts = new Dictionary<string, string> { ["opt"] = "" };

        var fields = ActionCardSync.BuildFields(schema, drafts);

        Assert.False(fields.ContainsKey("opt")); // absent = no value — never a 400
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void BuildFields_WhitespaceOnlyNonTextField_TreatedAsAbsent(string draft)
    {
        // Mirrors the server's blankNonText defense — the client never sends the
        // blank in the first place.
        var schema = new[] { Field("unticketed", "number") };
        var drafts = new Dictionary<string, string> { ["unticketed"] = draft };

        var fields = ActionCardSync.BuildFields(schema, drafts);

        Assert.False(fields.ContainsKey("unticketed"));
    }

    [Fact]
    public void BuildFields_UntouchedBoolean_NeverRidesAsExplicitFalse()
    {
        // No draft at all (the card was never touched) AND a draft that is empty —
        // neither may ship an explicit `false` the user never chose.
        var schema = new[] { Field("unticketed", "boolean") };

        Assert.False(ActionCardSync.BuildFields(schema, new Dictionary<string, string>())
            .ContainsKey("unticketed"));
        Assert.False(ActionCardSync.BuildFields(schema, new Dictionary<string, string> { ["unticketed"] = "" })
            .ContainsKey("unticketed"));
    }

    [Fact]
    public void BuildFields_ExplicitBooleanDraft_RidesItsJsonBool()
    {
        var schema = new[] { Field("unticketed", "boolean") };

        var off = ActionCardSync.BuildFields(schema, new Dictionary<string, string> { ["unticketed"] = "false" });
        Assert.Equal(JsonValueKind.False, off["unticketed"].ValueKind);
        Assert.False(off["unticketed"].GetBoolean());

        var on = ActionCardSync.BuildFields(schema, new Dictionary<string, string> { ["unticketed"] = "true" });
        Assert.Equal(JsonValueKind.True, on["unticketed"].ValueKind);
        Assert.True(on["unticketed"].GetBoolean());
    }

    [Theory]
    [InlineData("text")]
    [InlineData("textarea")]
    [InlineData("markdown")]
    public void BuildFields_EmptyTextLikeType_KeepsEmptyStringAsLegitimateValue(string type)
    {
        var schema = new[] { Field("body", type) };
        var drafts = new Dictionary<string, string> { ["body"] = "" };

        var fields = ActionCardSync.BuildFields(schema, drafts);

        Assert.Equal(JsonValueKind.String, fields["body"].ValueKind);
        Assert.Equal("", fields["body"].GetString());
    }

    [Fact]
    public void BuildFields_MissingDraft_NonTextSkipped_TextRidesEmptyString()
    {
        var schema = new[] { Field("due", "date"), Field("body", "textarea") };

        var fields = ActionCardSync.BuildFields(schema, new Dictionary<string, string>());

        Assert.False(fields.ContainsKey("due"));      // absent — the server default/skip applies
        Assert.Equal("", fields["body"].GetString()); // text "" is a value, not a gap
    }

    [Fact]
    public void BuildFields_NonEmptyDrafts_RideTheirTypedJsonKinds()
    {
        var schema = new[]
        {
            Field("title", "text"),
            Field("count", "number"),
            Field("due", "date"),
        };
        var drafts = new Dictionary<string, string>
        {
            ["title"] = "Quarterly report",
            ["count"] = "42",
            ["due"] = "2027-01-15",
        };

        var fields = ActionCardSync.BuildFields(schema, drafts);

        Assert.Equal("Quarterly report", fields["title"].GetString());
        Assert.Equal(JsonValueKind.Number, fields["count"].ValueKind);
        Assert.Equal(42, fields["count"].GetDouble());
        Assert.Equal("2027-01-15", fields["due"].GetString());
    }

    [Fact]
    public void BuildFields_UnparsableNumber_RidesAsString_ServerAnswersHonestly()
    {
        var schema = new[] { Field("count", "number") };
        var drafts = new Dictionary<string, string> { ["count"] = "abc" };

        var fields = ActionCardSync.BuildFields(schema, drafts);

        Assert.Equal(JsonValueKind.String, fields["count"].ValueKind);
        Assert.Equal("abc", fields["count"].GetString());
    }

    // -- the M1 regression end-to-end against the REAL server validator ----------------

    [Fact]
    public void BuildFields_EmptyOptionalFields_AcceptedByTheServerValidator_Skipped()
    {
        // The exact M1 shape: a todo.create-style schema where the optional `due`
        // (date) and an optional number are left empty. Previously "" rode the wire
        // and the server type-check answered 400; the client wire shape must now be
        // accepted — absent optional fields are skipped by the validator.
        var webSchema = new[]
        {
            Field("title", "text", required: true),
            Field("due", "date"),
            Field("unticketed", "number"),
        };
        var serverSchema = new List<EvaBackendSkills.SkillFieldDefinition>
        {
            new("title", "Title", "text", Required: true),
            new("due", "Due", "date"),
            new("unticketed", "Unticketed", "number"),
        };
        var drafts = new Dictionary<string, string> { ["title"] = "my todo" };

        var fields = ActionCardSync.BuildFields(webSchema, drafts);
        var effective = EvaBackendSkills.SkillFieldValidator.Validate(serverSchema, fields);

        Assert.Equal("my todo", effective["title"]);
        Assert.False(effective.ContainsKey("due"));
        Assert.False(effective.ContainsKey("unticketed"));
    }

    [Fact]
    public void BuildFields_ClearedOptionalField_ServerValidatorReappliesTheSchemaDefault()
    {
        // A user who CLEARS an optional field that carries a schema default: the
        // client skips the key, the server validator re-applies the default — the
        // documented "absent = no value" semantics (defaults stay server-side).
        var webSchema = new[] { Field("level", "number", defaultValue: "3") };
        var serverSchema = new List<EvaBackendSkills.SkillFieldDefinition>
        {
            new("level", "Level", "number", Default: "3"),
        };
        var drafts = new Dictionary<string, string> { ["level"] = "" };

        var fields = ActionCardSync.BuildFields(webSchema, drafts);
        Assert.False(fields.ContainsKey("level"));

        var effective = EvaBackendSkills.SkillFieldValidator.Validate(serverSchema, fields);
        Assert.Equal("3", effective["level"]);
    }
}

/// <summary>
/// <see cref="ActionCardSync.Sync"/> — the card-draft discipline: an UNTOUCHED card
/// follows the server across SSE refreshes, a DIRTY card keeps the user's edits
/// (plan Phase 6). Pins the branch review n2 collapsed (the first condition was
/// vacuous — both Dirty paths returned the same card).
/// </summary>
public sealed class RequestCardSyncTests
{
    private static readonly IReadOnlyList<SkillFieldDefinitionDto> Schema =
    [
        new("title", "Title", "text", false, null, null, null, null),
        new("due", "Due", "date", false, null, null, null, null),
    ];

    private static RequestActionDto Action(string summary, string? payload) =>
        new("action-01", "todo.create", "proposed", summary, payload, null, null, null);

    private static RequestDetailTab Tab() => new() { TaskType = "Mails", Id = "00001" };

    [Fact]
    public void Sync_DirtyCard_KeepsUserEdits_WhenTheServerSignatureChanges()
    {
        var tab = Tab();
        var server = Action("original", "title: \"x\"");
        var card = ActionCardSync.Sync(tab, server, Schema);
        card.Dirty = true;
        card.Summary = "user edit";

        // The server moves underneath (executor result, selection changed elsewhere)…
        var moved = server with { Summary = "server summary", Selected = false };

        var synced = ActionCardSync.Sync(tab, moved, Schema);

        Assert.Same(card, synced);
        Assert.Equal("user edit", synced.Summary); // the user's edits win
    }

    [Fact]
    public void Sync_DirtyCard_IdenticalSignature_KeepsDraftsUntouched()
    {
        // Pins the branch whose second condition was vacuous (review n2): dirty +
        // matching signature must keep the drafts exactly like dirty + diverging.
        var tab = Tab();
        var server = Action("original", "title: \"x\"");
        var card = ActionCardSync.Sync(tab, server, Schema);
        card.Dirty = true;
        card.Summary = "user edit";

        var synced = ActionCardSync.Sync(tab, server, Schema); // identical server state

        Assert.Same(card, synced);
        Assert.Equal("user edit", synced.Summary);
        Assert.Equal("x", synced.Fields["title"]);
    }

    [Fact]
    public void Sync_UntouchedCard_RebuildsFromTheServerState()
    {
        var tab = Tab();
        var server = Action("original", "title: \"x\"");
        var card = ActionCardSync.Sync(tab, server, Schema);
        Assert.Equal("original", card.Summary);
        Assert.Equal("x", card.Fields["title"]);

        var moved = server with { Summary = "server v2", Payload = "title: \"y\"" };
        var synced = ActionCardSync.Sync(tab, moved, Schema);

        Assert.Same(card, synced);
        Assert.Equal("server v2", synced.Summary);
        Assert.Equal("y", synced.Fields["title"]); // drafts re-derived from the new payload
    }

    [Fact]
    public void Sync_IdenticalResync_KeepsPendingRemoveConfirmation()
    {
        // wave12 harness race: an SSE re-sync with an UNCHANGED server state must not
        // silently cancel the two-step remove the user just armed (🗑 → confirm).
        var tab = Tab();
        var server = Action("original", "title: \"x\"");
        var card = ActionCardSync.Sync(tab, server, Schema);
        card.ConfirmRemove = true;

        var synced = ActionCardSync.Sync(tab, server, Schema); // identical DTO

        Assert.Same(card, synced);
        Assert.True(synced.ConfirmRemove);
    }

    [Fact]
    public void Sync_RealServerMove_StillCancelsPendingRemoveConfirmation()
    {
        // The counterpart: when the server really moved under the card, a stale
        // confirmation must not survive (it could confirm the wrong state).
        var tab = Tab();
        var server = Action("original", "title: \"x\"");
        var card = ActionCardSync.Sync(tab, server, Schema);
        card.ConfirmRemove = true;

        var moved = server with { Summary = "server v2" };
        var synced = ActionCardSync.Sync(tab, moved, Schema);

        Assert.Same(card, synced);
        Assert.False(synced.ConfirmRemove);
    }

    [Fact]
    public void Sync_FreshCard_PrefillsSchemaDefaultsForAbsentPayloadKeys()
    {
        var tab = Tab();
        var server = Action("original", "title: \"x\"");

        var card = ActionCardSync.Sync(tab, server, Schema);

        Assert.Equal("x", card.Fields["title"]);
        Assert.Equal("", card.Fields["due"]); // no payload value, no default → empty draft
        Assert.False(card.Dirty);
        Assert.False(card.RawPayload);
    }

    [Fact]
    public void Sync_SchemalessSkill_RawPayloadCompatibilityMode()
    {
        var tab = Tab();
        var server = new RequestActionDto(
            "action-01", "NoAction", "proposed", "s", "raw: payload", null, null, null);

        var card = ActionCardSync.Sync(tab, server, null);

        Assert.True(card.RawPayload);
        Assert.Equal("raw: payload", card.RawPayloadText);
        Assert.Empty(card.Fields);
    }
}

/// <summary>
/// Body prefill (§6.8/§6.10 UI half) — the authoring-time suggestion of the
/// request's <c>## Body</c> into EMPTY body-like fields (schema type
/// <c>textarea</c>/<c>markdown</c> — the SAME schema-driven rule as the executor's
/// <c>RequestActionBodyFallback.IsBodyLike</c>, never name-driven), capped at the
/// schema <c>maxLength</c>. Suggestion discipline: payload values and schema
/// defaults win, a user clear is final — while the card is DIRTY by itself, and
/// across the Save → dirty-false → re-Sync cycle via
/// <see cref="ActionCardState.ClearedFromBody"/> (review M1); provenance rides
/// <see cref="ActionCardState.PrefilledFromBody"/>. Also pins the skill-change
/// rebuild (<see cref="ActionCardSync.RebuildFieldsForSkillChange"/> — context
/// reset, one consistent whitespace rule, review N1) and the executor-side
/// provenance display (<see cref="RequestViewFormat.DescribeBodyResolution"/>,
/// review N2 — the leading-space truncation flag).
/// </summary>
public sealed class RequestBodyPrefillTests
{
    private static SkillFieldDefinitionDto Field(
        string key, string type, string? defaultValue = null, int? maxLength = null) =>
        new(key, key, type, false, maxLength, defaultValue, null, null);

    private static RequestDetailDto Detail(string? body) =>
        new("00001", "Mails", null, "graph", null, null, "proposed", null, "s",
            [], null, null, body, [], []);

    private static RequestActionDto Action(string? payload) =>
        new("action-01", "wiki.create_entry", "proposed", "s", payload, null, null, null);

    private static RequestDetailTab Tab(string? body) =>
        new() { TaskType = "Mails", Id = "00001", Detail = Detail(body) };

    private static readonly IReadOnlyList<SkillFieldDefinitionDto> PrefillSchema =
    [
        new("title", "Title", "text", false, null, null, null, null),
        new("body", "Body", "markdown", false, null, null, null, null),
    ];

    // -- the schema-driven recognition rule ------------------------------------------------

    [Theory]
    [InlineData("textarea", true)]
    [InlineData("markdown", true)]
    [InlineData("text", false)] // single-line — NOT body-like
    [InlineData("json", false)]
    [InlineData("number", false)]
    [InlineData("date", false)]
    public void IsBodyLike_SchemaTypeDrivesTheRule(string type, bool expected) =>
        Assert.Equal(expected, ActionCardSync.IsBodyLike(Field("f", type)));

    [Theory]
    [InlineData("body", "text", false)]    // name says body — the TYPE decides
    [InlineData("text", "textarea", true)] // name says text — the TYPE decides
    public void IsBodyLike_IsNeverNameDriven(string key, string type, bool expected) =>
        Assert.Equal(expected, ActionCardSync.IsBodyLike(Field(key, type)));

    // -- the cap (schema maxLength ONLY — the per-handler caps stay execution-time) -------

    [Fact]
    public void BodyPrefill_CapsAtTheSchemaMaxLength()
    {
        var body = new string('x', 1500);

        var prefilled = ActionCardSync.BodyPrefill(
            Field("text", "textarea", maxLength: 1000), body);

        Assert.Equal(new string('x', 1000), prefilled);
    }

    [Fact]
    public void BodyPrefill_NoMaxLength_NoCap()
    {
        var body = new string('x', 5000);

        var prefilled = ActionCardSync.BodyPrefill(Field("body", "markdown"), body);

        Assert.Equal(5000, prefilled!.Length);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void BodyPrefill_EmptyBody_Null(string? body) =>
        Assert.Null(ActionCardSync.BodyPrefill(Field("body", "textarea"), body));

    [Fact]
    public void BodyPrefill_NonBodyLikeType_Null() =>
        Assert.Null(ActionCardSync.BodyPrefill(Field("title", "text"), "some body"));

    // -- Sync: the prefill rides the untouched-card rebuild --------------------------------

    [Fact]
    public void Sync_EmptyBodyLikeField_PrefilledFromTheRequestBody()
    {
        var tab = Tab("the full request body");

        var card = ActionCardSync.Sync(tab, Action("title: \"x\""), PrefillSchema);

        Assert.Equal("x", card.Fields["title"]);
        Assert.Equal("the full request body", card.Fields["body"]);
        Assert.Contains("body", card.PrefilledFromBody);
        Assert.DoesNotContain("title", card.PrefilledFromBody);
        Assert.False(card.Dirty); // the prefill is a suggestion — not a user edit
    }

    [Fact]
    public void Sync_PayloadValue_WinsOverThePrefill()
    {
        var tab = Tab("the full request body");

        var card = ActionCardSync.Sync(
            tab, Action("title: \"x\"\nbody: \"filled\""), PrefillSchema);

        Assert.Equal("filled", card.Fields["body"]);
        Assert.Empty(card.PrefilledFromBody);
    }

    [Fact]
    public void Sync_SchemaDefault_WinsOverThePrefill()
    {
        var schema = new[] { Field("body", "markdown", defaultValue: "the default") };
        var tab = Tab("the full request body");

        var card = ActionCardSync.Sync(tab, Action("title: \"x\""), schema);

        Assert.Equal("the default", card.Fields["body"]);
        Assert.Empty(card.PrefilledFromBody);
    }

    [Fact]
    public void Sync_TextTypeField_NeverPrefilled_EvenWithABodyLikeName()
    {
        // The anti-name-driven pin: a field NAMED like a body with the single-line
        // type gets no prefill (the executor's rule — schema marker only).
        var schema = new[] { Field("body", "text") };
        var tab = Tab("the full request body");

        var card = ActionCardSync.Sync(tab, Action("title: \"x\""), schema);

        Assert.Equal("", card.Fields["body"]);
        Assert.Empty(card.PrefilledFromBody);
    }

    [Fact]
    public void Sync_UserClear_NeverSurvivesAsPrefill()
    {
        var tab = Tab("the full request body");
        var server = Action("title: \"x\"");
        var card = ActionCardSync.Sync(tab, server, PrefillSchema);

        // The user clears the prefilled field (the editor's OnFieldChanged
        // discipline: dirty + provenance key retired)…
        card.Fields["body"] = "";
        card.Dirty = true;
        card.PrefilledFromBody.Remove("body");

        // …and the server moves underneath: the dirty card keeps the user's clear —
        // the prefill must NOT come back (the executor fallback is the safety net).
        var moved = server with { Summary = "server v2" };
        var synced = ActionCardSync.Sync(tab, moved, PrefillSchema);

        Assert.Equal("", synced.Fields["body"]);
        Assert.DoesNotContain("body", synced.PrefilledFromBody);
    }

    [Fact]
    public void Sync_UntouchedResync_ReappliesThePrefill_WithTheCurrentBody()
    {
        var tab = Tab("body v1");
        var server = Action("title: \"x\"");

        var card = ActionCardSync.Sync(tab, server, PrefillSchema);
        Assert.Equal("body v1", card.Fields["body"]);

        // The request body changes while the card sits untouched (no server-side
        // action move): the rebuild reads the CURRENT detail body.
        tab.Detail = Detail("body v2");
        var synced = ActionCardSync.Sync(tab, server, PrefillSchema);

        Assert.Equal("body v2", synced.Fields["body"]);
        Assert.Contains("body", synced.PrefilledFromBody);
    }

    [Fact]
    public void Sync_SchemalessSkill_RawPayload_NoPrefill()
    {
        var tab = Tab("the full request body");
        var server = new RequestActionDto(
            "action-01", "NoAction", "proposed", "s", "raw: payload", null, null, null);

        var card = ActionCardSync.Sync(tab, server, null);

        Assert.True(card.RawPayload);
        Assert.Equal("raw: payload", card.RawPayloadText);
        Assert.Empty(card.PrefilledFromBody);
    }

    // -- review M1: a user clear survives the Save → dirty-false → re-Sync cycle -----

    [Fact]
    public void Sync_UserClear_SurvivesTheSaveResyncCycle_PrefillDoesNotComeBack()
    {
        // M1 regression pin: clear → Save ships the empty value (the server
        // validator drops the blank text field — the echoed payload carries no
        // body key) → success sets Dirty = false → the SSE echo re-syncs the
        // (now clean) card. Without the ClearedFromBody memory the untouched-
        // card rebuild would resurrect the prefill, and the next untouched Save
        // would re-ship what the user explicitly deleted.
        var tab = Tab("the full request body");
        var server = Action("title: \"x\"");
        var card = ActionCardSync.Sync(tab, server, PrefillSchema);
        Assert.Equal("the full request body", card.Fields["body"]);
        Assert.Contains("body", card.PrefilledFromBody);

        // The user clears the prefilled field (the OnFieldChanged discipline:
        // dirty + provenance retired + the clear remembered)…
        card.Fields["body"] = "";
        card.Dirty = true;
        card.PrefilledFromBody.Remove("body");
        card.ClearedFromBody.Add("body");

        // …Save succeeds and the card goes clean again…
        card.Dirty = false;

        // …the re-sync rebuilds the untouched card — the clear holds, the hint
        // (provenance set) stays absent.
        var synced = ActionCardSync.Sync(tab, server, PrefillSchema);

        Assert.Equal("", synced.Fields["body"]);
        Assert.DoesNotContain("body", synced.PrefilledFromBody); // hint absent
        Assert.Contains("body", synced.ClearedFromBody);         // the clear is remembered
    }

    [Fact]
    public void Sync_NonEmptyRefill_DropsTheClear_PrefillAllowedAgain()
    {
        // The counterpart: a non-empty edit RETRACTS the clear (the
        // OnFieldChanged discipline removes the key), so the suppression is
        // gone — an untouched rebuild with no server value may prefill again.
        var tab = Tab("the full request body");
        var server = Action("title: \"x\"");
        var card = ActionCardSync.Sync(tab, server, PrefillSchema);

        card.Fields["body"] = "";
        card.Dirty = true;
        card.PrefilledFromBody.Remove("body");
        card.ClearedFromBody.Add("body");

        // …then the user refills the field — non-empty → the clear retracts…
        card.Fields["body"] = "partial thought";
        card.ClearedFromBody.Remove("body");

        // …and with the card clean again and no server value for the field,
        // the prefill is allowed once more.
        card.Dirty = false;
        var synced = ActionCardSync.Sync(tab, server, PrefillSchema);

        Assert.Equal("the full request body", synced.Fields["body"]);
        Assert.Contains("body", synced.PrefilledFromBody);
        Assert.DoesNotContain("body", synced.ClearedFromBody);
    }

    [Fact]
    public void Sync_ServerFillsTheField_DropsTheClearedKey_SetStaysClean()
    {
        // Someone/something fills the field SERVER-side after the user cleared
        // it — the clear no longer applies: the key leaves the set and the
        // server value rides (no prefill needed anyway — the value is non-blank).
        var tab = Tab("the full request body");
        var server = Action("title: \"x\"");
        var card = ActionCardSync.Sync(tab, server, PrefillSchema);

        card.Fields["body"] = "";
        card.Dirty = true;
        card.PrefilledFromBody.Remove("body");
        card.ClearedFromBody.Add("body");
        card.Dirty = false; // save simulated

        var filled = server with { Payload = "title: \"x\"\nbody: \"filled elsewhere\"" };
        var synced = ActionCardSync.Sync(tab, filled, PrefillSchema);

        Assert.Equal("filled elsewhere", synced.Fields["body"]);
        Assert.DoesNotContain("body", synced.ClearedFromBody); // set stays clean
        Assert.Empty(synced.PrefilledFromBody);
    }

    [Fact]
    public void Sync_WhitespaceServerValue_KeepsTheClearInForce()
    {
        // A whitespace-only server value is still "empty" — the clear only
        // retires on a NON-BLANK value, so the prefill stays suppressed.
        var tab = Tab("the full request body");
        var server = Action("title: \"x\"");
        var card = ActionCardSync.Sync(tab, server, PrefillSchema);

        card.Fields["body"] = "";
        card.Dirty = true;
        card.PrefilledFromBody.Remove("body");
        card.ClearedFromBody.Add("body");
        card.Dirty = false;

        var whitespace = server with { Payload = "title: \"x\"\nbody: \"   \"" };
        var synced = ActionCardSync.Sync(tab, whitespace, PrefillSchema);

        Assert.Equal("   ", synced.Fields["body"]);        // the server's whitespace rides
        Assert.Contains("body", synced.ClearedFromBody);   // the clear stays in force
        Assert.DoesNotContain("body", synced.PrefilledFromBody);
    }

    // -- review M1/N1: the skill-change rebuild (context reset) ------------------------

    [Fact]
    public void SkillChange_ResetsBothProvenanceSets_ContextReset()
    {
        // The chosen lifecycle (pinned): a skill change is a CONTEXT RESET —
        // the old schema's prefill provenance AND the old schema's user clears
        // are dropped (old-schema keys must not suppress the new schema),
        // while non-blank same-key drafts still carry over untouched.
        var card = new ActionCardState();
        card.Fields["body"] = "carried over";
        card.PrefilledFromBody.Add("body");
        card.ClearedFromBody.Add("body");

        ActionCardSync.RebuildFieldsForSkillChange(card, null, PrefillSchema, "the full request body");

        Assert.Empty(card.PrefilledFromBody);
        Assert.Empty(card.ClearedFromBody);
        Assert.Equal("carried over", card.Fields["body"]); // non-blank same-key draft carries over
        Assert.False(card.RawPayload);
    }

    [Fact]
    public void SkillChange_OldClearDoesNotSuppressTheNewSchema_PrefillApplies()
    {
        // A key cleared under the OLD schema must not suppress the prefill of
        // the NEW schema's same-key field — the reset empties the set first.
        var card = new ActionCardState();
        card.Fields["body"] = "";         // blank draft (the old schema's clear)
        card.ClearedFromBody.Add("body"); // remembered under the old schema

        ActionCardSync.RebuildFieldsForSkillChange(card, null, PrefillSchema, "the full request body");

        Assert.DoesNotContain("body", card.ClearedFromBody); // reset
        Assert.Equal("the full request body", card.Fields["body"]); // prefill applies
        Assert.Contains("body", card.PrefilledFromBody);
    }

    [Fact]
    public void SkillChange_WhitespaceOnlyDraft_ReResolvesLikeEmpty_ReviewN1()
    {
        // N1 edge: a whitespace-only draft is EMPTY for the carry-over rule —
        // it re-resolves from the payload/default/prefill instead of staying
        // " " (the old IsNullOrEmpty rule let a stray space survive the
        // skill switch; one consistent whitespace test with Sync now).
        var card = new ActionCardState();
        card.Fields["body"] = " "; // whitespace-only draft

        ActionCardSync.RebuildFieldsForSkillChange(card, "other: \"1\"", PrefillSchema, "the full request body");

        Assert.Equal("the full request body", card.Fields["body"]); // prefilled, not " "
        Assert.Contains("body", card.PrefilledFromBody);
    }

    [Fact]
    public void SkillChange_SchemalessSkill_RawPayloadMode()
    {
        // The schema-less branch keeps the raw-payload compatibility mode and
        // leaves the field drafts untouched (provenance still reset).
        var card = new ActionCardState();
        card.Fields["old"] = "stays";
        card.PrefilledFromBody.Add("old");
        card.ClearedFromBody.Add("old");

        ActionCardSync.RebuildFieldsForSkillChange(card, null, null, "the full request body");

        Assert.True(card.RawPayload);
        Assert.Equal("stays", card.Fields["old"]); // fields untouched in raw mode
        Assert.Empty(card.PrefilledFromBody);
        Assert.Empty(card.ClearedFromBody);
    }

    // -- review N2: the truncation-flag match (leading space, final token) -------------

    private static RequestLogEventDto BodyResolved(string detail) =>
        new("2027-01-01T00:00:00Z", "executor", "action.body_resolved", null, "action-01", null, detail);

    [Fact]
    public void DescribeBodyResolution_KeyContainingTheWord_IsNotMarkedTruncated()
    {
        // N2 pin: a bare Contains("truncated") false-positived on a field key
        // containing the word — the flag matches " truncated" WITH the leading
        // space the executor emits, as the FINAL token (the assertions stay
        // language-independent: no truncated part means the label never rides).
        var rendered = RequestViewFormat.DescribeBodyResolution(
            BodyResolved("field=untruncated_field bytes=42"));

        Assert.Equal("untruncated_field · 42 B", rendered); // no third (truncated) part
    }

    [Fact]
    public void DescribeBodyResolution_ExecutorTruncatedFlag_IsMarkedTruncated()
    {
        var rendered = RequestViewFormat.DescribeBodyResolution(
            BodyResolved("field=body bytes=42 truncated"));

        Assert.StartsWith("body · 42 B · ", rendered, StringComparison.Ordinal); // the flag part rides
        Assert.NotEqual("body · 42 B", rendered);
    }
}

/// <summary>
/// <see cref="RequestViewFormat.SourceRefDisplay"/> — the detail header's source
/// reference: the kind prefix is stripped when the badge already states it, bare
/// 32-hex ids AND "<prefix>:<32hex>" ids are ellipsized to 8 chars (the title
/// tooltip carries the full value), everything else snippets at 40.
/// </summary>
public sealed class SourceRefDisplayTests
{
    [Theory]
    [InlineData("manual", "todo:d1ed32eb876d4903916c6bb9390b8c83", "todo:d1ed32eb…")]
    [InlineData("todo", "todo:d1ed32eb876d4903916c6bb9390b8c83", "d1ed32eb…")]
    [InlineData("graph", "d1ed32eb876d4903916c6bb9390b8c83", "d1ed32eb…")]
    [InlineData(null, "0123456789abcdef0123456789abcdef", "01234567…")]
    public void HexAndPrefixedHexAreEllipsized(string? kind, string reference, string expected) =>
        Assert.Equal(expected, RequestViewFormat.SourceRefDisplay(kind, reference));

    [Theory]
    [InlineData(null, "some free-form reference text", "some free-form reference text")]
    [InlineData("manual", "manual:short-ref", "short-ref")]
    [InlineData("todo", "todo:not-hex-at-all", "not-hex-at-all")]
    public void NonHexReferencesPassThrough(string? kind, string reference, string expected) =>
        Assert.Equal(expected, RequestViewFormat.SourceRefDisplay(kind, reference));

    [Fact]
    public void LongNonHexReferencesSnippetAt40()
    {
        var longRef = new string('x', 60);
        var display = RequestViewFormat.SourceRefDisplay(null, longRef);
        Assert.Equal(40, display.Length); // Snippet: 39 chars + the ellipsis
        Assert.StartsWith(new string('x', 39), display);
        Assert.EndsWith("…", display);
    }
}
