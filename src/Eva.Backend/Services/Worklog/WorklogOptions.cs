using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;

namespace Eva.Backend.Services.Worklog;

/// <summary>
/// One compiled stage-0 rule (§6.1): a <c>Worklog:Rules</c> entry of
/// <c>{ project, task?, activity?, titleRegex, processRegex? }</c>. Regexes are compiled
/// case-insensitively at bind time with <see cref="WorklogOptions.RegexMatchTimeout"/>
/// (review m2 — an unbounded catastrophic match would hang the tick thread); an invalid
/// pattern disables just that rule (never fatal — a typo in user config must not brick
/// the pipeline).
/// </summary>
public sealed record WorklogRule(
    string Project,
    string? Task,
    string? Activity,
    string TitleRegexSource,
    string? ProcessRegexSource)
{
    /// <summary>Compiled title pattern (null when the source was invalid).</summary>
    public Regex? TitleRegex { get; init; }

    /// <summary>Compiled process pattern (null when unset or invalid).</summary>
    public Regex? ProcessRegex { get; init; }

    /// <summary>False when a configured pattern failed to compile — the rule is inert.</summary>
    public bool IsValid => TitleRegex is not null && (ProcessRegexSource is null || ProcessRegex is not null);
}

/// <summary>Raw config shape before regex compilation (JSON binding target).</summary>
public sealed record WorklogRuleConfig
{
    public string? Project { get; init; }
    public string? Task { get; init; }
    public string? Activity { get; init; }
    public string? TitleRegex { get; init; }
    public string? ProcessRegex { get; init; }
}

/// <summary>
/// <c>Worklog</c> configuration section (§6.9 layering: appsettings defaults + user
/// config.json + env overrides). <c>Worklog:TickSeconds</c> is the pipeline interval
/// (default 60 s, §6.1; clamped to ≥ 1 s so tests/probes can shrink it).
/// <c>Worklog:IdleAfterSeconds</c> is the idle gate threshold (default 300 s = 5 min;
/// the recording toggle stays authoritative — idle may only suppress ticks, §5.4).
/// <c>Worklog:Stage1Capture</c> flips the stage-1 automatic-capture capability on
/// (default false — XGetImage is broken on the Linux dev machine class, spike/REPORT.md;
/// the seam lets Windows/WGC or a future fix enable it, §6.2).
/// <c>Worklog:Rules</c> is the stage-0 rule list — EMPTY by default: rules are user
/// configuration (per-project regexes), and with no rules the stage-0 engine simply
/// never matches (the pipeline then degrades per §6.2 instead of guessing).
/// </summary>
public sealed record WorklogOptions
{
    public const int DefaultTickSeconds = 60;
    public const int MinTickSeconds = 1;
    public const int MaxTickSeconds = 3600;

    public const int DefaultIdleAfterSeconds = LinuxIdleDetector.DefaultIdleAfterSeconds;
    public const int MinIdleAfterSeconds = LinuxIdleDetector.MinIdleAfterSeconds;
    public const int MaxIdleAfterSeconds = LinuxIdleDetector.MaxIdleAfterSeconds;

    /// <summary>§6.1 inactivity entries: OS idle past this threshold opens an
    /// `inactivity` period (Wave 3a, CR 2026-12-25). Default 120 s.</summary>
    public const int DefaultInactivityThresholdSeconds = 120;
    public const int MinInactivityThresholdSeconds = 1;
    public const int MaxInactivityThresholdSeconds = 86_400;

    /// <summary>
    /// Per-match timeout for user-configured patterns (review m2): a catastrophic-
    /// backtracking pattern from user config must not hang the tick thread
    /// synchronously (which would also block the shutdown flush) — the match throws
    /// <see cref="RegexMatchTimeoutException"/>, the per-tick catch-all logs it and
    /// the loop continues.
    /// </summary>
    public static readonly TimeSpan RegexMatchTimeout = TimeSpan.FromSeconds(1);

    public int TickSeconds { get; init; } = DefaultTickSeconds;
    public int IdleAfterSeconds { get; init; } = DefaultIdleAfterSeconds;
    public bool Stage1Capture { get; init; }

    /// <summary>True when <c>stage1Capture</c> was configured; Windows defaults it ON otherwise.</summary>
    public bool Stage1CaptureConfigured { get; init; }
    public IReadOnlyList<WorklogRule> Rules { get; init; } = [];

    /// <summary>§6.1 inactivity-entry threshold (Wave 3a): OS idle past this many
    /// seconds opens an <c>inactivity</c> entry (closed on activity).</summary>
    public int InactivityThresholdSeconds { get; init; } = DefaultInactivityThresholdSeconds;

    /// <summary>§6.1 idle-capture configuration (Wave 3a): the 10-minute
    /// active-at-OS/idle-in-app screenshot rule + 5-day retention.</summary>
    public IdleCaptureOptions IdleCapture { get; init; } = new();

    public static WorklogOptions Bind(IConfiguration configuration)
    {
        var section = configuration.GetSection("Worklog");
        var options = new WorklogOptions();

        if (int.TryParse(section["TickSeconds"], out var tickSeconds))
            options = options with { TickSeconds = Math.Clamp(tickSeconds, MinTickSeconds, MaxTickSeconds) };

        if (int.TryParse(section["IdleAfterSeconds"], out var idleAfterSeconds))
            options = options with { IdleAfterSeconds = Math.Clamp(idleAfterSeconds, MinIdleAfterSeconds, MaxIdleAfterSeconds) };

        if (bool.TryParse(section["Stage1Capture"], out var stage1Capture))
            options = options with { Stage1Capture = stage1Capture, Stage1CaptureConfigured = true };

        if (int.TryParse(section["InactivityThresholdSeconds"], out var inactivityThresholdSeconds))
            options = options with
            {
                InactivityThresholdSeconds = Math.Clamp(
                    inactivityThresholdSeconds, MinInactivityThresholdSeconds, MaxInactivityThresholdSeconds),
            };

        options = options with { IdleCapture = IdleCaptureOptions.Bind(section.GetSection("IdleCapture")) };

        var rules = new List<WorklogRule>();
        foreach (var ruleSection in section.GetSection("Rules").GetChildren())
        {
            var config = ruleSection.Get<WorklogRuleConfig>();
            if (config is null || string.IsNullOrWhiteSpace(config.Project) ||
                string.IsNullOrWhiteSpace(config.TitleRegex))
                continue; // a rule without project+titleRegex can never match — ignore it

            var rule = new WorklogRule(
                config.Project.Trim(),
                string.IsNullOrWhiteSpace(config.Task) ? null : config.Task.Trim(),
                string.IsNullOrWhiteSpace(config.Activity) ? null : config.Activity.Trim().ToLowerInvariant(),
                config.TitleRegex,
                string.IsNullOrWhiteSpace(config.ProcessRegex) ? null : config.ProcessRegex);

            try
            {
                // Case-insensitive by design: window titles vary in case across toolkits.
                // The match timeout (review m2) bounds user-config patterns — an
                // unbounded catastrophic-backtracking match would hang the tick thread.
                var title = new Regex(rule.TitleRegexSource!,
                    RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexMatchTimeout);
                var process = rule.ProcessRegexSource is null
                    ? null
                    : new Regex(rule.ProcessRegexSource,
                        RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexMatchTimeout);
                rule = rule with { TitleRegex = title, ProcessRegex = process };
            }
            catch (ArgumentException)
            {
                continue; // invalid pattern → rule inert
            }

            if (rule.IsValid)
                rules.Add(rule);
        }

        return options with { Rules = rules };
    }
}

/// <summary>
/// §6.1 idle-capture configuration (Wave 3a, CR 2026-12-25) — the
/// <c>Worklog:IdleCapture</c> section:
/// <list type="bullet">
///   <item><c>enabled</c> (default ON per the CR; §15 risk 15 documents the kill
///     switch) — turning it off stops NEW idle-capture entries without touching
///     interaction logging (the retention prune keeps running so stale captures
///     still die).</item>
///   <item><c>afterMinutes</c> (default 10, clamped 1..1440) — the "active at OS
///     level but idle in the app" threshold.</item>
///   <item><c>retentionDays</c> (default 5, clamped 1..90) — captures older than
///     this are pruned at startup + daily (§6.1 binding retention).</item>
///   <item><c>e2e</c> (default OFF, §13 test seam) — shortens the effective
///     threshold to <c>e2eAfterSeconds</c> and shortens the scan interval so the
///     QA harness/tests can drive a real capture without waiting 10 minutes.</item>
///   <item><c>e2eAfterSeconds</c> (default 5, clamped 1..3600) — the E2E-only
///     threshold.</item>
/// </list>
/// </summary>
public sealed record IdleCaptureOptions
{
    public const bool DefaultEnabled = true; // §6.1/CR: ON per the change request
    public const int DefaultAfterMinutes = 10;
    public const int MinAfterMinutes = 1;
    public const int MaxAfterMinutes = 1440;
    public const int DefaultRetentionDays = 5; // §6.1: deleted after 5 days
    public const int MinRetentionDays = 1;
    public const int MaxRetentionDays = 90;
    public const int DefaultE2eAfterSeconds = 5;
    public const int MinE2eAfterSeconds = 1;
    public const int MaxE2eAfterSeconds = 3600;

    public bool Enabled { get; init; } = DefaultEnabled;
    public int AfterMinutes { get; init; } = DefaultAfterMinutes;
    public int RetentionDays { get; init; } = DefaultRetentionDays;
    public bool E2e { get; init; }
    public int E2eAfterSeconds { get; init; } = DefaultE2eAfterSeconds;

    /// <summary>The effective app-idle threshold (E2E seam shortens it).</summary>
    public TimeSpan EffectiveThreshold =>
        E2e ? TimeSpan.FromSeconds(E2eAfterSeconds) : TimeSpan.FromMinutes(AfterMinutes);

    /// <summary>The effective scan interval (E2E seam shortens it).</summary>
    public TimeSpan EffectiveScanInterval =>
        E2e ? TimeSpan.FromSeconds(2) : TimeSpan.FromSeconds(30);

    public static IdleCaptureOptions Bind(IConfiguration section)
    {
        var options = new IdleCaptureOptions();

        if (bool.TryParse(section["Enabled"], out var enabled))
            options = options with { Enabled = enabled };
        if (int.TryParse(section["AfterMinutes"], out var afterMinutes))
            options = options with { AfterMinutes = Math.Clamp(afterMinutes, MinAfterMinutes, MaxAfterMinutes) };
        if (int.TryParse(section["RetentionDays"], out var retentionDays))
            options = options with { RetentionDays = Math.Clamp(retentionDays, MinRetentionDays, MaxRetentionDays) };
        if (bool.TryParse(section["E2e"], out var e2e))
            options = options with { E2e = e2e };
        if (int.TryParse(section["E2eAfterSeconds"], out var e2eAfterSeconds))
            options = options with { E2eAfterSeconds = Math.Clamp(e2eAfterSeconds, MinE2eAfterSeconds, MaxE2eAfterSeconds) };

        return options;
    }
}

/// <summary>The stage-0 outcome of a rule match.</summary>
public sealed record WorklogRuleMatch(string Project, string? Task, string? Activity, WorklogRule Rule);

/// <summary>
/// The stage-0 rule engine (§6.1, ~5 ms free tier): evaluates the foreground window
/// context against the configured patterns. FIRST match in config order wins —
/// deterministic resolution; no match → the caller falls through to stage 1. Title is
/// required (a rule can only match a window it can name); the process pattern, when
/// configured, must also match.
/// </summary>
public sealed class WorklogRuleEngine
{
    private readonly IReadOnlyList<WorklogRule> _rules;

    public WorklogRuleEngine(WorklogOptions options) => _rules = options.Rules;

    public int RuleCount => _rules.Count;

    /// <summary>Evaluates title+process; returns the first matching rule's classification or null.</summary>
    public WorklogRuleMatch? Match(string? windowTitle, string? processName)
    {
        if (string.IsNullOrWhiteSpace(windowTitle))
            return null;

        foreach (var rule in _rules)
        {
            if (rule.TitleRegex is null || !rule.TitleRegex.IsMatch(windowTitle))
                continue;
            if (rule.ProcessRegex is not null &&
                (processName is null || !rule.ProcessRegex.IsMatch(processName)))
                continue;

            return new WorklogRuleMatch(rule.Project, rule.Task, rule.Activity, rule);
        }

        return null;
    }
}
