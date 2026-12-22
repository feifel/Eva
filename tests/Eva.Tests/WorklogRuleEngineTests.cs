using Eva.Backend.Services.Worklog;
using Microsoft.Extensions.Configuration;

namespace Eva.Tests;

/// <summary>
/// Stage-0 rule engine (§6.1): first match wins, no match → null (fall through to
/// stage 1), case-insensitive patterns, optional process gate, invalid config patterns
/// are inert (never fatal).
/// </summary>
public sealed class WorklogRuleEngineTests
{
    private static WorklogRule Rule(
        string project, string titleRegex, string? processRegex = null,
        string? task = null, string? activity = null) =>
        new(project, task, activity, titleRegex, processRegex)
        {
            TitleRegex = new System.Text.RegularExpressions.Regex(
                titleRegex, System.Text.RegularExpressions.RegexOptions.IgnoreCase),
            ProcessRegex = processRegex is null
                ? null
                : new System.Text.RegularExpressions.Regex(
                    processRegex, System.Text.RegularExpressions.RegexOptions.IgnoreCase),
        };

    [Fact]
    public void Match_FirstMatchingRuleWins()
    {
        var engine = WorklogTestRig.Engine(
            Rule("Eva", "rider"),
            Rule("Other", "rider|code")); // also matches, but comes second

        var match = engine.Match("Eva — Rider 2025.3", "rider");

        Assert.NotNull(match);
        Assert.Equal("Eva", match!.Project); // first match wins, deterministic
        Assert.Equal("rider", match.Rule.TitleRegexSource);
    }

    [Fact]
    public void Match_NoMatch_ReturnsNull()
    {
        var engine = WorklogTestRig.Engine(Rule("Eva", "rider"));

        Assert.Null(engine.Match("Spotify — free", "spotify"));
        Assert.Null(engine.Match(null, "rider")); // no title → nothing can match
        Assert.Null(engine.Match("   ", "rider"));
    }

    [Fact]
    public void Match_IsCaseInsensitive()
    {
        var engine = WorklogTestRig.Engine(Rule("Eva", "rider"));

        Assert.NotNull(engine.Match("RIDER — SOLUTIONS", "Rider"));
        Assert.NotNull(engine.Match("my rider window", "rider"));
    }

    [Fact]
    public void Match_ProcessRegex_GatesTheMatch()
    {
        var engine = WorklogTestRig.Engine(
            Rule("Terminal work", "terminal", processRegex: "^(wt|xterm|konsole)$"));

        // Title matches but the process gate does not → no match.
        Assert.Null(engine.Match("Windows Terminal — something else", "powershell"));
        // Title matches but the process is null → no match (gate requires a process).
        Assert.Null(engine.Match("Terminal — anything", null));
        // Title + process match → match.
        Assert.NotNull(engine.Match("Terminal — wt", "wt"));
        Assert.NotNull(engine.Match("Terminal — konsole", "konsole"));
        // Title does not match at all → no match.
        Assert.Null(engine.Match("Some other window", "konsole"));
    }

    [Fact]
    public void Match_RuleCarriesTaskAndActivity()
    {
        var engine = WorklogTestRig.Engine(
            Rule("Eva", "rider", task: "Phase 4 pipeline", activity: "coding"));

        var match = engine.Match("Rider", "rider");

        Assert.Equal("Phase 4 pipeline", match!.Task);
        Assert.Equal("coding", match.Activity);
    }

    [Fact]
    public void Bind_ParsesRulesAndClampsTickSeconds()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Worklog:TickSeconds"] = "5",
            ["Worklog:Rules:0:Project"] = "Eva",
            ["Worklog:Rules:0:TitleRegex"] = "rider",
            ["Worklog:Rules:0:Task"] = "backend",
            ["Worklog:Rules:0:Activity"] = "CODING",
            ["Worklog:Rules:1:Project"] = "", // no project → dropped
            ["Worklog:Rules:1:TitleRegex"] = "whatever",
            ["Worklog:Rules:2:Project"] = "Broken",
            ["Worklog:Rules:2:TitleRegex"] = "([unclosed", // invalid regex → inert
        }).Build();

        var options = WorklogOptions.Bind(config);

        Assert.Equal(5, options.TickSeconds);
        Assert.Single(options.Rules); // only the valid rule survives
        Assert.Equal("Eva", options.Rules[0].Project);
        Assert.Equal("backend", options.Rules[0].Task);
        Assert.Equal("coding", options.Rules[0].Activity); // lower-cased
        Assert.True(options.Rules[0].IsValid);
    }

    [Fact]
    public void Bind_Defaults_TickSeconds60_NoRules()
    {
        var options = WorklogOptions.Bind(new ConfigurationBuilder().Build());

        Assert.Equal(60, options.TickSeconds);
        Assert.Empty(options.Rules);
    }

    [Fact]
    public void Bind_ClampsOutOfRangeTickSeconds()
    {
        var low = WorklogOptions.Bind(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Worklog:TickSeconds"] = "0" })
            .Build());
        Assert.Equal(WorklogOptions.MinTickSeconds, low.TickSeconds);

        var high = WorklogOptions.Bind(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Worklog:TickSeconds"] = "99999" })
            .Build());
        Assert.Equal(WorklogOptions.MaxTickSeconds, high.TickSeconds);
    }

    [Fact]
    public void Bind_CompiledRulesCarryMatchTimeout_CatastrophicPatternCannotHangTheTick()
    {
        // (a+)+$ on a long 'a'-run is the classic catastrophic-backtracking shape —
        // without a match timeout it would hang the tick thread synchronously (which
        // would also block the shutdown flush). Review m2: bind compiles with
        // RegexMatchTimeout; the match THROWS within the budget instead of hanging.
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Worklog:Rules:0:Project"] = "Eva",
            ["Worklog:Rules:0:TitleRegex"] = "(a+)+$",
            ["Worklog:Rules:0:ProcessRegex"] = "(x+)+$",
        }).Build();

        var options = WorklogOptions.Bind(config);
        var rule = Assert.Single(options.Rules);
        Assert.True(rule.IsValid);
        Assert.Equal(WorklogOptions.RegexMatchTimeout, rule.TitleRegex!.MatchTimeout);
        Assert.Equal(WorklogOptions.RegexMatchTimeout, rule.ProcessRegex!.MatchTimeout);

        var engine = new WorklogRuleEngine(options);
        var title = new string('a', 64) + "!"; // no match → exhaustive backtracking

        var started = DateTimeOffset.UtcNow;
        Assert.Throws<System.Text.RegularExpressions.RegexMatchTimeoutException>(
            () => engine.Match(title, "rider"));
        var elapsed = DateTimeOffset.UtcNow - started;

        // Threw within the timeout budget — a hanging match would never get here.
        // The throw landing ~at the budget (not instantly) proves the TIMEOUT fired
        // rather than an unrelated early failure; the 10 s cap guards against a
        // pathological regression of the timeout wiring (no timeout → hang).
        Assert.True(elapsed >= WorklogOptions.RegexMatchTimeout - TimeSpan.FromMilliseconds(50),
            $"match returned in {elapsed} — expected the 1 s timeout to fire");
        Assert.True(elapsed < TimeSpan.FromSeconds(10), $"match took {elapsed} — timeout not enforced");
    }
}
