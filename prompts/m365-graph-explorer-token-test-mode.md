# Temporary M365 test mode — Graph Explorer access token

**Platform:** Windows only

**Spec refs:** `SPECS.md` §6.4, §9, §13, §16; `AGENTS.md` phase/verification rules

## Mission

Add a temporary, explicitly opt-in authentication mode for Microsoft 365 Graph
testing. It uses a Graph Explorer access token and passes it to the existing
`GraphClient`. When the token is missing, expired or rejected, Eva shows a popup
asking for a new one, and the new token takes effect without a restart.

This is a test seam for the current corporate tenant. It is **not** a replacement for
the production MSAL flow and must not become the default.

Do not create or modify an Entra app registration. No tenant ID, client ID, broker,
client secret, certificate or interactive login is needed in this mode.

## Required behavior

1. The test mode is selected only on Windows when the user config sets
   `m365:testTokenMode=true` (default `false`).
2. `m365:enabled=true` remains mandatory.
3. The test mode bypasses the normal `tenantId` / `clientId` configuration check.
4. The existing `GraphClient` still performs all Graph calls.
5. `IM365Auth.GetTokenAsync(...)` returns the current test token, which is held in
   RAM only.
6. The token comes from the popup. `EVA_M365_ACCESS_TOKEN` is an optional initial
   value, read once at startup. A token from the popup replaces it.
7. The token is never returned by an API, prefilled or shown in the UI, written to
   config, written to a cache or secret store, committed to Git or logged.
8. The token is not refreshed. After a backend restart it is gone (unless the
   environment variable is set) and the popup asks again.
9. The normal MSAL flow remains unchanged when the test mode is off. The popup and
   the token endpoint do not exist in that case.
10. The test mode must not affect Linux behavior. It is Windows-only because the
    Graph Explorer token is copied from the Windows work machine.
11. The test mode must be clearly identifiable as temporary in code and status text.

## Token states and popup

The backend keeps one token state and publishes changes over SSE:

| State | Cause | Popup |
|---|---|---|
| `missing` | no token yet | yes |
| `expired` / `rejected` | Graph answers 401 | yes |
| `ok` | a Graph call succeeded | no, close it if open |

- A 403 (missing permission or licence) does **not** mark the token invalid and does
  not open the popup, because a new token alone would not fix it. Show the safe error
  in the M365 status, with a button to open the popup manually.
- Network errors, timeouts, 429 and 5xx do not open the popup.
- After a 401, stop M365 calls (including counter polling) until a new token arrives.

The popup:

- is a dialog of the Avalonia widget (`src/Eva.Shell`), so it appears even when the
  browser view is closed. The Blazor M365 status strip shows the same state and tells
  the user to use the widget; it has no token field.
- explains why it appeared (missing / no longer accepted)
- has a masked input field, an **Open Graph Explorer** button, **Save** and **Cancel**
- is always marked "temporary test mode", with EN and DE strings
- opens once per state change. After **Cancel** it does not reopen by itself; the
  M365 status offers a button to open it again. Parallel failing calls must never
  open more than one popup.
- clears the input field on Save, Cancel and close
- does not use the clipboard by itself; the user pastes the token

On Save, the backend checks the token with one harmless Graph call (`GET /me`, only
the status code is used). A 401 keeps the popup open with a safe error message. If
the check cannot run (network error), keep the token and report that it is unverified.

## Endpoint

Add `POST /api/m365/test-token` (body: the token):

- registered only when the test mode is active
- behind the existing loopback, origin and host protection
- write-only: the response holds the state only, never the token
- bounded body size; blank values are rejected
- request bodies are never logged

Known limitation: there is no local API token yet (§9), so another local process
could set a different token. Document this; do not treat the mode as production-safe.

## Existing code to use

- `src/Eva.Backend/Services/M365/M365Auth.cs`
  - `IM365Auth`
  - `MsalM365Auth`
- `src/Eva.Backend/Services/M365/M365Options.cs`
  - `M365Options.Configured`
  - `M365Options.Scopes`
- `src/Eva.Backend/Services/M365/GraphClient.cs`
- `src/Eva.Backend/Api/M365Endpoints.cs`
- `src/Eva.Backend/Program.cs`
- `src/Eva.Shell` (widget view model, windows, string resources)
- `src/Eva.Web/Components/Llm/M365Status.razor`
- `tests/Eva.Tests/M365Tests.cs`
- `tests/Eva.Tests/M365ReviewTests.cs`

Keep `GraphClient` as the only Graph HTTP transport. Do not duplicate Graph calls.

## Suggested implementation

Add a small `IM365Auth` implementation, for example `GraphExplorerTokenAuth`, that:

- holds the token in memory, thread-safe, seeded from `EVA_M365_ACCESS_TOKEN`
- has `Supported == true`
- returns a generic account from `GetAccountAsync(...)` while a usable token exists,
  such as `Graph Explorer token (temporary)`
- returns the token from `GetTokenAsync(...)`
- throws `M365AuthException` if the token is missing or marked invalid
- implements `SignInAsync(...)` as a request to open the popup
- implements `SignOutAsync(...)` by clearing only the in-memory test token
- lets `GraphClient` report a 401 so the state changes in one place

Do not parse the token.

Select this implementation in `Program.cs` only when the test mode is active. The
normal `MsalM365Auth` registration remains the fallback.

Do not put the token in `M365Options`, `config.json`, `appsettings.json`, a secret
store, or the MSAL cache.

A new token may belong to a different account. Treat the counter baseline like an
account switch, so that no false "new unread" todos appear.

## Tests

Add focused unit tests that cover:

1. `testTokenMode=true` selects the temporary auth implementation.
2. Test mode off means MSAL mode, even if the environment variable is set.
3. A blank environment token leaves the state `missing`.
4. `GetTokenAsync(...)` returns the exact test token to `GraphClient`.
5. `GetAccountAsync(...)` returns a generic account without exposing the token.
6. `SignOutAsync(...)` clears the temporary in-memory token.
7. Normal M365 configuration still requires tenant ID + client ID.
8. Temporary mode bypasses tenant/client validation.
9. Graph calls use the test token as `Authorization: Bearer ...`.
10. Token values never appear in status JSON, SSE events, logs or error text.
11. 401 sets `rejected` and stops further calls; 403, 429, 5xx and timeouts do not.
12. A new token restores calls without a restart.
13. The endpoint is absent when the mode is off, and rejects foreign origins.
14. Widget view model: the popup opens once per state change, stays closed after
    Cancel, can be reopened, and clears its field.

Use fake `IM365Auth` / fake HTTP handlers. Do not make network calls in unit tests.
Do not create fixtures containing a real token.

Run the smallest relevant test command first, then the full suite:

```powershell
dotnet test .\tests\Eva.Tests\Eva.Tests.csproj --filter M365
dotnet test .\tests\Eva.Tests\Eva.Tests.csproj
```

Then run `bash qa/run.sh <label>` with checks for the popup states using a fake token
and fake Graph, and look at a screenshot of the popup.

## Windows live smoke test

The user enters the token in the popup. The agent must not ask for the token in chat,
must not echo it and must not take a screenshot while it is being entered.

User config for the counter test (keep the current `llm` section):

```json
{
  "m365": {
    "enabled": true,
    "testTokenMode": true,
    "backgroundPolling": true
  }
}
```

Use only the feature flags needed for the test. For Copilot chat, set
`llm:provider=m365-graph` and `m365:features:chat=true`. For mail drafts, set
`m365:features:mailDraft=true`.

The Graph Explorer token must contain the required delegated scopes. If a call fails:

- report the HTTP status/error code only
- do not print the token
- do not print Graph response details that could contain account or tenant data
- distinguish missing scope, missing consent/licence, expired token and API shape

Live smoke targets, only with the user's consent:

1. Starting without a token opens the popup.
2. An invalid value keeps the popup open with a safe error.
3. A valid token closes it and `GET /api/m365/status` shows temporary mode.
4. Mail counter succeeds if `Mail.ReadBasic` (or a higher mail scope) is present.
5. Teams counter succeeds if `Chat.Read` is present.
6. After the token expires, the popup opens again and a new token restores the
   counters without a restart.
7. Optional: Copilot chat (seven Copilot scopes), mail draft (`Mail.ReadWrite`).

Do not send a real mail. Do not post a Teams message. Do not execute a background
Copilot call unless the user explicitly enables `backgroundCalls`.

Stop Eva after verification. Never leave a backend process running.

## Definition of Done

- Temporary token mode with popup is implemented and tested.
- Normal MSAL mode is unchanged.
- No app registration, tenant ID or client ID is needed for the temporary mode.
- The token is never exposed or persisted.
- A missing or rejected token leads to the popup; a new token works without restart.
- Unit tests pass.
- Windows live smoke test is reported with exact pass/fail per feature.
- `testTokenMode` is switched off again after the test.
- Known limitations are documented: short-lived token, no refresh, no local API
  token, no broker/MSAL validation, no app-registration validation.
- `SPECS.md` §16 records the temporary mode.

## Report

Return:

- files changed
- implementation summary
- test table with command and result
- live smoke results, if performed
- security review of token handling
- remaining weaknesses
- whether normal MSAL mode was preserved

Commit only if the user explicitly asks for a commit. Otherwise leave the worktree
with the implementation and test changes ready for review.
