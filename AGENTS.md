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
- **Linux dev-box quirks (X11/KDE, NVIDIA)** — learned in Phase 0, see `spike/REPORT.md`:
  - XGetImage/xwd are broken, `xdotool`/`scrot` absent. Window capture = Xlib
    focus + `spectacle -a` (active-window grab); working loop: `spike/tools/capture-all.sh`.
    PIL `ImageGrab` bbox only works when the window is topmost.
  - python-Xlib lives in `/tmp/opencode/venv` (system pip is PEP-668-locked).
  - snap chromium cannot do TLS here — render web fixtures headless with
    Playwright (`spike/tools/shoot.js`), not the system browser.
  - `pkill -f <pattern>` self-matches the calling shell when the pattern occurs in
    its own command line — kill launched apps by PID instead.
  - konsole rewrites `--title` (window title = `<cwd basename> : <command> — Konsole`);
    match own windows by `_NET_WM_PID`. Dolphin is single-instance: `dolphin <path>`
    opens a tab in the user's existing window — use `--new-window` + a unique folder
    for isolated fixtures.
  - The GPU (~90 % VRAM) belongs to Strata: Eva's own model runtimes are CPU-only
    on Linux (`-ngl 0`, SPECS.md §8); never share or restart the Strata server.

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

- **Phase 0 done** (commit `1373f87`, 2026-12-20): vision spike proven end-to-end
  (llama.cpp b13558 + VisionPsy2-850M, CPU-only) — 20 golden fixtures, schema
  100 %, activity 90 %, report + repro tooling in `spike/`.
- **Phase 1 done** (commits `95989c6` + hardening `a736181`, 2026-12-21): three-project
  skeleton — `Eva.Backend` (Generic Host + Kestrel on 127.0.0.1:5080, DI, config layering,
  Serilog, SQLite §6.7 cache + FTS5, Git-vault store with reconciliation, counter
  scheduler, MockProviders, REST/SSE API), `Eva.Web` (Blazor RCL, 4 tab placeholders),
  `Eva.Shell` (Avalonia 11.3 widget: counter strip, template combo, prompt, toggles,
  tray, ⛶ Maximized → browser). Hardening pass fixed the independent review (DNS-rebinding
  guard on the origin middleware, vault-first write orders, FK enforcement, host-kill-safe
  scheduler, Blazor document skeleton).
- **Phase 2 done** (2026-12-21): chat interface — `OpenAiCompatProvider` + config-selected
  provider factory (MockProvider default per §13), conversation persistence (vault-first,
  one commit per completed turn, crash-safe flush), SSE `POST /api/chat/stream`
  (chat-conversation/token/done/error frames), FTS5 message search
  `GET /api/search/messages`, backend-side template placeholder rendering
  (`TemplateRenderer` + `/api/templates/{id}/render`), Blazor Chat tab (sidebar, search,
  live streaming, template manager, `conversation-updated` events) and widget chat
  (one-line prompt, response flyout, 📋 clipboard attachment, template CRUD with previews).
  139/139 xUnit tests; `qa/run.sh` harness grown to 22 checks incl. chat E2E
  (stream/persist/search/cancel + RAM-only vault proof), browser interactivity assertion
  and console-error capture. QA PASS (22/22 incl. widget flyout, verified on an unlocked
  session), ui-review 7/10 → polish applied. Next: **Phase 3**
  (voice sidecar, `prompts/phase-03-*.md`).
- Known Phase-1/2 limitations (deliberate): tray inert under KDE (Avalonia bug; D-Bus
  registration verified, Windows path intact for Phase 7/8); X11 software rendering
  forced (NVIDIA GLX segfault); emoji icon set until the icon decision (still pending);
  widget buttons Partial/Screen/Talk inert (Phases 8/3); Blazor TODO/Work Log/Wiki tabs
  placeholders (Phase 3+); image attachments are metadata-only in vault + thread
  (SPECS §16). Widget flyout verified on an unlocked session (2026-12-21,
  22/22 checks incl. flyout screenshot); the harness fails `widget-flyout` with an
  actionable detail while the desktop is locked (KWin greeter swallows XTEST).
- `tests/smoke.spec.ts` + `playwright.config.ts` are a placeholder seed for the QA
  harness (it grows in Phases 1–3; see the `qa` agent's contract). The substantive
  E2E verification is `bash qa/run.sh <label>` → `qa/out/<label>/report.json`.