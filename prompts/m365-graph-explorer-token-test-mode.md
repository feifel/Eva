# Temporary M365 test mode — Graph Explorer access token

**Platform:** Windows only

**Spec refs:** `SPECS.md` §6.4, §9, §13, §16; `AGENTS.md` phase/verification rules

## Mission

Add a temporary, explicitly opt-in authentication mode for Microsoft 365 Graph
testing. It must accept a Graph Explorer access token from the environment variable
`EVA_M365_ACCESS_TOKEN` and pass that token to the existing `GraphClient`.

This is a test seam for the current corporate tenant. It is **not** a replacement for
the production MSAL flow and must not become the default.

Do not create or modify an Entra app registration. No tenant ID, client ID, broker,
client secret, certificate or interactive login is needed in this mode.

## Required behavior

1. The test mode is selected only on Windows when `EVA_M365_ACCESS_TOKEN` is present
   and non-empty.
2. `m365:enabled=true` remains mandatory.
3. The test mode bypasses the normal `tenantId` / `clientId` configuration check.
4. The existing `GraphClient` still performs all Graph calls unchanged.
5. `IM365Auth.GetTokenAsync(...)` returns the environment token in this mode.
6. The token is never returned by an API, shown in the UI, written to config, written
   to a cache, committed to Git or logged.
7. The token is not refreshed. When it expires, the Graph call fails honestly and the
   user must replace `EVA_M365_ACCESS_TOKEN` and restart Eva.
8. The normal MSAL flow remains unchanged when the environment variable is absent.
9. The test mode must not affect Linux behavior. It is Windows-only because the
   Graph Explorer token is copied from the Windows work machine.
10. The test mode must be clearly identifiable as temporary in code and status text.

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
- `tests/Eva.Tests/M365Tests.cs`
- `tests/Eva.Tests/M365ReviewTests.cs`

Keep `GraphClient` as the only Graph HTTP transport. Do not duplicate Graph calls.

## Suggested implementation

Add a small `IM365Auth` implementation, for example
`GraphExplorerTokenAuth`, that:

- reads `EVA_M365_ACCESS_TOKEN` at construction or on first use
- has `Supported == true`
- returns a generic account from `GetAccountAsync(...)`, without exposing the token
- returns the token from `GetTokenAsync(...)`
- throws `M365AuthException` if the environment value is missing or blank
- implements `SignInAsync(...)` as a no-op or re-read, because the token is already
  supplied by the user
- implements `SignOutAsync(...)` by clearing only the in-memory test token

Do not parse or log the token. A generic account name such as
`Graph Explorer token (temporary)` is acceptable for status display.

Select this implementation in `Program.cs` only when the environment token is present.
The normal `MsalM365Auth` registration remains the fallback.

The configuration check must distinguish:

- normal mode: tenant ID + client ID are required
- temporary token mode: the environment token is sufficient

Do not put the token in `M365Options`, `config.json`, `appsettings.json`, a secret
store, or the MSAL cache.

## Status and UI

The existing `/api/m365/status` must remain safe:

- no token in the response
- no token in error text
- no token in logs
- test mode is visible as a temporary mode
- an absent or blank token does not accidentally enable test mode

The existing UI should show the temporary account as signed in. It may show a
temporary-mode label. Do not add a token input field.

If the token is expired or rejected, preserve the existing Graph error behavior:
an explicit safe error is acceptable; do not print the token or response details.

## Tests

Add focused unit tests that cover:

1. `EVA_M365_ACCESS_TOKEN` selects the temporary auth implementation.
2. No environment token means normal MSAL mode remains selected.
3. A blank environment token does not enable test mode.
4. `GetTokenAsync(...)` returns the exact test token to `GraphClient`.
5. `GetAccountAsync(...)` returns a generic account without exposing the token.
6. `SignOutAsync(...)` clears the temporary in-memory token.
7. Normal M365 configuration still requires tenant ID + client ID.
8. Temporary mode bypasses tenant/client validation.
9. Graph calls use the test token as `Authorization: Bearer ...`.
10. Token values never appear in status JSON or error text.

Use fake `IM365Auth` / fake HTTP handlers. Do not make network calls in unit tests.
Do not create fixtures containing a real token.

Run the smallest relevant test command first, then the full suite:

```powershell
dotnet test .\tests\Eva.Tests\Eva.Tests.csproj --filter M365
dotnet test .\tests\Eva.Tests\Eva.Tests.csproj
```

If the test project uses a solution-level command, use the repository's existing
runner and keep the test output.

## Windows live smoke test

The user will provide a Graph Explorer access token. The agent must not ask for the
token in chat and must not echo it in command output.

Use this pattern in PowerShell so the token is not copied into command history:

```powershell
$env:EVA_M365_ACCESS_TOKEN = Read-Host "Graph Explorer access token"
dotnet run --project .\src\Eva.Backend\Eva.Backend.csproj
```

The token must be set only in the current PowerShell process. Do not write it to
`config.json`, `appsettings.json`, `.env`, PowerShell history, a script or a file.

For the live test, use the existing user config:

```json
{
  "llm": {
    "provider": "m365-graph"
  },
  "m365": {
    "enabled": true,
    "features": {
      "chat": true
    }
  }
}
```

Use only the feature flags needed for the test. If mail/Teams counters are tested,
enable the corresponding feature and `backgroundPolling`. If mail draft is tested,
enable `mailDraft`.

The Graph Explorer token must contain the required delegated scopes. If a call fails:

- report the HTTP status/error code only
- do not print the token
- do not print Graph response details that could contain account or tenant data
- distinguish missing scope, missing consent/licence, expired token and API shape

Live smoke targets, only with the user's consent:

1. `GET /api/m365/status` shows signed in in temporary mode.
2. A simple Copilot chat turn succeeds if the token has the seven Copilot scopes.
3. Mail counter succeeds if `Mail.ReadBasic` is present.
4. Teams counter succeeds if `Chat.Read` is present.
5. Mail draft creates a draft only if `Mail.ReadWrite` is present.

Do not send a real mail. Do not post a Teams message. Do not execute a background
Copilot call unless the user explicitly enables `backgroundCalls`.

Stop Eva after verification. Never leave a backend process running.

## Definition of Done

- Temporary token mode is implemented and tested.
- Normal MSAL mode is unchanged.
- No app registration, tenant ID or client ID is needed for the temporary mode.
- The token is never exposed or persisted.
- Unit tests pass.
- Windows live smoke test is reported with exact pass/fail per feature.
- The token has been removed from the process environment after the test.
- Known limitations are documented: short-lived token, no refresh, no broker/MSAL
  validation, no app-registration validation.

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
