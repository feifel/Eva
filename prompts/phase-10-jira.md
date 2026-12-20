# Phase 10 — JIRA integration

**Platform:** Windows (the JIRA client itself is cross-platform)
**Spec refs:** SPECS.md §5.6 (counters), §6.8 (JiraClient), §14 phase 10, §18 open questions 1–2

## Resolve first with the user (§18 Q1/Q2)

- JIRA Cloud or Server/Data Center? Auth mode (PAT/API token/OAuth)?
- "Roadmap Ready Tracker" definition (JQL/label) for the counter?
- The configured project is `MP` at `https://jira.bottomline.tech`; verify this URL
  and the relevant JQLs on Windows.

## Mission

1. **`JiraClient`:** Atlassian REST v3 with the selected auth mode — create/transition/
   assign issues, sprint/issue context queries (worklog enrichment), configurable JQL
   searches.
2. **Counters** (§5.6): "New Jira tickets" (24 h default) + "Roadmap Ready Tracker"
   (24 h default), both configurable; stale indicators on failure.
3. **`jira.create_issue` action handler** (§6.8) — proposal → issue, project/title/body
   configurable.
4. **Counter click** → deep link to the JIRA board/issue (configurable).
5. Token in Credential Manager/DPAPI (§9) — never plaintext config.

## Definition of Done (SPECS.md §14)

- Todo suggestion executes end-to-end (e.g. JIRA issue created)

## How to work

- `backend-engineer` (client, counters, handler); `ui-engineer` for counter deep links
  if needed — one at a time.

## Verification before phase end

- `qa` against a **mock JIRA server** (never create real issues during tests); one live
  smoke test with the user's consent. `code-reviewer`: PAT handling, error paths, rate
  limits.

## Report

What changed, QA verdict + test table, DoD status, resolved open questions.
Commit: `Phase 10: jira integration`.