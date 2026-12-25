using System.Collections.Concurrent;

namespace Eva.Backend.Services.Requests;

/// <summary>
/// Throttle for the INVALID-CONFIG warnings of the adapter engines (Wave 7a): a
/// config that is missing its required settings (the jira views map, the gitlab
/// project list) is logged ONCE per task type + at most once per hour — never at
/// poll cadence. This mirrors the unavailable-adapter throttle discipline
/// (<see cref="RequestCollectorService"/>): the config is a persistent state until
/// the user fixes it (the configs are user-owned after seeding — the seeder never
/// repairs them), so repeating the warning every poll is noise, not information.
/// Valid configs never reach the gate.
/// </summary>
internal static class ConfigWarningGate
{
    private static readonly ConcurrentDictionary<string, DateTimeOffset> LastLogged =
        new(StringComparer.Ordinal);

    /// <summary>True when the warning for <paramref name="key"/> (the task type +
    /// reason) should be logged NOW (first time or ≥ 1 h since the last one).</summary>
    public static bool ShouldLog(string key, DateTimeOffset now)
    {
        // N3 (Wave-7a review): AddOrUpdate runs the update factory under the
        // dictionary's internal lock — the check-then-set is race-free (the old
        // TryGetValue + indexer set could let two threads both log).
        var logged = false;
        LastLogged.AddOrUpdate(
            key,
            _ =>
            {
                logged = true;
                return now;
            },
            (_, last) =>
            {
                if (now - last < TimeSpan.FromHours(1))
                    return last; // throttled — keep the old stamp
                logged = true;
                return now;
            });
        return logged;
    }

    /// <summary>Test seam: clears the throttle state (tests only — production never
    /// calls it).</summary>
    internal static void ResetForTests() => LastLogged.Clear();
}