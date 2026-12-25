using Eva.Backend.Services.Actions;
using Eva.Backend.Services.Skills;
using Eva.Backend.Services.Storage.Vault;

namespace Eva.Tests;

/// <summary>
/// The vault skill contract (§6.10/SPECS2 §6.2): Skill.md parsing/serialization
/// (tolerant — never throws, the 10B-m3 lesson), the taskTypes vocabulary (`[*]`
/// wildcard, list forms, snake_case aliases), the folder-name identity rule, and the
/// v1 defaults (8 skills, implementedBy = the registered ActionHandlerIds).
/// </summary>
public sealed class SkillContractTests
{
    private const string ValidSkill = """
        ---
        name: WikiCreateEntry
        purpose: Create a wiki entry from a request
        whenToUse: when a request needs durable documentation
        taskTypes: [Mails, JiraBlockers]
        implementedBy: wiki.create_entry
        ---

        # Skill: WikiCreateEntry

        ## Input contract
        YAML payload with title, body, tags.

        ## Validation rules
        - title must not be empty

        ## Safety
        Inbox only — never accepted directly.
        """;

    // -- parsing: valid ---------------------------------------------------------------

    [Fact]
    public void Parse_ValidSkill_ExtractsFrontmatterAndSections()
    {
        var skill = SkillFiles.Parse(ValidSkill, "WikiCreateEntry", "skills/WikiCreateEntry/Skill.md");

        Assert.NotNull(skill);
        Assert.Equal("WikiCreateEntry", skill!.Name);
        Assert.Equal("Create a wiki entry from a request", skill.Purpose);
        Assert.Equal("when a request needs durable documentation", skill.WhenToUse);
        Assert.Equal(["Mails", "JiraBlockers"], skill.TaskTypes);
        Assert.Equal("wiki.create_entry", skill.ImplementedBy);
        Assert.Equal("YAML payload with title, body, tags.", skill.InputContract);
        Assert.Equal("- title must not be empty", skill.ValidationRules);
        Assert.Equal("Inbox only — never accepted directly.", skill.Safety);
        Assert.Equal("skills/WikiCreateEntry/Skill.md", skill.Path);
    }

    [Fact]
    public void Parse_MissingName_FallsBackToFolderName()
    {
        var skill = SkillFiles.Parse("""
            ---
            purpose: no name field
            implementedBy: text.copy
            ---
            """, "TextCopy", "skills/TextCopy/Skill.md");

        Assert.NotNull(skill);
        Assert.Equal("TextCopy", skill!.Name); // the folder is canonical
        Assert.Equal("no name field", skill.Purpose);
    }

    [Fact]
    public void Parse_SnakeCaseAliases_Accepted()
    {
        var skill = SkillFiles.Parse("""
            ---
            name: Snake
            when_to_use: alias check
            task_types: [Mails]
            implemented_by: text.copy
            ---
            """, "Snake", "skills/Snake/Skill.md");

        Assert.NotNull(skill);
        Assert.Equal("alias check", skill!.WhenToUse);
        Assert.Equal(["Mails"], skill.TaskTypes);
        Assert.Equal("text.copy", skill.ImplementedBy);
    }

    // -- parsing: tolerant (never throws — the caller skips) ---------------------------

    [Fact]
    public void Parse_FrontmatterNameDisagreeingWithFolder_ReturnsNull()
    {
        // Identity: the folder is canonical (§6.10 "name must match the folder").
        var skill = SkillFiles.Parse(ValidSkill, "DifferentFolder", "skills/DifferentFolder/Skill.md");
        Assert.Null(skill);
    }

    [Fact]
    public void Parse_MissingImplementedBy_ReturnsNull()
    {
        // The skills cache requires implemented_by NOT NULL (§6.7) — skip such files.
        var skill = SkillFiles.Parse("""
            ---
            name: NoHandler
            purpose: nothing wired
            ---
            """, "NoHandler", "skills/NoHandler/Skill.md");
        Assert.Null(skill);
    }

    [Fact]
    public void Parse_EmptyOrInvalidFolder_ReturnsNull()
    {
        Assert.Null(SkillFiles.Parse(ValidSkill, "", "skills//Skill.md"));
        Assert.Null(SkillFiles.Parse(ValidSkill, "..", "skills/../Skill.md"));
        Assert.Null(SkillFiles.Parse("", "Valid", "skills/Valid/Skill.md"));
    }

    // -- taskTypes vocabulary ----------------------------------------------------------

    [Fact]
    public void ParseTaskTypes_WildcardListAndBareForms()
    {
        Assert.Equal(["*"], SkillFiles.ParseTaskTypes("[*]"));
        Assert.Equal(["Mails"], SkillFiles.ParseTaskTypes("[Mails]"));
        Assert.Equal(["Mails", "Jira"], SkillFiles.ParseTaskTypes("[Mails, Jira]"));
        Assert.Equal(["Mails", "Jira"], SkillFiles.ParseTaskTypes("Mails, Jira")); // bare comma list
        Assert.Equal(["Mails"], SkillFiles.ParseTaskTypes("Mails")); // bare scalar
        Assert.Empty(SkillFiles.ParseTaskTypes("[]"));
        Assert.Empty(SkillFiles.ParseTaskTypes(null));
        Assert.Empty(SkillFiles.ParseTaskTypes("  "));
    }

    [Fact]
    public void FormatTaskTypes_RoundTrips_WithWildcardPrecedence()
    {
        Assert.Equal("[*]", SkillFiles.FormatTaskTypes(["*"]));
        Assert.Equal("[*]", SkillFiles.FormatTaskTypes(["Mails", "*"])); // wildcard wins
        Assert.Equal("[Mails, Jira]", SkillFiles.FormatTaskTypes(["Mails", "Jira"]));
        Assert.Equal("[]", SkillFiles.FormatTaskTypes([]));
    }

    // -- serialization round-trip ------------------------------------------------------

    [Fact]
    public void Serialize_Parse_RoundTrips()
    {
        var original = new SkillRecord(
            "TodoCreate", "Create a todo", "when follow-up work appears",
            ["Mails", "Voice"], "todo.create",
            "title (required), body", "title must not be empty", "never deletes",
            "skills/TodoCreate/Skill.md");

        var text = SkillFiles.Serialize(original);
        var parsed = SkillFiles.Parse(text, "TodoCreate", "skills/TodoCreate/Skill.md");

        Assert.NotNull(parsed);
        Assert.Equal(original.Name, parsed!.Name);
        Assert.Equal(original.Purpose, parsed.Purpose);
        Assert.Equal(original.WhenToUse, parsed.WhenToUse);
        Assert.Equal(original.TaskTypes, parsed.TaskTypes);
        Assert.Equal(original.ImplementedBy, parsed.ImplementedBy);
        Assert.Equal(original.InputContract, parsed.InputContract);
        Assert.Equal(original.ValidationRules, parsed.ValidationRules);
        Assert.Equal(original.Safety, parsed.Safety);
    }

    [Fact]
    public void Serialize_QuotesArbitraryText_RoundTrips()
    {
        // purpose/whenToUse may contain quotes, newlines and colons — Frontmatter.Quote
        // keeps them on one physical line and Unquote resolves them exactly.
        var tricky = "say \"hi\": multi\nline; colon: inside";
        var skill = new SkillRecord("Tricky", tricky, tricky, ["*"], "text.copy", "", "", "", "skills/Tricky/Skill.md");

        var parsed = SkillFiles.Parse(SkillFiles.Serialize(skill), "Tricky", "skills/Tricky/Skill.md");

        Assert.NotNull(parsed);
        Assert.Equal(tricky, parsed!.Purpose);
        Assert.Equal(tricky, parsed.WhenToUse);
    }

    // -- AppliesTo / HasResolvableImplementation ----------------------------------------

    [Fact]
    public void AppliesTo_WildcardAndNamedTypes_CaseInsensitive()
    {
        var all = new SkillRecord("A", "", "", ["*"], "text.copy", "", "", "", "skills/A/Skill.md");
        Assert.True(all.AppliesTo("Mails"));
        Assert.True(all.AppliesTo("Anything"));

        var named = new SkillRecord("B", "", "", ["Mails"], "text.copy", "", "", "", "skills/B/Skill.md");
        Assert.True(named.AppliesTo("Mails"));
        Assert.True(named.AppliesTo("mails")); // case-insensitive authoring forgiveness
        Assert.False(named.AppliesTo("Jira"));
    }

    [Fact]
    public void HasResolvableImplementation_RegisteredHandlersAndNoActionSentinel()
    {
        Assert.True(new SkillRecord("A", "", "", [], ActionHandlerIds.TodoCreate, "", "", "", "").HasResolvableImplementation);
        Assert.True(new SkillRecord("B", "", "", [], SkillRecord.NoActionImplementedBy, "", "", "", "").HasResolvableImplementation);
        Assert.True(new SkillRecord("C", "", "", [], ActionHandlerIds.JiraCreateIssue, "", "", "", "").HasResolvableImplementation); // Wave 7a: registered
        Assert.False(new SkillRecord("D", "", "", [], "nonsense", "", "", "", "").HasResolvableImplementation);
    }

    // -- SkillNames validation -----------------------------------------------------------

    [Fact]
    public void SkillNames_AcceptsV1Shapes_RejectsUnsafe()
    {
        Assert.True(SkillNames.IsValid("todo.create"));
        Assert.True(SkillNames.IsValid("NoAction"));
        Assert.True(SkillNames.IsValid("my-skill_2"));
        Assert.False(SkillNames.IsValid(null));
        Assert.False(SkillNames.IsValid(""));
        Assert.False(SkillNames.IsValid("."));
        Assert.False(SkillNames.IsValid(".."));
        Assert.False(SkillNames.IsValid("a/b"));
        Assert.False(SkillNames.IsValid("a\\b"));
        Assert.False(SkillNames.IsValid(" lead"));
        Assert.False(SkillNames.IsValid(new string('x', SkillNames.MaxNameLength + 1)));
    }

    // -- the v1 defaults (§6.8 handler table = the v1 skill implementations) ---------------

    [Fact]
    public void SkillDefaults_AreTheTwelveContracts_WithRegisteredHandlerIds()
    {
        Assert.Equal(12, SkillDefaults.All.Count);

        var names = SkillDefaults.All.Select(s => s.Name).ToList();
        Assert.Contains("todo.create", names);
        Assert.Contains("todo.schedule_reminder", names);
        Assert.Contains("wiki.create_entry", names);
        Assert.Contains("text.copy", names);
        Assert.Contains("url.open", names);
        Assert.Contains("mail.draft", names);
        Assert.Contains("teams.draft", names);
        Assert.Contains("jira.tempo.submit", names);  // Wave 6 (§16 row 1092)
        Assert.Contains("worklog.report", names);     // Wave 6 (§16 row 1092)
        Assert.Contains("todo.document", names);      // Wave 6 (ToBeDocumented manual intake)
        Assert.Contains("jira.create_issue", names);  // Wave 7a (§14.1 row 7)
        Assert.Contains(SkillRecord.NoActionName, names);

        // The Wave-6 contracts are task-type SCOPED (the proposal gate never matches
        // them for foreign types); everything else stays the v1 [*] wildcard.
        var scoped = new HashSet<string>(StringComparer.Ordinal)
            { "jira.tempo.submit", "worklog.report", "todo.document" };

        foreach (var skill in SkillDefaults.All)
        {
            Assert.True(SkillNames.IsValid(skill.Name), $"{skill.Name} must be a valid folder name");
            Assert.Equal(skill.Name, skill.Name.Trim());
            if (scoped.Contains(skill.Name))
            {
                Assert.DoesNotContain(SkillRecord.AllTaskTypesMarker, skill.TaskTypes);
                Assert.All(skill.TaskTypes, t => Assert.False(string.IsNullOrWhiteSpace(t)));
            }
            else
            {
                Assert.Contains(SkillRecord.AllTaskTypesMarker, skill.TaskTypes); // v1: applies everywhere
            }
            Assert.False(string.IsNullOrWhiteSpace(skill.Purpose));
            Assert.False(string.IsNullOrWhiteSpace(skill.WhenToUse));

            if (skill.Name == SkillRecord.NoActionName)
            {
                Assert.Equal(SkillRecord.NoActionImplementedBy, skill.ImplementedBy);
                Assert.True(skill.HasResolvableImplementation);
            }
            else
            {
                // implementedBy is EXACTLY a registered ActionHandlerIds value.
                Assert.True(ActionHandlerIds.IsKnown(skill.ImplementedBy),
                    $"{skill.Name} must resolve to a registered handler, got '{skill.ImplementedBy}'");
                Assert.True(skill.HasResolvableImplementation);
            }
        }

        // No duplicate names.
        Assert.Equal(names.Count, names.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void SkillDefaults_EveryDefault_SerializesAndReparses()
    {
        foreach (var skill in SkillDefaults.All)
        {
            var text = SkillFiles.Serialize(skill);
            var parsed = SkillFiles.Parse(text, skill.Name, $"skills/{skill.Name}/Skill.md");
            Assert.NotNull(parsed);
            Assert.Equal(skill.Name, parsed!.Name);
            Assert.Equal(skill.ImplementedBy, parsed.ImplementedBy);
            Assert.Equal(skill.TaskTypes, parsed.TaskTypes);
        }
    }
}
