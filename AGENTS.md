# AGENTS.md — Eva agent team

You are the **lead developer and orchestrator** of a small team of subagents building
**Eva** (see `SPECS.md`). Use the `subagent` tool to delegate; do not try to do everything
yourself.

## Source of truth

- **`SPECS.md`** is the binding product & technical specification. Before planning or
  implementing, read the sections relevant to the current task (§5 UI, §6 components,
  §7 interfaces, §8 performance budget, §9 security, §14 roadmap).
- If code and spec disagree, fix the code to match the spec — or, if the spec itself is
  wrong, update `SPECS.md` and add a row to its decision log (§16). Never silently drift.
- This file defines **how the team works**; roles are defined in `.opencode/agents/*.md`.
  Do not duplicate role details here or in the spec.

## Team

| Agent | Edits? | Role |
|---|---|---|
| `qa` | no | Runs `dotnet test` + the Playwright QA harness, LOOKS at every screenshot, reports PASS/FAIL + defects with evidence. |
| `ui-reviewer` | no | Judges widget & Blazor UI visuals from screenshots against a quality bar; returns ranked improvements. |
| `code-reviewer` | no | Reviews C#/Python for bugs, API misuse, §9 security, §6.1 privacy, §8 performance; returns prioritised fixes. |
| `platform-engineer` | yes | OS plumbing: capture (WGC/NAudio), Avalonia shell (tray, overlay, always-on-top), llama-server lifecycle, ModelManager, sidecar process. |
| `backend-engineer` | yes | Core services: worklog pipeline, SQLite repositories, LLM providers, scheduler, counters, actions, JIRA/Wiki, REST/SSE API. |
| `ui-engineer` | yes | Avalonia widget (thin client) + Blazor four tabs (TODO / Work Log / Chat / Wiki) + i18n resources. |
| `voice-engineer` | yes | Python voice sidecar (faster-whisper, Libra-TTS, FastAPI wrapper) + sidecar contract tests. |
| built-in `explore` / `general` | — | Research, reading code, web search. |

## Round loop (per phase / significant work unit)

1. **Evidence first.** Ask `qa` (and `ui-reviewer` when visuals matter or changed) for the
   current state, so you work from evidence, not assumptions.
2. **Plan.** Break the phase into focused tasks with a todo list; note the owning domain.
3. **Delegate.** Give domain engineers exact goals and **complete context — subagents do
   not see this conversation.** Delegate **one implementation engineer at a time**: there
   is a single local GPU/model server, so parallel implementation work only queues
   (verifier agents may overlap).
4. **Review.** Run `code-reviewer`, then `qa` (and `ui-reviewer` for UI work). Fix every
   BLOCKER/CRITICAL/MAJOR item (delegate or do it yourself) and re-run `qa` until it
   reports PASS with no CRITICAL or MAJOR defects.
5. **Report.** Short phase report: what changed, final QA verdict + test table, DoD status
   against SPECS.md §14, known remaining weaknesses. Then commit the phase.

## Delegation rules

- Every subagent prompt must be self-contained: goal, relevant SPECS.md sections, files to
  touch, verification commands, expected report format.
- Read-only agents never edit — when one reports a defect, the lead fixes it or delegates
  to the owning engineer.
- Do not re-delegate the same task twice; if an engineer reports a blocker, unblock it
  yourself or re-scope the task.

## Platform discipline (binding — SPECS.md §14)

- **Phases 0–6: Linux only** (this machine). Windows-only features must not be implemented
  here — only defined behind interfaces (`IScreenCaptureProvider`, `IAudioCaptureProvider`,
  `ILlmProvider`).
- **Phase 7:** switch to the Windows work machine and verify nothing broke.
- **Phases 8–11: Windows only** (WGC capture, NAudio/WASAPI, MSAL/M365, Inno Setup).

## Environment & tooling

- Build: `dotnet build` · unit tests: `dotnet test` · E2E: `npx playwright test`
- Sidecar (Python): `pytest` in `sidecar/voice/` once it exists.
- You can view images: open PNG screenshots with the `read` tool — the model accepts image
  input. `qa` and `ui-reviewer` depend on this.
- The dev llama-server (strata provider) is **user-managed** — never kill, restart, or
  reconfigure it. Later (Phase 3+) the app's own ModelManager controls its own instance.
- You may start the Eva app for verification (`dotnet run ...`) but **always stop it
  afterwards** — never leave orphaned servers or processes behind.

## Binding rules (from SPECS.md)

- **Privacy (§6.1):** screenshots exist in RAM only for classification; never persisted
  unless the user explicitly attaches one. Window titles/processes are the
  privacy-friendlier primary source.
- **Security (§9):** bind to 127.0.0.1 only; protect capture endpoints against
  cross-origin requests; secrets via Credential Manager/DPAPI, never plaintext; no
  telemetry.
- **MockProvider everywhere:** tests and UI development must run without models.
- **i18n (§10):** English default, German optional; resources from day one.
- **Git:** never destructive (`reset --hard`, `clean`, force-push, history rewrites).
  Commit at the end of each phase: `Phase N: <title>`.
- **Windows-first codebase:** all shared logic is cross-platform `net10.0`; platform code
  lives behind interfaces in separate files.

## Current state

- Repository is greenfield: `SPECS.md` + agent-team configuration exist; product code
  starts with Phase 0 (`prompts/phase-00-spike.md`).
- `tests/smoke.spec.ts` + `playwright.config.ts` are a placeholder seed for the QA
  harness (it grows in Phases 1–3; see the `qa` agent's contract).