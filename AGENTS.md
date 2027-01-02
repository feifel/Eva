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

## User availability (learned 2026-12-25)

- The user (Roman) is frequently away for HOURS and cannot attend or answer questions
  in the meantime. **Never block on a question you expect no answer to** — do not use
  interactive question prompts that stall the work.
- When a decision is needed: pick the recommended/safe default, proceed, and record the
  decision + rationale in the final report so the user can review it on return.
- Only stop for input when the task is genuinely impossible without it AND no safe
  default exists — otherwise finish autonomously and deliver a complete report.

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
- **Phases 8–9, 11–12: Windows work machine** (WGC capture, NAudio/WASAPI, MSAL/M365,
  JIRA, Inno Setup). **Phase 10 is cross-platform** (renumbered; SPECS.md §14 + §16):
  developed + verified on Linux with mock/graph-fake adapters — real Graph traffic is
  verified on Windows at the Phase 10/11 boundary.

## Environment & tooling

- Build: `dotnet build` · unit tests: `dotnet test` (preferred: `powershell -ExecutionPolicy Bypass -File tests\run-suite.ps1` — redirects the suite's temp root into gitignored `artifacts\test-tmp` so one Defender exclusion on `artifacts\` covers every test write; see the script header) · E2E: `npx playwright test`
- Sidecar (Python): `pytest` in `sidecar/voice/` once it exists.
- You can view images: open PNG screenshots with the `read` tool — the model accepts image
  input. `qa` and `ui-reviewer` depend on this.
- The dev llama-server (strata provider) is **user-managed** — never kill, restart, or
  reconfigure it. Later (Phase 3+) the app's own ModelManager controls its own instance.
- You may start the Eva app for verification (`dotnet run ...`) but **always stop it
  afterwards** — never leave orphaned servers or processes behind.
### Process rules (Wave-13 retro, 2027-01-02 — a six-request widget task took >2 h; the waste was process, not product)

1. **Measure before designing async behaviour.** Any design that "waits for X to
   appear" (browser handoff, window, process) gets a 2-minute manual probe FIRST
   (direct launch / widget-alive probe). Wave-13 spent ~40 min across 6 probe
   scripts chasing a phantom 45–120 s Edge handoff — the real latency was
   1.0–2.1 s, and the "slow" runs were our own probes killing the widget
   mid-handoff (the launched bootstrap inherits the shell's kill-on-close job
   object).
2. **Probe budget: at most 2–3 runs per environment mystery**, then write down
   what is known and move on or re-frame the question. Never extend a budget
   for "one more" run.
3. **New/changed harness code runs against a live shell before it is called
   done.** `py_compile` is not verification. All four wave13 harness failures
   were defects the driver rewrite itself introduced (ctypes union form,
   tooltip popup mis-detection, flaky posted click, single-jump drag) — a
   5-minute targeted run would have caught every one a round earlier.
4. **Suite discipline:** always launch detached (`Start-Process` + a
   `Wait-Process` waiter — the 600 s shell cap kills foreground runs); kill
   only BY PID, never by command-line regex (a forward-slash pattern missed the
   backslash `artifacts\run` path and killed a green run); `tests/run-suite.ps1`
   is the only sanctioned path (artifacts/test-tmp redirect).
5. **Batch design changes BEFORE review rounds.** A post-review product change
   (the tracker's polling hardening) bought an extra review round; measure and
   decide first, then review once.
6. **Shell discipline on this machine:** always ASCII-only `.ps1` files for
   PowerShell (bash mangles inline `$_`/`$env:` — hit 4+ times this wave);
   AGENTS.md and most repo files are CRLF (an edit tool's LF `oldString` fails
   on them — splice via script or read+write); the harness must be invoked via
   the Git Bash absolute path (`system32/bash` WSL shadowing takes run.sh down
   the non-Windows branch).
7. **Tiered verification — full harness ONCE per wave, at the end.**
   Full runs (~13 min, 123 checks) are the pre-commit product gate and
   regression sweep — not a debugging tool. During a wave: (tier 0) verify
   each feature live as it lands; (tier 1) run any changed harness code in
   its *targeted section* against a live shell immediately (~5 min, e.g. the
   widget-only gate) — that is what catches driver bugs early and cheaply.
   Then freeze the product tree (rule 5) and run the FULL harness exactly
   once. If it fails: fix → targeted re-run of the affected section → one
   more full run. Budget: max 2 full runs per wave; a third means the
   problem is structural — stop and re-frame (rule 2). Wave 13 replayed
   under this policy: targeted widget gate right after the driver rewrite
   (would have caught D1–D3 in ~5 min) → glyph fix → ONE final full run
   ≈ 18 min of harness time instead of the actual ~40 (2 full runs + the
   targeted gate's attempts).
8. **Measure the suite on an idle machine — a loaded run is an invalid measurement.**
   Check for stray `dotnet`/`msbuild`/test-host processes before launching, and never
   run the suite while the user's session or your own probes are building or launching
   browsers. Wave 13 quoted **9 m 5 s** for the 2172-test suite — measured at 08:23
   right after the user's own filtered test run, with their Eva and ~35 browser
   processes active (the earlier attempt at 07:59 overlapped the Edge-probe chase).
   Idle re-measure of the same tree: **4 m 45 s** (2172/0/26) — matching the
   4:35/4:43 post-optimization baseline. The 2× gap was contention, not regression.
   Any duration quoted in a report must come from an idle-machine run.
9. **Suite cadence — focused tests during the loop, ONE full suite at the end.**
   The full suite (~4:45 idle, 2198 tests) is the wave-end regression gate, not a
   per-change tool — running it after every edit burns more time than it saves.
   During the loop, run only the touched area:
   `tests\run-suite.ps1 -Filter "FullyQualifiedName~RequestExecutorTests"`
   (several classes: `FullyQualifiedName~A|FullyQualifiedName~B`) — roughly 30 s to
   2 min per focused run. This pairs with the harness tiering (rule 7) into one
   wave-end sequence: feature live-verifies + focused tests per change (during) →
   freeze the tree (rule 5) → ONE full suite on an idle machine (rule 8) → ONE full
   harness. If a final gate fails: fix → focused re-run of the affected area →
   re-run the failed gate once; budget max 2 full runs per gate per wave — a third
   means structural trouble → stop and re-frame (rule 2). Cross-area regressions
   are exactly what the single final full suite is for; focused runs cannot see
   them, and that division of labour is the point.
10. **Cosmetic-only UI waves get a REDUCED gate (2027-01-02, user decision).** When a wave touches only UI cosmetics (widget/flyout styling, glyphs, colors, separators, Blazor CSS/resources) with no backend, contract or cross-area changes, replace the full xUnit suite + full harness with: (a) a FOCUSED suite run on the affected test classes only (`tests\run-suite.ps1 -Filter "FullyQualifiedName~A|FullyQualifiedName~B"` — e.g. WebStringsParityTests when Strings change, RequestsWebContractTests for Web DTO drift); (b) the targeted surface gate (`qa/widget_windows.py` for widget work, the targeted harness section for Blazor surfaces); (c) cheap broad-safety-net checks — `blazor-screenshot` + `browser-errors` catch global CSS/razor breakage across tabs in seconds; (d) a live probe for every behavior claim. Full suite + full harness RETURN at phase boundaries, backend-touching waves, or when a reduced gate fails. Rationale: the full gates are regression sweeps over untouched areas; on a cosmetic wave they measure nothing the targeted gate cannot see (~18 min of gate time per round was the dominant cost of Wave 14's review tail). The user's standing instruction: don't test what you didn't touch.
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

Binding rules live in THIS file (they are injected into every session). The full
phase/wave history — Phase 0 .. Wave 14, deliberate limitations, learned facts —
lives in **HISTORY.md** (repo root): read it on demand when a task needs prior-wave
context; it is NOT injected. Process-rule NUMBERS referenced elsewhere (rule 10 etc.)
stay in this file.

Snapshot (2027-01-02, HEAD `f33545b`): phases 0-10E + waves 11-14 done; Wave 14 =
cosmetic UI batch + popup-overlay retirement (owner-child popup windows). Next:
**Phase 11 (JIRA)** — or the Windows verification step for real Graph traffic at the
10E/11 boundary.

