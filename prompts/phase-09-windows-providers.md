# Phase 9 — Windows providers: M365 Copilot + GitHub Copilot

**Platform:** Windows only
**Spec refs:** SPECS.md §6.3 (providers), §6.4 (M365 Graph), §5.6 (counters), §6.8 (Graph handlers), §15 risks 3–4, §18 open questions 3–4

## Reality checks first (§15 risks 3–4, §18 Q3/Q4)

Confirm with the user/IT: M365 Copilot license + admin consent status, and GitHub Copilot
API access (endpoint/auth — Copilot Chat API vs Models API). Until confirmed, build
against MockProvider and keep the corporate tenant untouched.

## Mission

1. **`M365GraphProvider`** (§6.4): MSAL PublicClientApplication with delegated
   permissions, interactive browser flow on first start, refresh token in Credential
   Manager (`offline_access`); Copilot conversations + `chatOverStream` (SSE);
   attributions rendered in Chat; `additionalContext` wiring (worklog excerpts, wiki
   entries); conversationId ↔ Eva conversation mapping.
2. **`GitHubCopilotProvider`** (§6.3).
3. **Counters** (§5.6): mail + Teams via Graph; polling per config (mail 60 min, Teams
   10 min, configurable); graceful degradation — failing source shows last known value
   + stale indicator.
4. **Graph action handlers:** `mail.draft`, `teams.draft` (drafts folder only — never
   auto-send).
5. **Provider selection** by platform/config (§6.3 defaults: Windows → M365 if signed
   in, else GitHub Copilot).

## Definition of Done (SPECS.md §14)

- Counters live; Copilot question answered with M365 context; wiki proposal enters the
  Inbox and an approved entry is committed; GitHub Copilot chat works

## How to work

- `backend-engineer` (providers, MSAL, counters, handlers), then `platform-engineer`
  (Credential Manager secrets), then `ui-engineer` (live counter strip, attribution
  display) — one at a time.
- Keep Graph permissions minimal — only the 7 delegated + OIDC (§9, §6.4).

## Verification before phase end

- `qa` with MockProvider for Graph (no test traffic against corporate services); one
  live smoke test with the user's consent. `code-reviewer`: token lifecycle, permission
  minimality, `/beta` labelling (§15 risk 3).

## Report

What changed, QA verdict, live smoke-test results, DoD status, consent/license status.
Commit: `Phase 9: windows providers`.