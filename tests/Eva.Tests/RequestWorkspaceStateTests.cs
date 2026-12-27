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
