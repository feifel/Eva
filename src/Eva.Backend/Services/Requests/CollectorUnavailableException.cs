namespace Eva.Backend.Services.Requests;

/// <summary>
/// The shared base of every adapter's "I cannot collect RIGHT NOW" exception
/// (Phase 10E-b discipline, extended to the JIRA/GitLab adapters of Wave 7a):
/// the collector is not broken — its prerequisite is missing (no sign-in, no
/// credential in the secret store, the service refused the credentials).
/// <see cref="RequestCollectorService"/> catches THIS type and throttles its
/// logging (once per transition into the state + at most once per hour per
/// task type) — an unavailable adapter must never crash the scan pass and
/// must never spam the log at poll cadence (§6.10: "invalid configs are
/// logged and skipped — the rest of the system keeps running").
///
/// Concrete subclasses: <c>GraphCollectorUnavailableException</c> (M365
/// disabled / not signed in / consent lost), <c>JiraCollectorUnavailableException</c>
/// (no PAT/email in the secret store, JIRA refused the credentials) and
/// <c>GitLabCollectorUnavailableException</c> (no PAT, GitLab refused it).
/// A genuine adapter failure (broken config beyond the gate, transient HTTP
/// errors) keeps the regular per-poll failure logging instead.
/// </summary>
public abstract class CollectorUnavailableException(string message, Exception? inner = null)
    : Exception(message, inner);
