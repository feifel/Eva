using System.Text.Json;
using Eva.Backend.Services.Skills;

namespace Eva.Tests;

/// <summary>
/// Wave 12 (Phase 5) — the machine-readable skill field schema: the tolerant
/// <c>## Field schema</c> parser/writer, the code-default resolver and the typed
/// field validator. All pure unit tests (no vault, no host).
/// </summary>
public sealed class SkillFieldSchemaTests
{
    private static SkillRecord Skill(
        IReadOnlyList<SkillFieldDefinition>? fields = null,
        string name = "test.skill") =>
        new(name, "purpose", "when", ["Mails"], "todo.create",
            "input", "rules", "safety", "skills/test/Skill.md", null, fields);

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;

    // -- serialize / parse round-trip -----------------------------------------------------------------

    [Fact]
    public void Serialize_ProducesFencedYaml_WithAllFieldAttributes()
    {
        var fields = new[]
        {
            new SkillFieldDefinition("title", "Title", "text", Required: true, MaxLength: 200),
            new SkillFieldDefinition("body", "Body", "markdown", Default: "hint text",
                Hint: "use markdown"),
            new SkillFieldDefinition("target", "Target", "text", Allowed: ["wiki", "easystep"]),
        };

        var block = SkillFieldSchema.Serialize(fields);

        Assert.StartsWith("```yaml\n", block, StringComparison.Ordinal);
        Assert.EndsWith("```", block, StringComparison.Ordinal);
        Assert.Contains("- key: \"title\"", block, StringComparison.Ordinal);
        Assert.Contains("  type: text", block, StringComparison.Ordinal);
        Assert.Contains("  required: true", block, StringComparison.Ordinal);
        Assert.Contains("  maxLength: 200", block, StringComparison.Ordinal);
        Assert.Contains("  default: \"hint text\"", block, StringComparison.Ordinal);
        Assert.Contains("  allowed: [\"wiki\", \"easystep\"]", block, StringComparison.Ordinal);
    }

    [Fact]
    public void RoundTrip_SurvivesQuotedValues_MultiLineDefaults_AndCommaAllowed()
    {
        var fields = new[]
        {
            new SkillFieldDefinition("body", "Body", "textarea",
                Default: "line one\nline two", Hint: "says: \"hi\", truly"),
            new SkillFieldDefinition("tags", "Tags", "text",
                Allowed: ["a, b", "c"]),
        };

        var block = SkillFieldSchema.Serialize(fields);
        var parsed = SkillFieldSchema.TryParse("## Field schema\n\n" + block, out var error);

        Assert.Null(error);
        Assert.NotNull(parsed);
        Assert.Equal(2, parsed!.Count);
        Assert.Equal("line one\nline two", parsed[0].Default);
        Assert.Equal("says: \"hi\", truly", parsed[0].Hint);
        Assert.Equal(["a, b", "c"], parsed[1].Allowed);
    }

    [Fact]
    public void RoundTrip_AllowedValueWithEmbeddedQuotes_SurvivesSerializeAndParse()
    {
        // Review m3: Frontmatter.Quote escapes a literal quote as \" — the inline
        // list state machine must CONSUME the backslash escape inside a quoted
        // run instead of flipping the quote state on the escaped character, or
        // the real comma delimiter counts as "inside quotes" and the whole list
        // collapses into one mangled entry.
        var fields = new[]
        {
            new SkillFieldDefinition("target", "Target", "text",
                Allowed: ["a \"b\"", "c, d"]),
        };

        var block = SkillFieldSchema.Serialize(fields);
        var parsed = SkillFieldSchema.TryParse("## Field schema\n\n" + block, out var error);

        Assert.Null(error);
        Assert.NotNull(parsed);
        Assert.Equal(["a \"b\"", "c, d"], parsed![0].Allowed);
    }

    [Fact]
    public void TryParse_SkillRecordRoundTrip_ViaSerializeAndParse()
    {
        var fields = new[]
        {
            new SkillFieldDefinition("title", "Title", "text", Required: true, MaxLength: 255),
            new SkillFieldDefinition("done", "Done", "boolean", Default: "false"),
        };
        var skill = Skill(fields);

        var text = SkillFiles.Serialize(skill);
        var reparsed = SkillFiles.Parse(text, "test.skill", "skills/test.skill/Skill.md");

        Assert.NotNull(reparsed);
        Assert.NotNull(reparsed!.Fields);
        Assert.Equal(2, reparsed.Fields!.Count);
        Assert.Equal("title", reparsed.Fields[0].Key);
        Assert.True(reparsed.Fields[0].Required);
        Assert.Equal(255, reparsed.Fields[0].MaxLength);
        Assert.Equal("false", reparsed.Fields[1].Default);
    }

    // -- tolerant degrade (the 10B-m3 discipline) ------------------------------------------------------

    [Fact]
    public void TryParse_NoSection_YieldsNullWithoutError()
    {
        var parsed = SkillFieldSchema.TryParse("## Input contract\n\nnothing here", out var error);
        Assert.Null(parsed);
        Assert.Null(error); // absent is NOT malformed
    }

    [Theory]
    [InlineData("## Field schema\n\nno fence at all")]                       // no fenced block
    [InlineData("## Field schema\n\n```yaml\n- label: no key here\n```\n")]  // missing key
    [InlineData("## Field schema\n\n```yaml\n- key: x\n  type: weird\n```\n")] // unknown type
    [InlineData("## Field schema\n\n```yaml\n- key: x\n  type: text\n  required: maybe\n```\n")]
    [InlineData("## Field schema\n\n```yaml\n- key: x\n  type: text\n  maxLength: zero\n```\n")]
    [InlineData("## Field schema\n\n```yaml\n- key: x\n  type: text\n  allowed: []\n```\n")]
    [InlineData("## Field schema\n\nkey: x\n")]                              // not a list
    public void TryParse_Malformed_YieldsNullWithError(string body)
    {
        var parsed = SkillFieldSchema.TryParse(body, out var error);
        Assert.Null(parsed);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void TryParse_EmptyWellFormedBlock_YieldsEmptySchema()
    {
        // An explicit "no fields" schema (the NoAction shape) — empty, NOT null.
        var parsed = SkillFieldSchema.TryParse(
            "## Field schema\n\n```yaml\n\n```", out var error);
        Assert.Null(error);
        Assert.NotNull(parsed);
        Assert.Empty(parsed!);
    }

    [Fact]
    public void SkillFiles_Parse_MalformedSchema_SkillStillParses_FieldsNull()
    {
        var text = """
            ---
            name: broken.schema
            implementedBy: todo.create
            ---

            # Skill: broken.schema

            ## Field schema

            ```yaml
            - key: x
              type: NOT-A-TYPE
            ```
            """;
        var record = SkillFiles.Parse(text, "broken.schema", "skills/broken.schema/Skill.md");

        Assert.NotNull(record); // the skill works — only the schema degrades
        Assert.Null(record!.Fields);
    }

    // -- the code-default resolver ----------------------------------------------------------------------

    [Fact]
    public void Resolve_BuiltInWithoutVaultSchema_FallsBackToCodeDefaults()
    {
        var vaultSkill = Skill(null, name: "todo.create"); // no ## Field schema in the file

        var resolved = SkillSchemaResolver.Resolve(vaultSkill);

        Assert.NotNull(resolved);
        Assert.Contains(resolved!, f => f.Key == "title" && f.Required);
    }

    [Fact]
    public void Resolve_VaultSchemaWins_OverCodeDefaults()
    {
        var vaultFields = new[] { new SkillFieldDefinition("custom", "Custom", "text") };
        var vaultSkill = Skill(vaultFields, name: "todo.create");

        var resolved = SkillSchemaResolver.Resolve(vaultSkill);

        Assert.Same(vaultFields, resolved);
    }

    [Fact]
    public void Resolve_UserSkillWithoutSchema_YieldsNull()
    {
        var resolved = SkillSchemaResolver.Resolve(Skill(null, name: "my.custom.skill"));
        Assert.Null(resolved);
    }

    [Fact]
    public void SkillDefaults_EveryBuiltInCarriesAFieldSchema()
    {
        foreach (var skill in SkillDefaults.All)
            Assert.NotNull(skill.Fields); // v1 contracts are typed from day one
    }

    // -- the validator ---------------------------------------------------------------------------------

    private static readonly IReadOnlyList<SkillFieldDefinition> Schema =
    [
        new("title", "Title", "text", Required: true, MaxLength: 10),
        new("body", "Body", "textarea"),
        new("email", "To", "email"),
        new("url", "URL", "url"),
        new("due", "Due", "date"),
        new("at", "At", "datetime"),
        new("count", "Count", "number"),
        new("flag", "Flag", "boolean", Default: "false"),
        new("doc", "Doc", "json"),
        new("target", "Target", "text", Allowed: ["wiki", "easystep"]),
    ];

    private static Dictionary<string, JsonElement> Fields(
        params (string Key, JsonElement Value)[] entries) =>
        entries.ToDictionary(e => e.Key, e => e.Value, StringComparer.Ordinal);

    [Fact]
    public void Validate_HappyPath_ReturnsEffectiveValuesInSchemaOrder()
    {
        var fields = Fields(
            ("title", Json("\"hello\"")),
            ("count", Json("42")),
            ("flag", Json("true")));

        var effective = SkillFieldValidator.Validate(Schema, fields);

        Assert.Equal("hello", effective["title"]);
        Assert.Equal("42", effective["count"]);
        Assert.Equal("true", effective["flag"]); // boolean stringified for flat YAML
        Assert.Equal(3, effective.Count); // absent optional fields stay out
    }

    [Fact]
    public void Validate_AppliesDefaults_WhenFieldAbsent()
    {
        var effective = SkillFieldValidator.Validate(Schema, Fields(("title", Json("\"t\""))));
        Assert.Equal("false", effective["flag"]); // the schema default
    }

    [Fact]
    public void Validate_BlankOptionalNonText_TreatedAsAbsent_DefenseInDepth()
    {
        // Review M1 (the server-side half): the UI ships "" for untouched
        // optional number/date/datetime/json/email/url fields (and a blank
        // boolean rides as ""). The validator treats a blank NON-text value as
        // ABSENT — no type 400 — and still applies the schema default (flag).
        // Text fields keep the old behaviour: a blank optional text drops out,
        // a blank REQUIRED text throws.
        var effective = SkillFieldValidator.Validate(Schema, Fields(
            ("title", Json("\"t\"")),
            ("due", Json("\"\"")),
            ("count", Json("\"  \"")),   // whitespace-only counts as blank
            ("doc", Json("\"\"")),
            ("email", Json("\"\"")),
            ("url", Json("\"\"")),
            ("flag", Json("\"\"")),
            ("body", Json("\"\""))));    // textarea — old path, still drops out

        Assert.Equal("t", effective["title"]);
        Assert.False(effective.ContainsKey("due"));
        Assert.False(effective.ContainsKey("count"));
        Assert.False(effective.ContainsKey("doc"));
        Assert.False(effective.ContainsKey("email"));
        Assert.False(effective.ContainsKey("url"));
        Assert.Equal("false", effective["flag"]); // blank → absent → schema default
        Assert.False(effective.ContainsKey("body"));

        // a blank REQUIRED text field still throws (unchanged)
        var ex = Assert.Throws<ArgumentException>(() =>
            SkillFieldValidator.Validate(Schema, Fields(("title", Json("\"\"")))));
        Assert.Contains("is required", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_RequiredMissing_Throws()
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            SkillFieldValidator.Validate(Schema, Fields(("body", Json("\"b\"")))));
        Assert.Contains("title", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_UnknownKey_Throws()
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            SkillFieldValidator.Validate(Schema, Fields(
                ("title", Json("\"t\"")), ("surprise", Json("\"x\"")))));
        Assert.Contains("unknown field key", ex.Message, StringComparison.Ordinal);
        Assert.Contains("surprise", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_MaxLength_Exceeded_Throws()
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            SkillFieldValidator.Validate(Schema, Fields(
                ("title", Json("\"0123456789A\""))))); // 11 > 10
        Assert.Contains("maximum length", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("\"a,b\"")]   // not in the allowed set
    [InlineData("\"WIKI\"")]  // case-sensitive
    public void Validate_Allowed_Violation_Throws(string json)
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            SkillFieldValidator.Validate(Schema, Fields(
                ("title", Json("\"t\"")), ("target", Json(json)))));
        Assert.Contains("not allowed", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("\"abc\"")]    // number expected
    [InlineData("true")]
    public void Validate_Number_TypeMismatch_Throws(string json)
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            SkillFieldValidator.Validate(Schema, Fields(
                ("title", Json("\"t\"")), ("count", Json(json)))));
        Assert.Contains("must be a number", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("123")]          // boolean expected
    [InlineData("\"yes-please\"")]
    public void Validate_Boolean_TypeMismatch_Throws(string json)
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            SkillFieldValidator.Validate(Schema, Fields(
                ("title", Json("\"t\"")), ("flag", Json(json)))));
        Assert.Contains("must be a boolean", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_Boolean_AcceptsNativeAndStringForms()
    {
        Assert.Equal("true", SkillFieldValidator.Validate(Schema, Fields(
            ("title", Json("\"t\"")), ("flag", Json("true"))))["flag"]);
        Assert.Equal("false", SkillFieldValidator.Validate(Schema, Fields(
            ("title", Json("\"t\"")), ("flag", Json("\"false\""))))["flag"]);
    }

    [Theory]
    [InlineData("\"not-an-email\"")]
    [InlineData("\"two@@chars.com\"")]
    [InlineData("\"no spaces ok@bad domain.com\"")]
    public void Validate_Email_RejectsBadAddresses(string json)
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            SkillFieldValidator.Validate(Schema, Fields(
                ("title", Json("\"t\"")), ("email", Json(json)))));
        Assert.Contains("e-mail", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_Email_AcceptsGoodAddress()
    {
        var effective = SkillFieldValidator.Validate(Schema, Fields(
            ("title", Json("\"t\"")), ("email", Json("\"user@example.com\""))));
        Assert.Equal("user@example.com", effective["email"]);
    }

    [Theory]
    [InlineData("\"ftp://example.com\"")]  // scheme guard (url.open contract)
    [InlineData("\"javascript:alert(1)\"")]
    public void Validate_URL_RejectsNonHttp(string json)
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            SkillFieldValidator.Validate(Schema, Fields(
                ("title", Json("\"t\"")), ("url", Json(json)))));
        Assert.Contains("http(s)", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("\"yesterday\"")]   // not ISO-8601
    public void Validate_Date_RejectsNonIsoString(string json)
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            SkillFieldValidator.Validate(Schema, Fields(
                ("title", Json("\"t\"")), ("due", Json(json)))));
        Assert.Contains("ISO-8601", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_Date_RejectsNonString()
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            SkillFieldValidator.Validate(Schema, Fields(
                ("title", Json("\"t\"")), ("due", Json("123")))));
        Assert.Contains("must be a string", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_Json_AcceptsObjectArrayAndJsonText_RejectsGarbage()
    {
        Assert.Equal("{\"a\":1}", SkillFieldValidator.Validate(Schema, Fields(
            ("title", Json("\"t\"")), ("doc", Json("{\"a\":1}"))))["doc"]);
        Assert.Equal("[1,2]", SkillFieldValidator.Validate(Schema, Fields(
            ("title", Json("\"t\"")), ("doc", Json("[1,2]"))))["doc"]);

        var badJson = Json("\"{not json\"");
        var ex = Assert.Throws<ArgumentException>(() =>
            SkillFieldValidator.Validate(Schema, Fields(
                ("title", Json("\"t\"")), ("doc", badJson))));
        Assert.Contains("not valid JSON", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void StringifyFreeForm_PassesScalarsThrough_RawJsonForObjectValues()
    {
        var free = SkillFieldValidator.StringifyFreeForm(Fields(
            ("title", Json("\"plain\"")),
            ("count", Json("7")),
            ("nested", Json("{\"a\":1}")),
            ("skip", Json("null"))));

        Assert.Equal("plain", free["title"]);
        Assert.Equal("7", free["count"]);
        Assert.Equal("{\"a\":1}", free["nested"]);
        Assert.False(free.ContainsKey("skip")); // null drops
        Assert.Equal(3, free.Count);
    }
}