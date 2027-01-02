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
  session), ui-review 7/10 → polish applied.
- **Phase 3 done** (commit `87febf8`, 2026-12-21): vision & voice sidecars —
  **Platform:** `ModelManager` (manifest download w/ SHA256 + Range-resume + `.verified`
  markers, seed-dir import for dev) spawning CPU-only llama-server (`-ngl 0`, dynamic
  port, per-run API key via `--api-key-file` 0600 — never argv), generic
  `ManagedProcessHost` (lazy start, health gate, crash-restart, 5-min idle-stop,
  kill-by-PID), `IAudioCaptureProvider` + Linux pw-record/arecord capture (RAM-only WAV).
  **Voice:** Python sidecar `sidecar/voice/` (FastAPI, faster-whisper large-v3-turbo int8
  + Libra-TTS ONNX, §6.5 contract, lazy loads, pinned revisions; measured: STT ≈1.0×
  realtime warm, TTS ≈3.5 s/sentence, RSS ≈3.3 GB) + backend `VoiceService`/
  `VoiceSidecarClient`/`AudioPlaybackService` + `/api/voice/*` (record start/stop w/ 120 s
  cap, state, transcribe, speak) + widget Talk button (record → transcript editable in
  prompt, watchdog recovery, state polling) + read-aloud routing (template target
  `audio` → TTS → tracked pw-play). **Vision:** `IVisionProvider` + `LocalVisionProvider`
  (base64 data-URL content parts, strict §6.1 parser, SkiaSharp ≤1024 px CatmullRom
  preprocessor w/ 100 MP decode budget), template #6 (VLM Markdown, `source:"screenshot"`)
  + #8 (screenshot→todo proposal, chat-only until Phase 5), `vision:enabled=false`
  default (§13). SSE shutdown hardening (hub `Shutdown()` on ApplicationStopping,
  5 s cap — 30 s drain → 40 ms). 382/382 xUnit tests; harness grown to 32 checks
  (voice health/transcribe/speak/talk, vision-disabled fallback, opt-in vision smoke:
  real VisionPsy2 golden fixture, 2.8 s CPU-only); QA PASS 32/32, ui-review 7.5/10 SHIP
  → affordance polish applied (hint contrast 6.44:1, Talk-chip border via code-behind
  class sync, Rec-dot desaturation, amber transcript cue, idle microcopy).
- **Phase 4 done** (commit `3a89ac6`, 2026-12-21/22): worklog generation —
  **Pipeline:** `WorklogPipelineService` ticks every 60 s (configurable) only while
  screen recording is ON and the user is not idle; stage 0 = rule engine (config-bound
  compiled regexes per project, first match wins, 1 s match timeout) over the X11
  foreground window → JSONL entry; stage 1 VLM seam present but capture-off on this box
  (honest degraded state via `/api/state` → `worklog:{captureAvailable,reason,sessionType}`);
  dedupe = same window context extends the open span. **Segments/breaks (§5.4):** toggle
  authoritative — ON opens a work segment, OFF closes entry+segment and opens a break.
  **Vault (§6.7):** daily `worklog/YYYY-MM-DD.jsonl` + `segments-*.jsonl`, vault-first,
  Git commits batched (daily / `POST /api/worklog/sync` / shutdown — never per tick),
  conflict-checked read-modify-write (expectedHash + bounded retry), `started_at` indexes.
  **API:** `POST /api/state/recording/screen`; `GET /api/worklog` (day-grouped + derived
  spans), `/segments`, `PATCH /{id}` (whole edit under the session gate — user fields vs
  Eva-owned fields, 8 KB caps, vault fallback on cache miss), export (Markdown/CSV with
  BOM + formula-injection guard), sync; SSE `worklog-updated` + `recording-state`
  (event-driven delivery — the old 15 s heartbeat-drain latency is gone).
  **UI:** Blazor Work Log tab (timeline of segments/breaks + entries, detail/edit panel,
  day/week grouping, filters, export, sync, degraded banner, SSE live) and the widget
  Rec 60s chip is LIVE (posts the toggle API, red ● indicator).
  **Platform:** `X11ForegroundWindowProvider` (libX11 P/Invoke `_NET_ACTIVE_WINDOW` →
  `_NET_WM_NAME`/`WM_NAME` + `_NET_WM_PID` → `/proc/comm`; per-tick open/close + custom
  `XSetIOErrorHandler` so an X server crash is diagnosable instead of a silent
  `exit(1)`), `LinuxIdleDetector` (KScreenLocker `GetSessionIdleTime` ms; failure →
  not-idle, toggle authoritative; zombie-reaped qdbus), `LinuxWorklogEnvironment`
  (`XDG_SESSION_TYPE` + honest reason matrix), session-conditional `WorklogPlatformFactory`
  (Windows → §13 fakes until Phase 8).
  Review: 2 MAJOR (PATCH-vs-tick vault race → gate-held edit + 2 deterministic barrier
  tests; Xlib I/O-error exit(1) → per-tick connection + IO handler) + 9 MINOR fixed;
  3 new §16 rows (+1 spec correction: stage 0 = title+process, window class dropped).
  490/490 xUnit tests; harness grown to 39 checks (+7 worklog: toggle/entry/edit/export/
  sync/ui + wiki-tab switch + widget-rec toggle). QA PASS 39/39 on an unlocked session
  (incl. the live XTEST widget trio + Rec toggle; the one MAJOR found mid-round — the
  Work Log tab 400'ing on the client's empty filter params — fixed both sides: server
  treats empty/whitespace as absent, client omits empty params). ui-review: first pass
  7/10 NO-SHIP (dead gutter, unreadable confidence digit, debug-string banner) → 10-point
  polish pass (root cause of the gutter: a shrink-wrap bug that also hit the Chat panel)
  → re-judgment **8/10 SHIP**, strongest surface in the app; chevron contrast nit fixed
  (0.65 opacity, ≥3:1). Also fixed the ModelDownloaderTests progress flake (sync
  IProgress recorder — ThreadPool delivery had no ordering guarantee).
  Next: **Phase 5** (TODO list + Audio→TODO + action handlers).
- **Phase 5 done** (commit `be92ec7`, 2026-12-22): todo maintenance —
  **Domain:** todos as Markdown+YAML-frontmatter files in vault `todos/` (source of
  truth, conflict-checked RMW w/ expectedHash), SQLite cache + FTS5 + cache-miss
  self-heal + startup rebuild (schema v2); REST+SSE (`/api/todos`, filters
  status/source/project/q, quick-add, PATCH/DELETE, `todo-updated` events).
  **Actions (§6.8):** registry with the 5 platform-independent handlers
  (`todo.create`, `todo.schedule_reminder`, `wiki.create_entry` → `wiki/inbox/` only,
  `text.copy` wl-copy/xclip seam, `url.open` http/https-only xdg-open seam),
  single-flight execution, outcomes logged back onto the todo record;
  `ReminderSchedulerService` (30 s sweep, batched writes, `notification` SSE);
  **chat confirmation:** "ok, please do this" (config-bound EN+DE phrase list)
  intercepted before the LLM call — executes ONLY the conversation-bound pending
  action via the same single-flight path; unbound → deterministic clarification,
  nothing executes. **Proposals:** every todo gets ≥1 proposal guaranteed (LLM
  strict parse → deterministic fallback due→reminder else text.copy; MockProvider
  marker-dispatched per §13).
  **Audio→TODO (§5.4):** toggle → rolling mic capture (fixed ~30 s chunks + RMS
  trailing-silence trim, no VAD model — §16 deviation), audio RAM-only (§6.1 —
  sidecar spool pinned to the endpoint cap after review M1), STT via sidecar,
  transcripts → vault `voice/transcripts/*.jsonl` + FTS5, LLM extraction pass
  (90 s tick, normalized-title dedupe) → voice proposals persisted in
  `voice/proposals.json` (accept → real todo `source=voice` + ≥1 proposal;
  reject/edit while pending), `AudioRecording` indicator + SSE events; default OFF;
  config-gated E2E fixture seam for QA.
  **UI:** Blazor TODO tab (list/filters/quick-add/detail-edit, per-row proposal strip
  w/ "Do it" + outcome, voice-suggestion band accept/edit/reject, reminder toasts),
  widget Audio→TODO chip (red ● live / violet armed; Talk disabled while listening —
  shared mic) + tray red dot; i18n web 156/156 + shell 70/70 with machine parity
  tests. Review: code-review FIX-THEN-SHIP — M1 (sidecar spooled >1 MB mic audio to
  disk, §6.1 violation → `MultiPartParser.spool_max_size` pin) + M2 (unbounded inline
  LLM on quick-add/accept/chat-confirm → 15 s bounded CTS → deterministic fallback)
  + m3 (reminders on done todos) + m5/m6/m8/m9 fixed; ui-review **8.5/10 SHIP**
  (TODO tab meets/beats the Work Log 8/10 bar) → Talk-disabled inversion, 900px
  badge-crush, proposal-card dead space + detail empty state fixed.
  663/663 xUnit + sidecar pytest 18; harness grown to 54 checks (+15: todo CRUD,
  "Do it" w/ SSE proof, chat-confirm bound+unbound, voice roundtrip via the E2E seam,
  default-off ×2, German backend, widget audio chip). QA PASS 54/54 on an unlocked
  session; DoD proven: voice TODO appears with suggestion + todo suggestion executes
  end-to-end. Next: **Phase 6** (Wiki maintenance).
- **Phase 6 done** (commit `9b4b810`, 2026-12-22): wiki maintenance —
  **Domain:** accepted entries as Markdown+YAML-frontmatter files in vault
  `wiki/<slug>-<idslice>.md` (slug frozen at creation; the `context:` boolean is the
  §5.5 chat-grounding toggle; no `status` key — accepted-ness structural), pending
  proposals only in `wiki/inbox/`; approve = ONE-commit move (`MoveRecordAsync`)
  preserving id/createdAt/source/source_context. FTS5 (`wiki_entries_fts` external
  content + triggers; LIKE degrade), schema v4→v5 (`embedding_hash` + one FTS
  'rebuild' per migration so legacy DBs keep search). REST+SSE: `/api/wiki*`
  (list/create/patch/delete/context), `/api/wiki/inbox*` (list/detail/approve/
  discard), `/api/wiki/search` → `{hits, searchMode}`; `wiki-updated` (6 kinds).
  **Template-3 (§5.5):** draft turns auto-persist to the inbox on completion
  (bounded 15 s CTS → deterministic fallback ALWAYS persists a proposal; raw draft
  JSON never streamed — one readable preview); `{wiki_context}` producer for chat
  grounding (cap `wiki:maxContextChars`=4000).
  **Embeddings (§16):** `wiki:embeddings:enabled` default **off**, provider
  `mock|nemotron`. Mock = SHA-256 token hash → 2048 signed buckets → L2-normalized
  (prefix tokens load-bearing; whitespace → honest zero vector). Nemotron =
  dedicated llama-server (`--embedding -c 2048 -ngl 0`, lazy spawn via ModelManager,
  `/v1/embeddings`, loopback guard, per-run API key via 0600 file — never argv).
  Document string = title+tags+body (4000-char truncation), SHA-256 in
  `embedding_hash` (unchanged doc+identity ⇒ never re-embed); index identity in
  `settings.wiki_embeddings_identity` (mismatch ⇒ clear ALL vectors first).
  Hybrid = RRF k=60 over FTS + cosine legs (cos ≤ 0 filtered); `searchMode` honest
  (fts|hybrid); scores mode-dependent — never rendered.
  **Real-model DoD (Nemotron-3-Embed-1B-Q4_K_M on llama.cpp b13558):** 2048D,
  ‖v‖₂ deviation 9.7e-09, prefix cos 0.843 (query ≠ passage — prefixes are
  load-bearing), ranking 0.82 vs 0.31, warm embed 32–49 ms, warm search 38–48 ms,
  cold path (seed copy + hash + spawn + load + embed) ~2.2 s, server RSS ~1.3 GB
  (§8 estimate holds), graceful shutdown stops the server.
  **UI:** Blazor Wiki tab — inbox review band (approve / edit&approve with prefetched
  overrides / discard-with-confirm + designed inbox-zero strip), entry list with
  debounced search + mode badge + tag filter + sort, §5.5 context chip, always-present
  detail column (expectedHash edit → 409 → reload + retry once, delete-with-confirm),
  manual create (directly accepted), SSE live refresh (no polling); i18n web 221/221
  (+66 wiki.* keys EN+DE, parity test).
  **Review:** code-review FIX-THEN-SHIP (no BLOCKER/CRITICAL/MAJOR) — 5 MINOR fixed
  (M1 list-q FTS sanitizer, M2 path pinning against hostile ids, M3 edit-hash
  snapshot vs SSE clobber, M4 discard event only on actual delete, M5 quote-aware
  ParseTags for comma round-trip) + Nemotron `AllowAutoRedirect=false` nit; the
  harness caught 2 real bugs review missed — approve read the cache-only inbox row
  (body/tags silently dropped → bodyless approved entries) and FTS5 `snippet()`
  NULL → search 500 (manual create without body) — both fixed + 10 regression tests
  (818→828). ui-review **8.5/10 SHIP** (meets the TODO-tab bar, no must-fix) →
  polish applied (conversation-GUID truncation chip, inbox-zero glyph, "Entry
  details" caption).
  828/828 xUnit; harness grown to 64 checks (+10: 8 wiki API + wiki-ui + wiki-german).
  QA PASS 64/64 on an unlocked session; DoD proven: draft → inbox → approve →
  searchable entry end-to-end (API + UI + real model). Next: **Phase 7** (Windows).
- **Phase 7 done** (2026-12-23): Windows switch — unit tests and harness run on Windows 11;
  fixes for `~` paths, `.exe` lookup, sidecar venv path, vault line endings
  (`.gitattributes`), wiki path guards; Credential Manager secret store (§6.9), Windows
  `text.copy`/`url.open`, kill-on-close job object; no foreground window on Windows until
  Phase 8. 847 xUnit passed / 14 Linux-only skipped; harness 71 pass / 4 skip.
  **Linux re-verification (2026-12-23, on 756f1d2):** build 0 errors / 0 warnings
  (after fixing two PRE-EXISTING CS8604 warnings in WikiApiTests — the `!` sat on the
  Task instead of the awaited result; confirmed present on clean 67a9f4e, not a
  Phase-7 regression); xUnit **844 passed / 0 failed / 13 skipped** (all 13
  Windows-only: WindowsPortabilityTests + WindowsPlatformServicesTests); harness
  `qa/run.sh phase7-linux` **64/64 PASS — identical check set to Phase 6b, no
  regressions**; sidecar pytest 18 passed. Windows re-run on 1dc84c9 (clean tree):
  847 passed / 0 failed / 14 skipped. The totals (861 Windows vs 857 Linux) differ as
  expected, no tests are missing: a skipped `[WindowsTheory]` counts once instead of
  once per `InlineData` row (two theories with 4 + 2 rows in WindowsPortabilityTests).
  **Open:** real models (llama-server, voice sidecar) unverified on Windows;
  wiki-embeddings production default still undecided (§16).
  Harness: set `EVA_QA_SIDECAR_PYTHON`; never run it concurrently with `dotnet test`.
  Next: **Phase 8** (Windows capture & audio).
- **Phase 8 implemented, DoD NOT yet met** (2026-12-23): window titles + idle, WGC capture,
  60 s tick, Screen button, Partial overlay, WASAPI mic + opt-in system audio, Windows
  playback; three review rounds fixed (part C fixes not re-reviewed). 938 xUnit passed /
  14 skipped; harness 80 pass / 3 skip.
  **Open:** workday-long tick stability; real region grab, multi-monitor and popup
  exclusion; all WASAPI behaviour on real hardware (only fakes so far); VRAM policy (§8,
  `models:ngl` still 0); real vision/voice models on Windows; local
  API token for capture endpoints (§9).
- **Phase 9 implemented, DoD NOT yet met** (2026-12-23): GitHub Copilot provider
  (official SDK + installed CLI, own OAuth app device flow, images rejected, background
  calls opt-in) and M365 (MSAL, Copilot chat beta, mail/Teams counters → one todo per
  category, `mail.draft`/`teams.draft` with preview + two-click confirm); counter click
  opens the filtered TODO list. Both reviewed and fixed (fixes not re-reviewed).
  990 xUnit passed / 15 skipped; harness 83 pass / 3 skip.
  **Verified by the user (2026-12-24, Windows work PC):** GitHub Copilot sign-in with
  Eva's own OAuth app (device flow) and chat in the Blazor Chat tab work on the real
  service. Signed-in on-disk leftover check (§6.1, text only — images are rejected):
  a marker sent in chat was found in none of the files changed that day (< 50 MB) under
  `%LOCALAPPDATA%\Eva\copilot`, `%LOCALAPPDATA%\copilot`, `~\.copilot` and `%TEMP%`;
  it is in the vault and Eva's SQLite cache, as intended. Killing Eva mid-turn was not
  tested.
  **Open:** M365 admin consent — nothing verified on a real tenant; draft-confirm UI and
  widget counter click not tested by hand; local API token (§9).
- **Temporary Graph Explorer token mode** (2026-12-24,
  `prompts/m365-graph-explorer-token-test-mode.md`, `m365:testTokenMode`, default off):
  widget popup for a RAM-only token, reviewed and fixed (fixes not re-reviewed). 1004
  xUnit passed / 15 skipped; harness 89 pass / 3 skip.
  **Verified by the user on real Graph:** mail and Teams unread counters show plausible
  values. Not yet verified: popup on token expiry, M365 chat, drafts. No local API key
  (user-accepted for this test mode).
  **Linux re-verification (2026-12-24):** build 0/0; xUnit **988 passed / 0 failed /
  22 skipped** (all Windows-only); harness `tokenmode-linux` **70 pass / 0 fail /
  5 skip — QA PASS** (the tokenmode popup driver is Windows-only by design; the
  endpoint's API surface is covered by `M365TestTokenTests` + the existing
  `m365-default-off` check). No sidecar changes.
- **Phase 10 started (2026-12-24): SPECS2 (AIWorkFlow) integration — spec pass 10A done.**
  Decisions (user, 2026-12-24): **semantic adoption** — SPECS2's file contracts bind
  (pointer workflow folders `01-Requests`/`02-AiActionProposals`/`03-ApprovedActions`,
  per-request data folders with `metadata.json`/`request.md`/`log.jsonl`/`action-NN.md`/
  `attachments/`, single-writer/reader ownership, atomic-rename transitions) but NO
  four-process split — Collector/Proposer/ReviewApp/Executor run in-process; **immediate
  replacement** of the legacy proposal stores (todo `actions:` frontmatter, `wiki/inbox/`,
  `voice/proposals.json` → pipeline `action-NN.md` + stage-02 views; pending ones migrated);
  **Skills + Agents.md live in the vault** (`skills/<Name>/Skill.md`, user-extensible,
  `implementedBy` → code-registered handlers); **attachments early** (25 MB default limit,
  sanitized names, executor path validation); **counter tiles = `01-Requests` backlog count**
  per task type. SPECS.md updated: §5.5 Tab 5 (Requests/ReviewApp) + Tab 1/4 re-pointed,
  §5.6 counter policy, §6.7 vault layout + record formats + cache schema v7 (`requests`,
  `request_actions`, `skills`; legacy mirrors retired), §6.8 handler→skill note, new **§6.10
  Request pipeline & skills** (the binding contract; `SPECS2.md` at repo root stays the
  reference), §7 `IRequestCollector`/`ISkill`, §12 `Services/Requests|Skills`, §14 renumbered
  (**10 = Requests pipeline & skills, 11 = JIRA — first config-driven adapter proving
  extensibility, 12 = Polish**), §15 risk 14 (attachment vault growth), §16 six new rows,
  §18 SPECS2 §11 questions resolved. Next: **10B request core** (backend-engineer: domain
  model, vault writer, state machine, cache v7, REST/SSE, manual intake + E2E fixture seam
  — additive only, legacy stores untouched), then 10C skills+proposer, 10D review UI +
  migration switch-over (pending legacy proposals move into request data folders here),
  10E adapters/attachments/counters, 10F harness+QA.
- **Phase 10B done (2026-12-24): request pipeline core (additive).** New
  `Services/Requests/`: domain model + file-format parsers (`RequestRecords.cs`); vault
  store (pointer workflow 01/02/03 with atomic moves + traversal guards,
  `Data/yyyy/MM/dd/#####` folders, `metadata.json`/`request.md`/append-only `log.jsonl`
  with half-line truncation/`action-NN.md`, per-type-per-day ID allocation with restart
  scan, expectedHash RMW); state machine (transition table, approve subset, reject,
  refine, deterministic executor seam, SSE `request-updated`, E2E gate `requests:e2e`
  default off); cache schema **v7** (`requests`/`request_actions`/`skills` with
  **composite keys `(task_type, id)`** — the sequence is per type per day, so the §6.7
  sketch said `id PRIMARY KEY`; §6.7 corrected + §16 row; API routes carry
  `{taskType}`); rebuild-from-vault (status derived from pointer location); REST+SSE API
  (`/api/requests…`, foreign-origin 403, 400/404/409 shapes). Review: FIX-THEN-SHIP —
  M1 (git commit outside `VaultStore._writeLock` → `index.lock` race; now via
  `CommitPendingAsync`, lock order `_gate → _writeLock` documented) + 5 MINORs (JsonDocument
  leak, tolerant parse on corrupt `taskType` — rebuild survives, `ExecuteApprovedAsync`
  admits `Approved` only per SPECS2 §7.3 retry path, hostile frontmatter ids → 4xx shapes,
  `VaultException` catches on propose/execute) + NIT cluster (pointer-move hash,
  commit-boundary guarantee, dead code removed, docs); +5 regression tests. Build 0/0;
  xUnit **1046 passed / 0 failed / 22 skipped**; harness `phase10b-linux` **70/0/5 QA PASS**
  (first run 3 XTEST fails — session locked; clean re-run after unlock). Legacy stores
  untouched (switch-over is 10D). **10C backlog:** frontmatter-id-vs-filename reconcile
  (cross-file write risk); uncommitted writes after a throw (compensating pattern?).
  Next: **10C skills + proposer**.
- **Phase 10C done (2026-12-24): skills + proposer.** New `Services/Skills/`: skill
  contract (`SkillContracts.cs` — tolerant parser, folder name = canonical identity,
  `[*]` wildcard, NoAction sentinel), 8 v1 skills + `Agents.md` defaults
  (`SkillDefaults.cs`), content-hash-cached discovery, idempotent seeder (only when no
  `Skill.md` exists; user edits never touched). Proposer: strict marker+parser gate
  (unknown skill / taskType mismatch / unresolvable `implementedBy` → `ProposalException`,
  never persisted), 15 s CTS, log-based retry counter (`proposal.failed` after the last
  `proposal.requeued`; `metadata.json` stays §3.3-true), `_failed` quarantine + manual
  requeue reset, single-flight scan loop (60 s default, `requests:proposeScanSeconds`,
  kill-switch default ON; `EvaApiFactory` disables the gate for test hermeticity). Both
  10B backlogs resolved: action-id pinned to the filename slot (+ `out idMismatch`),
  abort-commit compensation on all 6 transitions. Review: FIX-THEN-SHIP (no
  BLOCKER/CRITICAL/MAJOR) — fix block: prompt caps (§8: 128 KB total budget, dynamic
  request budget, 64 KB skill-file cap checked before the full read), summary/subject
  newline collapse (CHOSE collapse over reject; extended to `RefineActionAsync` — same
  defect class), prompt-injection regression test, vacuous hash assertion fixed, seeder
  top-level scoping, trailing newline, scan warning-spam filter. **Deferred to 10D:**
  MINOR-3 (seeder crash window → repair policy + §16 row), NIT-3 (stray-archived retry
  cycle), NIT-4 (Copilot `backgroundCalls` capability check). Build 0/0; xUnit **1099
  passed / 0 failed / 22 skipped**; harness `phase10c-linux` **70/0/5 QA PASS**.
  Next: **10D review UI + migration switch-over**.
- **Phase 10D-1 done (2026-12-24): request executor + deferred 10C items.** Real executor
  (`RequestExecutorService` + `RequestExecutorLoopService`): 03-scanner (10 s default,
  kill-switch, single-flight, never-throw) → runtime skill resolution via discovery →
  handler bridge (thin; handler validation stays authoritative) → SPECS2 §7.3 retry
  (1/2/4/8 s backoff, max 5/run, Zero-Delay test seam) → result write-back
  (`action-NN.md` + `log.jsonl`) → pointer rules (all terminal → deleted; pending → stays
  in 03) → finalize (`completed` / `failed`) → `_deadletter` after 3 accumulated processing
  failures (immediate when the data folder is missing) → `RetryFailedRequestAsync`
  (failed→approved, one commit, SSE `retried`) as the 10D-2 UI seam. Architecture: executor
  ORCHESTRATES, pipeline keeps the gated transactions — handler leg runs OUTSIDE the gate
  (backoff sleeps never block user transitions; parallel ≤4 requests, sequential per
  request), apply re-validates inside the gate (external change between leg and apply →
  409 superseded, never clobber). Review FIX-THEN-SHIP (1 MAJOR + 7 MINOR, no
  BLOCKER/CRITICAL): scan cap 100 enforced, backoff-schedule + superseded + archive-conflict
  tests, `/execute` serialized behind the same single-flight, canonical pointer-shape
  checks, docs aligned (cumulative dead-letter counter), archive crash window closed
  (marker+move in ONE commit, `UndoLastLogEventAsync` on conflict), explicit
  `StartupRebuildSignal` replacing the fragile skills-table proxy. Three stable full runs.
  Deferred to 10E/10D-2: FindPointer stage-shadowing (no real conflict), seeder default
  re-create (intended repair policy), dead-letter conflict loop (intentional loud design),
  discovery enumeration caching (perf note). Build 0/0; xUnit **1120 passed / 0 failed /
  22 skipped**; harness `phase10d1-linux` **70/0/5 QA PASS**. Next: **10D-2 review UI + migration
  switch-over**.
- **Phase 10D-2a done (2026-12-24): migration switch-over (backend).** Legacy proposal
  stores REPLACED by the request pipeline (user decision „immediate replacement"): all three
  producers re-pointed — voice extraction → `Voice` request (Dedupe incl.
  `QueryRecentSubjectsAsync`), Template-3 wiki drafts → `WikiDraft` request (outcome carries
  `RequestId`, no more inbox), todo suggestions → `TodoFollowUp` request (source.reference =
  todo id, idempotent via `ExistsBySourceRefAsync`). New core path
  `CreateProposedRequestAsync` (born-proposed: metadata `status: proposed` from birth, pointer
  directly in `02-AiActionProposals`, ONE commit — deliberately bypasses the proposer loop).
  One-shot idempotent migration of pending legacy records (voice `proposals.json`,
  `wiki/inbox/`, todo `actions:`) with consumption semantics (records leave the legacy stores
  for good; marker `requests.legacyMigration.v1` in cache settings is only a fast path;
  re-run after marker loss = no-op). Legacy writers frozen (lazy
  `Func<ILegacyProposalFreeze?>` factory breaks the DI cycle; fail-open by design; kill-switch
  `requests:legacyMigration:enabled` default on, off in `EvaApiFactory`). Lead decisions:
  `wiki.create_entry` writes the FINAL accepted entry (request approval IS the review gate —
  no double review, no stranded inbox entries); wiki body survives the payload path via
  `Frontmatter.Quote` escape → bridge `---\n…\n---` → `Unquote` (DoD test: byte-identical
  round-trip with `\n\n`). Schema v7→v8 (`requests.source_ref` + index),
  `GET /api/requests?sourceRef=` for the 10D-2b bands. Review FIX-THEN-SHIP (2 MAJOR + 1
  MINOR): M1/M2 crash windows closed (skip branches now consume — reference check for voice,
  Todo-pattern consumption for wiki inbox), m3 corruption isolation (type-safe parsing +
  per-store try/catch, marker only on full pass). m5 crash window (second entry on re-run
  after leg crash) deliberately accepted + documented, consistent with `todo.create`.
  Deferred to 10E: m4 (`EnsureProposalsAsync` check-then-create race), v7→v8 ALTER test.
  Interim: legacy UI bands render empty until 10D-2b (documented, accepted). Build 0/0;
  xUnit **1135 passed / 0 failed / 22 skipped**; harness `phase10d2a-linux` **60 pass /
  10 fail / 5 skip** — all 10 failures are stale checks asserting the replaced legacy
  flows (voicetodo-proposal, todo-crud, todo-doit, wiki-inbox-*, todo-ui,
  todo-voice-accept, wiki-ui), diagnosed as expected, NOT product regressions. Lead
  rewrote the 7 API-level checks against the pipeline (TodoFollowUp via sourceRef,
  born-proposed WikiDraft, approve→executor-loop→completed, new `requests-lifecycle`
  manual-intake check; `requests__proposeScanSeconds=3` / `requests__executeScanSeconds=2`
  accelerate the scan loops) — the 3 UI checks wait for the 10D-2b selector inventory.
  Lead fix during the UI rewrite: **voice-todo provenance** — the thin executor bridge
  (no synthesis) + `TodoCreateActionHandler` with `Source: null` silently dropped the
  `source=voice` origin of voice todos (Phase-5 regression). Fixed producer-side: the
  voice extraction payload now carries `source: "voice"` and the handler maps context
  `source` → `TodoSource` (invalid hint → honest failed outcome, never a silent default);
  +3 regression tests in ActionHandlerTests.
- **Phase 10D-2b done (2026-12-24): review UI + migration switch-over.**
  **UI:** new Tab 5 "Requests" (the ReviewApp): `RequestsPanel.razor` — stage views
  (all/queue/review/executing/terminal, folder glyphs 01/02/03/✗), taskType+status
  filters, request rows (stage badge, status chip, task-type badge, action summary
  strip, time), detail column (request.md as `<pre>`, action cards with per-action
  status/result/payload disclosure + refine form, log.jsonl trail, approve-all/selected
  + two-step reject + retry), `?taskType=` deep link; TODO suggestion band re-pointed
  to the pipeline (`TodoFollowUp` + `sourceRef` join) with per-row `.todo-doit` strips
  and whole-request approve (D1 — per-action subset approval lives ONLY in Tab 5);
  Wiki inbox band REMOVED (request approval IS the review gate — no second gate);
  client contract mirrors (`RequestModels.cs`, `SkillLabels.cs`), EvaApiClient +6/−9
  methods, legacy proposal DTOs out; i18n web 302/302 + shell 101/101 (parity test
  gained dead-key absence assertions + a 57-key request-fact); 5 new TestServer
  contract tests deserialize live JSON into Eva.Web records (DTO drift fails the suite).
  **Backend fixes during the round:** (1) LIST view carries action summaries now —
  bulk `(task_type, request_id)`-pair query (the band/row strips/Tab 5 rows consume
  them; the detail stays vault-first). (2) **Subset-approve semantics (review MAJOR):**
  unselected proposed actions flip to `rejected` in the SAME transition (logged as
  `action.declined`, UI hints it before the click) — leftovers were orphaned forever
  before (request → approved→completed; every per-action transition requires proposed).
  SPECS.md §16 row + ReviewApp text updated. (3) Detail race (review MINOR): generation
  guard on open/close/refresh (stale responses dropped, old detail never stays
  interactive). (4) Dead `wiki-inbox-*` CSS section removed; XSS grep clean.
  **Harness:** UI checks rewritten from the selector inventory — `todo-ui` (band +
  per-row Do it → executor → completed), `todo-voice-accept` (Tab 5 approve →
  source=voice todo, §5.4 DoD), NEW `requests-ui` (stage views, rich completed detail,
  SSE live refresh), `wiki-ui` (inbox-band-gone assertion + entry list/search/detail/
  context/manual create), `wiki-german` (band gone + localized Tab 5 label); 4 harness
  bugs fixed en route (TDZ `sendJson`, Mock-title truncation matching, wiki prompt
  suffixes, exact title match for the lifecycle row — its TodoFollowUp subject
  CONTAINS the lifecycle subject). Build 0/0; xUnit **1146 passed / 0 failed /
  22 skipped**; harness `phase10d2b-linux` **72 pass / 0 fail / 5 skip (Windows-only)
  — QA PASS**. ui-review round 1 (Requests tab NO-SHIP): 2 MUST-FIX fixed — the
  detail column's flex-shrink squashed the request-body `<pre>` to a ~20px sliver
  (`.worklog-detail > * { flex-shrink: 0 }` — natural stacking, column scrolls) and
  row selection compared `Id` alone — request ids are per-type-per-day sequences
  (§6.7), so three rows of different types shared one `.active` highlight (composite
  key `_selectedTaskType` in row/open/refresh); SHOULD: source reference now
  ellipsized on one line (no mid-token wrap) with the redundant kind prefix stripped,
  muted-text contrast measured 6.2:1 (`--eva-muted` on `--eva-panel` — passes, no
  bump); NIT: labelled action counts ("1 action" / "{0} actions", EN+DE) and
  title-case priority. Re-run + re-review: **8/10 SHIP** — both MUST-FIXes
  decisively resolved (single `.active` row confirmed by pixel scan; body renders
  legibly), contrast independently verified (6.19:1 panel / 6.98:1 row), the five
  remaining surfaces all SHIP / SHIP-WITH-POLISH. Round-2 SHOULDs fixed on the
  spot: band density cap (`.request-suggestions-body` 40vh + internal scroll —
  the band never eats the whole viewport) and German pluralization
  (`suggestionsPendingOne` "1 Anfrage wartet auf Prüfung" / `…Many` "{0} Anfragen
  warten auf Prüfung"; EN split the same way). Remaining NITs carry over from
  earlier phases (wiki context-chip fill-only state / delete tint, culture-
  invariant DE dates, empty-state glyph) — deliberately deferred, see
  limitations. Next:
  **10E adapters + attachments + counters**.
- **Phase 10E implemented (2026-12-24): collectors + attachments + counter backlog**
  (10F harness/QA included; real Graph traffic still verifies on Windows at the
  10E/11 boundary per §14). **Collector engine (10E-a):** `IRequestCollector` +
  adapter registry (§7 contract), `RequestCollectorService` (per-type `config.json`
  scan + Due-Gate via `pollIntervalMinutes`, single-flight, never-throw, log-throttle
  for unavailable adapters), `RequestSeenIndex` (`.seen.json` externalId→id, 90-day
  retention prune, missing/corrupt→rebuild from `metadata.json`, **stale-index merge**
  from recent metadata after the review MAJOR-adjacent MINOR — closes the crash window
  where request-commit and seen-save are separate commits), idempotent config seeder
  (`Mails`/`Teams` graph configs), `manual` adapter = no-op (intake stays
  `POST /api/requests`), request log actor now `user` on manual intake / `collector`
  on collected items. **graph adapter + attachments (10E-b):** `GraphRequestCollector`
  (`settings.kind` mail|teams; unread inbox per item `graph:inbox:<msgId>` with
  attachment download, unread chats `graph:chat:<chat>:<msg>` with self/pre-read/system
  filters; one page per poll — `@odata.nextLink` pagination a documented follow-up;
  `GraphCollectorUnavailableException` + state-based hourly log throttle);
  config-gated **fake seam** `requests:collectors:graphFake:enabled` (default off;
  deterministic canned items + attachment — the Linux/harness proof path, xUnit- and
  DI-tested both branches). `RequestAttachments`: sanitize (path separators/control
  chars/leading dots, `..`-run collapse, 120-char cap), `-1`/`-2` collision suffixes
  (never overwrite), per-type size cap (`maxAttachmentMb`, default 25) →
  `<name>.skipped.txt` placeholder note (metadata only, never contents), relative
  `## Attachments` references (line-anchored idempotency after review), inbound
  (collector) + outbound (executor seam) writers via `VaultStore.WriteRecordBinaryAsync`
  (no hash-store rows — reconciliation stays clean), batched commits, executor path
  validation gate (no traversal/absolute/`..`). Attachment-write failure now appends
  `collector.attachment_failed` to the request's `log.jsonl` (review MINOR-3).
  Known trade-off (documented): attachments download before the service's dedup filter
  (adapter can't know seen ids pre-call) — bounded by page size × poll cadence.
  **Counter backlog (10E-c):** §5.6/10A policy implemented — `mail`/`teams` tiles count
  the task type's `01-Requests` **top-level `*.ptr`** (`_failed/` excluded, missing
  folder = 0), cached in SQLite (`counters.source=pipeline:<Typ>`, stale-on-count-error
  semantics), refresh EVENT-DRIVEN via the new `RequestPipelineService.Updated` seam +
  startup + ~60 s safety net (`requests:backlogScanSeconds`, kill-switch
  `requests:backlogLoop:enabled`). M365 unread counters + mock stand-ins DEREGISTERED
  as `ICounterProvider` (one number, one source; classes stay, documented),
  `CounterRefreshService` skips pipeline-owned ids as defense-in-depth; the Phase-9
  counter→todo bridge is UNWIRED (`CounterTodoCreator` + `m365.todo.*` keys kept as
  historical; existing counter todos are user data, untouched). SPECS.md §16: new row
  "Counter tiles = pipeline backlog, implemented (Phase 10E-c)" + three supersede
  knicks (no deletions). **Widget (10E-d):** tile click deep-links pipeline tiles to
  the Requests tab (`?taskType=Mails|Teams`, static `PipelineTaskTypes` map —
  presentation logic, no API change); other tiles keep `?project=`. i18n: no changes
  needed (tooltip = backend label). **Review round:** FIX-THEN-SHIP (1 MAJOR + 3 MINOR
  + NITs, no BLOCKER) — MAJOR: collector never enforced domain limits (oversized body
  = permanent filing failure + endless retry) → honest capping in `CreateFromItemAsync`
  (subject/body/sender, `RequestLimits` single source, ellipsis inside the limit) +
  tests; MINORs: seen-index stale merge (fix), attachment-before-dedup (documented
  trade-off), attachment-failure audit trail (fix); NITs: line-anchored heading
  check, numeric `maxAttachmentMb` accepted, retention comments sharpened. Lead fix
  outside the review scope (same defect class, found while implementing the MAJOR):
  the voice extraction parser REJECTED the whole batch on one oversized title — now
  caps the title instead (cap-and-file, never fail-forever) + regression test; the
  service-side subject cap stays as defense-in-depth. **10F harness:** graph-fake
  enabled in the main run (`requests__collectors__graphFake__enabled=true`,
  scan 3 s); `state` check rewritten (mail/teams = non-negative int backlog +
  not-stale, startup-race retries; jira_new/roadmap_ready stay mock 2/4);
  `counter-deeplink` → `?taskType=Mails`; new `collector-e2e` (3 canned Mails + 1
  Teams via stable externalIds, attachment round-trip `invoice-4711.txt` +
  request.md reference) and `counter-backlog` (API tile == vault `01-Requests`
  pointer count, convergent retry). xUnit **1258 passed / 0 failed / 22 skipped**;
  harness phase10e-linux **74 pass / 0 fail / 5 skip (Windows-only) — QA PASS**
  (run 1: 73/1 — the only fail was the stale `m365-not-configured` expectation
  "mail unknown+stale", since superseded by the backlog counter `0 false`;
  expectation + message fixed, clean re-run). Next: **Phase 11 (JIRA)** — or the
  Windows verification step for real Graph traffic at the 10E/11 boundary.
- **Linux re-verification of Phases 8+9 (2026-12-23):** build 0/0; xUnit **974 passed /
  0 failed / 22 skipped** (all Windows-only, incl. the new `WindowsCaptureRealTests`);
  sidecar pytest 18 passed (ffmpeg-missing fix is Linux-neutral). Harness first run
  `phase89-linux` 70/1/5 — the single FAIL was `widget-rec-toggle`'s disarm click:
  backend log shows click 1 armed (POST) and click 2 was never delivered (no POST);
  an isolated repro (double click, and double click with a spectacle grab between)
  passed two full arm/disarm cycles → **WM-settling flake after consecutive spectacle
  grabs, not a product regression**. Harness hardened: the disarm/stop clicks now retry
  up to 3× (same pattern as the arm probes; a genuinely broken chip still fails).
  Re-run `phase89b`: **70 pass / 0 fail / 5 skip — QA PASS**.
- **2026-12-26 session (voice waves + widget menus + Linux capture):** voice performance
  waves committed (`5dcb7c5` STT Nemotron, `afded2b` gapless TTS, `fab0a0f` frame
  streaming, `2e48063` TTS default de). Wave 11: ▾ actions menu + 📎/+/⚙ popups as
  owner-child Topmost windows (`0aaf8e9`, `66884c4`, polish `51c7d5d`: app-level popup
  styles, attachment name as underlined link, + menu title; `aab4fd8` every menu ✕
  removed — user decision: menus close via toggle/Escape/outside-click). **Linux/X11
  screen capture implemented** (`5424c0d`): root-window `XGetImage` grab (spike's
  "XGetImage broken" claim stale for ROOT grabs — measured real pixels in ~0.01 s);
  per-window/region = root grab + clamped crop (occlusion caveat); RandR primary
  monitor with full-desktop fallback; per-call open→work→close M2 contract;
  process-wide X request-error handler (BadWindow race → 503, never `exit(1)`);
  32bpp alpha=255 stamp (server zero-fills the 4th byte — `Encode`'s premultiplied
  downscale would render transparent-black otherwise; found live, fixed). 📷 +
  `/api/capture/*` work on this box now, and 📷 files at **native** resolution
  (1920×1080 live-verified); Wayland portal still unimplemented;
  idle-capture (default-ON since the Wave 3a CR) activates on X11 — real screenshots
  to `<dataDir>/worklog-captures/`, 5-day retention, kill switch
  `worklog:idleCapture:enabled` (§16 caveat). **Vision config reworked for local
  VisionPsy2 testing** (2026-12-26, user decision): `vision:enabled` renamed →
  `vision:useLocalVisionOnly` (legacy key still works as Bind fallback), and the
  vision pipeline is **native by default** (`vision:maxLongEdge` 0 = never downscale —
  a downscaled screenshot may become unreadable for the model; positive values still
  clamp to [64, 8192]; idle capture's stored-png cap and the bullseye ring keep their
  1024 bounds). User config enables it on this box: `useLocalVisionOnly: true` +
  `models.seedDir` → `spike/` (binary + hash-verified model seed; the verified model
  copy was pre-staged to `~/.local/share/Eva/models/visionpsy2-850m`). Live end-to-end
  proof: 📷 1920×1080 → chat turn → VisionPsy2 extraction, `source: "screenshot"` done
  frame, ~16 s total (copy+spawn+CPU inference). xUnit **1612/0/22**; harness
  `wave11e-linux` **100/0/5 QA PASS** (pre-change; the post-rename full harness was
  skipped to keep port 5080 free for the user's own testing). Open: user real-mouse
  menu check; Windows 📷 path unchanged (WGC); full harness re-run pending.
- **Gemma 4 E4B-it local chat + vision LLM (2026-12-26, user decision)** — replaces
  the external Strata Qwen4 (`openai-compat` :8080; user stopped Strata) with a
  built-in catalog model `gemma4-e4b-it` hosted by Eva's ModelManager (one
  llama-server process per model; dynamic port, per-run key via 0600 file, lazy
  spawn, idle-stop): `unsloth/gemma-4-E4B-it-GGUF` @ `bfc15c3…`,
  `gemma-4-E4B-it-Q4_K_M.gguf` (4.98 GB) + `mmproj-F16.gguf` (0.99 GB), pinned
  URLs/SHA-256/sizes; both hash-verified in `~/.local/share/Eva/models/gemma4-e4b-it/`.
  CUDA llama-server b13558 + bundled cudart installed at
  `~/.local/share/Eva/llama-cuda/llama-server` (wrapper sets `LD_LIBRARY_PATH`;
  repo config points `models.llamaServerPath` there). **New provider
  `llm:provider=local-model`** (`LocalModelLlmProvider`): resolves endpoint + key
  per request via `IModelManager.EnsureServerAsync`, loopback guard, forwards image
  content parts (chat images go to the LLM, `source: null`), sampling from
  `llm:localModel.{temperature,maxTokens,topP,topK}`, and sends
  `chat_template_kwargs.enable_thinking=false` by default (`llm:localModel.enableThinking`)
  — live probe showed Gemma 4 thinks by default into `reasoning_content` with
  empty streamed `content`; `reasoning_content` frames are ignored regardless.
  Manifest gained per-model `ngl`, `cacheTypeK/V`, `flashAttention`,
  `imageMaxTokens`, `jinja`; VisionPsy2 + Nemotron pinned `ngl: 0`, Gemma leaves it
  unset (inherits `models:ngl`; `auto`/`-1` omits `-ngl` → llama.cpp `--fit`).
  Gemma spawn: `--mmproj`, `-c 16384`, `--flash-attn on`, `--cache-type-k/v q8_0`,
  `--jinja`. **Vision decoupled from chat:** `vision:backgroundEnabled` keeps
  VisionPsy2 for background classification (worklog stage 1, idle capture) while
  `useLocalVisionOnly=false` routes chat images to the configured LLM
  (`IVisionProvider.HandlesChatImages`); `useLocalVisionOnly=true` still sends all
  chat images to VisionPsy2. `ModelDownloader` HTTP timeout infinite (default 100 s
  aborted multi-GB downloads; cancellation stays caller-bounded). User config
  `~/.config/Eva/config.json` switched to `llm.provider=local-model`,
  `llm.localModel.modelId=gemma4-e4b-it` (1.0 / 0.95 / 64),
  `vision.{useLocalVisionOnly:false,backgroundEnabled:true}`,
  `models.{ngl:"auto",llamaServerPath:<wrapper>}` (app restart needed to load it).
  **Verified live on the RTX 4070 Ti SUPER** (4.6 GB VRAM, auto `-ngl`): opt-in
  real smoke passes (German text 2.2 s incl. lazy spawn; 3-blue-squares count 108 ms;
  Wikipedia fixture 174 ms); isolated app-level stream answered text + screenshot
  via Gemma with background vision initialised; graceful stop leaves no orphan.
  xUnit **1639 passed / 0 failed / 22 skipped** (build 0/0). Harness
  `gemma-local-model` (Release, isolated ports 5090–5092): **95 pass / 7 fail /
  5 skip** — 6 failures environmental (the user's simultaneously running app on
  :5080 trips `vision-disabled`'s pre-scan with its VisionPsy2 process and its
  widget steals the XTEST clicks for `widget-flyout`, `widget-mic-talk`,
  `widget-actions-dropdown`, `widget-add-popup`, `widget-settings-popup`), 1
  pre-existing harness race `jira-create-issue-e2e` (proposer loop beat the seam
  with MockProvider's `todo.create`, which refine cannot reskill) fixed by
  reject+retry in `qa/run.mjs` and verified against an isolated backend (forced
  409 → reject → retry seam → approve → executor → `EVAFAKE-1`).
  **Screenshot-denial bug fixed (2026-12-26):** after restart the user asked "Was
  siehst du auf dem Screenshot?" and Gemma answered "Ich kann keine Screenshots
  sehen, da ich ein reines Textmodell bin" while quoting terminal text from the image.
  Root cause: `OpenAiCompatProvider.BuildContentParts` sent the text part BEFORE the
  `image_url` part, violating Gemma 4's trained image-before-text multimodal input
  order (its template emits media tokens in content-parts order). Direct b13558 probes
  on a 1920×1080 screenshot: text-first 5/15 refusals, image-first 0/15; isolated-app
  repro reproduced the refusal before the fix and was 8/8 clean after. Fix: build
  image part(s) first, then text (provider-wide, also covers multi-image order/
  last-user-turn attachment); tests updated + new history/image-first regression test.
  xUnit **1640 passed / 0 failed / 22 skipped**; opt-in `GemmaRealSmokeTests` PASS
  (text 2.0 s, 3-blue-squares 112 ms, Wikipedia fixture 261 ms, graceful stop).
  Open: 8 GB laptop materialization/OOM fallback untested (image-max-tokens 280→140→70, ctx
  16384→8192 per AddGemmaE4B.md); Windows CUDA binary path/VRAM policy unverified;
  full harness re-run on a clean desktop pending. The user's running Eva on :5080 was
  started before the fix — restart Eva to load it.
- **Partial Screenshot (2026-12-26, user request): + menu item + region overlay, live-verified on X11.**
  The Phase-8 region select (removed in Wave 4) returns: **Backend** — new
  `POST /api/capture/screenshot-region` (`{x,y,width,height}` physical virtual-desktop
  pixels, sides ≥ 8, native resolution) → `CaptureRegionAsync` → image attachment in the
  Wave-2a `AttachmentStore`; 400/501/503 shapes + foreign-origin 403 tested
  (`ScreenshotRegionApiTests`, 11); legacy `/api/capture/region` + `RamAttachmentStore`
  untouched. **Shell** — `RegionSelector` recovered from `b0685b4` and adapted: per-screen
  transparent Topmost overlays, physical-pixel drag, Esc/right-click/focus-loss cancel
  (300 ms handoff delay), 10 s never-mapped watchdog, `EVA_SHELL_OVERLAY_BACKDROP=synthetic`
  QA seam kept; **hide-until-capture contract**: all Eva windows (incl. latecomers shown
  during selection) stay hidden until the capture POST returns — the X11 root grab cannot
  exclude windows, so hiding replaces the old Windows display-affinity plumbing
  (`ExcludeFromCaptureAsync`/`CaptureExclusion`/WDA members deleted as dead code).
  Widget: `TakePartialScreenshot` command (IsCapturing guard also blocks 📷 mid-overlay,
  too-small selection → honest hint, restore in `finally` on every path), + menu item
  "✂ Partial screenshot", 4 new EN/DE i18n keys (`add.partial*`, `overlay.partial.hint`).
  Review SHIP-WITH-POLISH (no BLOCKER/CRITICAL/MAJOR; M1 enumeration race + M2
  restore-after-POST gate test fixed, N1–N3 fixed). xUnit **1659 passed / 0 failed /
  22 skipped**; QA live probe on this box: real 300×200 crop → 201, listed, downloadable
  (valid PNG IHDR), 400/403 paths green, RAM-only verified, no strays. SPECS §5.2 +
  §16 row added. **Fix (same day, user test):** the overlay's hint pill/dim leaked
  into captures — `Window.Close()` only queues the X11 unmap and the localhost POST +
  root grab beat it → 250 ms unmap settle in `RegionSelector` before the selection is
  handed over (covers latecomer hides too). **User-confirmed 2026-12-26:**
  overlay drag + hint fix work flawlessly on real hardware. **Open:** full
  XTEST harness skipped this round (user active at desktop); stale Windows-only `widget-partial-*` checks in
  `qa/widget_windows.py` target the old chip layout and need rewriting at the next
  Windows verification.
- **Markdown rendering in the Blazor UI (2026-12-26, user decision):** assistant chat
  bubbles, wiki entry body and the request views (request.md + action proposals) now
  render Markdown; user bubbles, the streaming bubble (raw until `done`), all edit
  textareas and the widget flyout stay plain text by decision. **Stack:** Markdig 1.8.0
  with `DisableHtml()` (Markdig 1.x passes raw HTML through by DEFAULT — `UseHtml()` was
  removed; `DisableHtml` escapes it, verified load-bearing) + Ganss HtmlSanitizer
  11.0.103 + AngleSharp 1.11.4 (AngleSharp core no longer ships a sanitizer), strict
  allowlist (no script/style/iframe/img, no on*/style/class/src attrs, href http/https/
  mailto only — the autolink path `<javascript:...>` is the one route Markdig emits a
  LIVE dangerous href from; layer 2 strips it, pinned by tests), inert task-list
  checkboxes. **M1 hardening:** Markdig 1.8 throws `ArgumentException` at nesting depth
  ≥ 64 (reachable via Graph-collected mail bodies in `request.md`) — `ToHtml` catches it
  and falls back to escaped `<pre>` source (InteractiveServer has no ErrorBoundary).
  Shared `.markdown-body` typography (dark theme, `--eva-code-bg` token, designed
  disabled-checkbox control per D16 pattern, `color-scheme: dark`). Review: 68
  adversarial XSS probes, zero bypasses; FIX-THEN-SHIP (M1 + autolink pins fixed);
  ui-review 8/10 SHIP-WITH-POLISH → checkbox/th/quote fixes applied. xUnit **1703
  passed / 0 failed / 22 skipped**; build 0/0. SPECS §16 row added.
  **User-confirmed 2026-12-26:** rendering works well in practice.
  **Open:** table-cell
  alignment styles + blocked-image alt text are deliberate losses; harness fixture never
  exercises the wide-table scroll path (mechanism independently verified).
- **Web access for the chat — INVESTIGATED, not implemented (2026-12-26, user
  decision: follow up on Windows).** User noticed the chat has no internet
  access. Findings: (1) the local Gemma 4 E4B is a pure LM — no tools, nothing
  "blocks" the net; (2) the OpenCode pattern is transferable: the harness
  executes `websearch`/`webfetch` while the model only REQUESTS them — and
  **Gemma 4 E4B-it supports NATIVE tool calling**, probe-verified on this box
  (isolated CPU llama-server, port 5099, Strata's GPU instance untouched:
  `tools` param → valid `tool_calls` + `finish_reason: tool_calls`; feeding the
  tool result back → sourced final answer). (3) OpenCode's search here =
  hosted APIs (Exa/Firecrawl/Parallel/Tavily/TinyFish; this install:
  `websearch.provider="random"`, no keys connected → effectively keyless
  TinyFish). Eva options ranked: Brave Search API (free tier, one key —
  recommended), self-hosted SearXNG, DDG-HTML scraping (fragile/ToS-grey),
  URL-fetch-only (~half a day). Planned shape if pursued: backend `WebTools`
  service (`web_search` + `web_fetch` w/ readability extraction) + bounded
  tool loop in ChatService (~4 rounds, timeout) + opt-in chat toggle (repo
  default OFF, §6.1: queries leave the machine) + tool-activity hint in the
  chat tab; ~1–2 engineer-days incl. review/QA. User will revisit on the
  Windows work machine.
- **Wave 12 (2026-12-27): Requests UI unification** — the mixed Requests UI (horizontal
  split + per-action file tabs + separate TodoPanel) is replaced by ONE shared request
  workspace for every request type including ToDo (`plan01.md`, 11 phases). **Backend**
  (commit `a348b2a`): `GET /api/requests/page` (filter-before-paginate, pageSize ≤ 100);
  action `selected:` (default true) + `removed:` frontmatter, add-action = next FREE slot,
  both 409 post-approval; `proposal.md` immutable + machine-readable action block;
  `accepted-actions.jsonl` (one record per approval with the COMPLETE decision); skill
  field schemas (`## Field schema` fenced YAML, vault schema wins) + `GET /api/skills`;
  refine extends additively (`skill`/typed `fields`/`selected`; fields ⊕ payload → 400);
  cache v11→v12. **Demo seeding:** fresh vaults get 2 demo requests × 8 UI types
  (`[Demo] ` prefix, source kind `seed`, idempotent marker, `requests:seedDemoRequests`
  default ON). **UI:** `RequestTypeWorkspace` (Overview + EXACTLY five detail tabs:
  Metadata · Request · Proposal · Actions · Logs) for ALL types incl. ToDo; TodoPanel
  deleted; `RequestActionCard`/`SkillFieldEditor`/`RequestAttachments`; single-click
  approve (`.request-approve-btn`), two-step reject; overview/detail mutually exclusive;
  i18n 346/346 parity. **Review:** FIX-THEN-SHIP (1 MAJOR + 4 MINOR + 6 NIT all fixed:
  empty-optional drafts skip on the wire + server defense, overview Generation guard,
  `@key` DOM recreation, quote-escape tracking, user-interaction gate, dead code,
  crash-window §16 row). **Harness root-cause fix (the enter-check that failed six full
  runs):** the widget 📎 list is rebuilt from the SERVER's RAM list ("server truth"), so
  it carries leftover ● recordings; the backend rejects untranscribed audio on
  `/api/chat/stream` with an honest 400 (§5.2) — every send 400'd while any recording
  existed (wave12g evidence: typed text visible in the prompt + three 400s). Fix:
  `WidgetViewModel.SendableAttachmentIds` (internal, unit-tested) excludes audio from
  send/refine ids; §16 row. Also fixed: demo-seeder/collector startup race (initial
  sweeps gated on `StartupRebuildSignal`), `ActionCardSync` no longer cancels a pending
  remove-confirmation on an unchanged re-sync (signature-gated reset + 2 tests),
  source-ref ellipsis for `todo:<hex>` ids, **detail re-render root cause** (the detail
  workspace is a child component receiving the SAME tab instance — Blazor reference
  parameter-equality skipped its re-render, so owner-assigned fresh `Tab.Detail` never
  reached the DOM and a removed action stayed on the Actions tab forever; fix:
  `DetailVersion` counter parameter), harness E1/E2 evidence shots + m365
  counter poll + shift-probe case bug, new `requests-workspace-contract` check covering
  acceptance items 8/10/19/22 (with a load-state guard before counting action cards —
  reading the baseline mid-load made the check's own comparisons lie). xUnit
  **1860/0/22**; harness wave12p **105/0/5 QA PASS** (browserErrors clean);
  final round: qa **PASS** (no BLOCKER/CRITICAL/MAJOR; its one MINOR — a
  pre-existing WorklogPanel teardown CTS guard — fixed here), ui-review
  **SHIP 8.5/10** (source-ref ellipsis verified in shots; the "edge artifact"
  NIT investigated = the active-tab underline + card accent border, by design).
- **Mails pipeline on the Windows work machine + test-suite speed (2026-12-31/2027-01-01).**
  **Mails collection:** configurable received-date window (`settings.maxAgeDays`, default 21
  — `d3b169e`); FULL mail bodies fetched and stored as Markdown via ReverseMarkdown
  (2.5 KB vs old ~500 B stubs) + `openaiCompat` thinking/sampling config binding
  (`749793a`); proposer moved OFF Copilot to the local Qwen 4 35B (`openai-compat`
  `http://192.168.50.69:8080/v1`, `enableThinking:false` — user config, backup kept);
  `config-notes.md` documents the comment-free `config.json`. Wipe of 140 stale Mails
  requests + fresh filing: 37 mails from the last 3 weeks, proposer on local Qwen first
  try (~6–10 s each, 0 quarantined). `config.json` stays comment-free by user decision.
  **Counter semantics (user report: "0 while 94 await review"):** tiles now count PENDING
  requests — top-level `*.ptr` sum across `01-Requests`+`02-AiActionProposals`+
  `03-ApprovedActions`, quarantine excluded (`c592fdc`, review SHIP-WITH-POLISH).
  **Test-suite speed (the session's dominant cost hunt):** root cause = ~180 ms Defender
  spawn floor × 3 git spawns per committed write. Fixes: worklog fixture write batching
  (`adcf6d2`, wall −23%); **LibGit2Sharp in-process vault client** (`ae3dc62` — 829→129
  ms/write, 6.4×, 7 interop tests pin CLI↔libgit2 both directions, caught a
  trailing-separator production bug; GPL-2.0-with-linking-exception verified by review,
  §16 row); suite temp root redirected into gitignored `artifacts/test-tmp` via
  `tests/run-suite.ps1` (TEMP/TMP env — zero test-code changes; `64b61b3`) + user-added
  Defender exclusion on `artifacts/` (production vault `Eva-Data` deliberately NOT
  excluded). Cumulative wall **13:28 → 10:22 → 6:16 → 4:43 (~3×)**; RAM disk rejected
  (Defender scans at the file-system layer regardless). Defender's remaining CPU is
  process-launch + read scanning outside `artifacts/` — irreducible.
  **Execution-time body fallback (`0d00281`, user request):** empty body-like action
  fields (schema type `textarea`/`markdown` — a SCHEMA marker, never name-driven) resolve
  the sibling `request.md`'s `## Body` at execution time (the executor's handler bridge —
  shared by the 03-scanner and direct execution); filled values never overwritten,
  persisted `action-NN.md` never rewritten, every injection audited as
  `action.body_resolved` in the same transition commit. Injected values always survive
  handler validation (schema `maxLength`, per-handler caps incl. a remote-aware JIRA
  32,000 cap — review M1; duplicate-key payloads skipped — review m1). Two-part review:
  part 2 SHIP, part 1 FIX-THEN-SHIP (both fixed). xUnit **2131/0/26 @ 4:35**. UI prefill
  round (authoring-time suggestion, same source/caps, `action.body_resolved` provenance)
  delegated to ui-engineer and committed (`eb02d2a`: QA PASS 2162/0/26, harness prefill +
  markdown/DE evidence checks PASS, ui-review SHIP-WITH-POLISH 8/10 with all findings
  resolved — the two evidence gaps closed by dedicated shots). Harness tooling round
  committed (`92f934b`: Wave-10/11 geometry, honest evidence needles, retry-hardened
  overlay flow, scoped log searches — 112/0/9 over the full 121-check set).
  **Phantom-recording loop MAJOR (QA-found, harness runs 1–2) fixed:** the widget
  adopted a stale recording snapshot, the 1.5 s poll's auto-stop hit the deterministic
  409 "no recording is in progress", and `StopRecordingAsync`'s catch UNCONDITIONALLY
  re-armed → infinite stop-POST storm (~160 GET+stop pairs in 4 min), red 0:00 phantom
  chip, 🎤+● blocked by the conflict guard for the session. Fix: `catch (ApiException)
  when 409` stays idle + localized `record.ended` hint (the backend body is
  English-only); the ambiguous-failure re-arm (review MAJOR-1 contract) is
  byte-identical; adoption needs no confirmation — GET /api/state and
  GET /api/recordings/state read ONE `RecordingService.IsRecording`. +3 headless tests
  (loop death, ambiguous re-arm, user-click stop 409 — review MINOR 1); suite
  **2164/0/26**; harness **113/0/9** over 122 checks incl. the new
  `phantom-recording-probe` (stop-POST delta ≤2 = external stop + ONE recovery attempt,
  zero growth over the next 6 s; pre-fix signature delta ≈4–5 + growth ≥3); code review
  SHIP. Queued: the collector due-gate flaw (an unavailable scan consumes the full poll
  slot — a token pasted 1 s after a scan waits 60 min).
- **Wave 13 done (2027-01-02): widget window controls + placement fix (user
  requests, Windows work machine).** Six changes: (1) **startup placement** —
  `WidgetPlacement` converts DIP→physical via `screen.Scaling` before the
  bottom-right/work-area math (the DIP/px mix parked the 400×156-DIP window at
  R=4124 on a 3840-px work area at 175 %; after: R=3812, fully inside). (2) **✕**
  — rightmost, glyph centered, red hover wash removed; ✕ now MINIMIZES to the
  taskbar (Teams-style); the old hide-to-tray ✕ — and with it
  `IWindowActions.HideToTray` + `TrayController.HideToTray` — removed as dead code
  (tray menu is Show/Open Maximized/Quit; only Quit ends the process). (3) **🗖
  maximized view, sticky** — Chromium app-mode launch (Edge via App Paths, then
  Chrome) PLUS launcher-side window tracking: the window it opened (hwnd + owning
  pid, HWND-recycling guard) is remembered and re-activated on later clicks
  instead of spawning duplicates (Chromium's own reuse proved unreliable on this
  Edge — measured 5→6→7 windows per click). The tracking pass POLLS (500 ms
  cadence, 10 s bound, cancelled by a newer launch) because measured app-mode
  handoff latencies are 1.0–2.1 s — a fixed-delay diff would sit inside the band.
  ▾ "new chat" keeps plain `Open` deliberately (re-activation cannot navigate to
  the just-started conversation). (4) **🗕/🗗 compact mode** — icon-row-only
  strip (AUTO row height + 14; NOT `MainGrid`'s — row 1 is a STAR row that keeps
  the remainder with its child hidden, measured 142.28 DIP), parked bottom-right,
  still draggable, resize gated; 🗗 restores the pre-compact size clamped fully
  into the work area; layout applies via `Dispatcher.UIThread.Post` with a
  stale-state guard (`_compactApplied`, review N2) + bounded retry (the rows'
  visibility bindings activate only at Show). (5) **✥ move handle**
  (press-and-drag, `BeginMoveDrag`). (6) **Top-left resize corner without an
  icon** (transparent 8×8 grip) — `BeginResizeDrag(NorthWest)` is a NO-OP on this
  frameless Windows window, so the corner runs an explicit capture-based loop
  (screen-space delta reconstruction — window-relative deltas feed back, measured
  +208 DIP on a 45 DIP drag; scale captured at press; min-size clamp; SE corner
  pinned; `PointerCaptureLost` ends the drag). i18n: `tooltip.minimize/move/
  compact/expand` EN+DE, `tooltip.hide` retired, the Wave-4 retired-key assertion
  for `tooltip.minimize` lifted. **Review:** three rounds — code-review
  FIX-THEN-SHIP (1 MAJOR: compact's `CanResize=false` was never restored → resize
  permanently dead after the first compact cycle; 7 MINOR) → verification
  SHIP-WITH-POLISH (N1/N3 comment sweep, N2 `_compactApplied`, N5 newlines, m6
  glyph) → measurement-driven tracker hardening (single 1.5 s diff → 500 ms
  polling pass, re-review SHIP). **Live-verified on the work machine:** placement
  fully inside; compact 34 DIP; NW resize exact 1:1; ✕ minimize iconic + restore;
  🗖 sticky end-to-end (window t+0.9 s; second click re-activated the SAME window,
  foreground match, zero duplicates). Environment finding: the launched msedge
  bootstrap inherits the shell's kill-on-close job object — killing the widget
  within ~1–2 s of a 🗖 click aborts the handoff (Edge's late recovery may surface
  the window minutes later; the probes' "45–120 s handoffs" were this artifact,
  not the product). **QA rounds:** round 1 product PASS but harness 112/4/7 — ALL
  four failures driver-side in the rewritten `widget_windows.py` (D1 ctypes ≥3.13
  union rejection + posted clicks cannot drive the modal move loop; D2 a stray
  hover tooltip matched the old size-only popup filter; D3 flaky posted ✕ click)
  — all fixed in the driver (explicit `INPUT._Union`, owner-anchored +
  non-toolwindow popup filter, `minimize_via_close` posted-first/real-click
  fallback). Round 2 (`wave13b`) product PASS **115/1/7**: D2/D3 verified green
  end-to-end; the one residual (`widget-move-handle`) root-caused by an
  independent repro to a SINGLE absolute SendInput jump not driving the
  `BeginMoveDrag` modal loop (V1 delta=0 vs stepped V2 delta=180) → the drag now
  emits 6 discrete cursor steps. **Glyph polish (ui-review SHOULD-FIX, applied):**
  🗕/🗖/🗗 are now vector `Path` pictograms (dash / square outline / two
  overlapping squares — the user's chosen semantics) in `WidgetView.axaml`,
  optically centered on the ◎ ✥ ✕ ink line (row spread 9→1.5 px), fringe-free,
  cell geometry + compact-row math invariant, same-cell flip preserved, build
  0/0; targeted widget-driver gate **PASS** (all widget checks green incl. the
  stepped move-handle fix, delta=150 size kept; glyphs "meets the bar").
  Deferred: D5 tokenmode-popup black body (pre-existing NIT, test-only surface),
  D7 four owner-child popup checks remain X11-only on the Windows driver (known
  coverage gap; the + menu path is covered by widget-partial-overlay). **Tests:**
  xUnit **2172/0/26**; full harness wave13b 115/1/7 (the one FAIL = driver defect,
  fixed right after) + targeted widget gate PASS. SPECS §5.1 + §16 row updated.
  Next: —
- **Wave 14 (2027-01-02): cosmetic UI batch (user requests) — widget geometry,
  four-corner resize, flyout ✕, Blazor rejoin dialog.** (1) **Widget prompt
  height:** the prompt text area matches the flanking button-cluster height;
  default AND minimum size 400×156 → **400×118 DIP** (700×206 px @175 %), the
  widget shrinks accordingly. (2) **Rejoin popup:** the light-gray-on-light-gray
  “Rejoin failed…” became a custom dark `#components-reconnect-modal` (Blazor's
  documented App.razor extension point) + eva.css dark palette + 7 `reconnect.*`
  i18n keys EN+DE; text contrast 13.09:1; `rejected` auto-reloads (framework-
  mirroring); Strings.Load runs BEFORE the static flag. The white-dialog sighting
  was proven **stale evidence** — fresh dark stopped-state capture + DOM proof
  (no shadow root). (3) **Four-corner resize:** the SE grip-dot icon removed; the
  Wave-13 NW manual capture-based loop generalized to all four corners (per-corner
  bounds math, min-clamp, work-area clamp, compact gating — corner drag falls
  through to move in compact); 16/16 corner checks green. (4) **Flyout ✕ (user
  finding, 8th report):** first fix = Horizontal/VerticalContentAlignment Center
  (residual −1.1/+0.9 DIP traced to asymmetric glyph ink inside the em box), then
  the text glyph replaced by a vector `Path` + stroke styling (matching
  🗕/🗖/🗗); measured ink offset **(−0.29, +0.29) DIP** — centered on both axes.
  (5) Separator above the hint strip removed. (6) 📎 LineHeight 15→20 (fully
  visible, no button enlargement, badge overlay intact); send-button ▷ de-accented
  to the neutral capture-btn family + centered. NIT fixes: App.razor flag order,
  retry-hover wash ≥4.5:1, corner grips z-ordered under the popup overlay (dim
  closes on corner press), `WidgetMinHeightDip = 118` single-source const.
  **Reviews:** code-review SHIP (0 blockers, 6 NITs — 5 product NITs fixed in the
  follow-up round, 1 comment-only fixed by lead); ui-review SHIP-WITH-POLISH 8/10
  (evidence gaps closed in the follow-up round). **Harness:** qa/run.mjs
  approve-confirm setup retry 3→7 + backoff + 409 reason (residual flake <1 %);
  qa/widget_windows.py geometry constants 400×118. **Gate (user decision — rule
  10, reduced for cosmetic-only waves):** focused suite (WebStringsParityTests +
  RequestsWebContractTests) **16/16 PASS**; targeted widget gate 21 pass / 1 probe
  artifact (the ✕ cell sat off-screen after the ✥ move probe — driver
  `park_onscreen()` fix) / 2 retire-skips; Blazor tab-walk `browserErrors: []`;
  flyout ✕ ink offset re-verified (−0.29, +0.29) DIP. **ONE MAJOR (QA): the
  popup-dim dismiss was dead** — live visual-tree dump: the dim Button's arrange
  rect is 0×0 inside the visibility-flipped overlay Grid, and the overlay cards
  (sized for the old 280-DIP widget) overflow the 118-DIP window (Prompts ~202-DIP
  content in a ~69-DIP slot). **Fix round:** the in-widget overlay + dim are
  RETIRED; the Prompts / cache / worklog-confirm cards became owner-child Topmost
  popup windows (Wave-11 pattern; outside-click / Escape / toggle close; cache pick
  stays open by design); two probe-caught bugs fixed en route (DIP-as-px
  re-positioning in both popup controllers; a `HasNoCacheRows` notification race).
  Driver hardening: `park_onscreen()` + focus-gated flyout type→send retry ladder.
  Clean targeted widget gate after the fix: **21 pass / 0 fail / 2 retire-skips**;
  focused `WidgetViewModelTests` 52/52. SPECS §5.1 + §16 rows; AGENTS rule 10.
- Known Phase-1/2/3/4 limitations (deliberate): tray inert under KDE (Avalonia bug; D-Bus
  registration verified, Windows path intact for Phase 7/8); X11 software rendering
  forced (NVIDIA GLX segfault); emoji icon set until the icon decision (still pending);
  widget buttons Partial/Screen inert (Phase 8; Talk + Rec active since Phases 3/4,
  Audio→TODO active since Phase 5); tray-menu exit-time crash (Avalonia
  `DefaultMenuInteractionHandler is not attached to the menu` on
  `MenuFlyoutPresenter.OnDetachedFromVisualTree` at shutdown — `tray-quit` itself
  passes; cosmetic/exit-time only, QA-reported 2027-01-01); Blazor Wiki tab live since Phase 6 (TODO since
  Phase 5, Work Log since Phase 4); image
  attachments metadata-only in vault + thread (SPECS §16); German TTS (`omar`)
  synthesizes but is not own-ears tested (§15 risk 5, Piper fallback ready as engine-seam
  drop-in); STT language for Talk is config-default (EN) — `de` selectable via transcribe
  upload only; Blazor Talk UI + flyout 🔊 deferred; cross-surface Send-state styling nits
  deferred (ui-review item 6); idle-suggested breaks not implemented (toggle
  authoritative, §5.4 — suggestion-only breaks stay on the Phase-5+ list); stage-1 auto
  capture off on X11 (`Worklog:Stage1Capture` seam; Wayland portal detection only);
  voice-contract error-shape unification deferred (pre-existing); locked desktop blocks
  the XTEST widget checks (harness skips/fails them with an actionable detail —
  verified live on an unlocked session).
- Phase-5 limitations (deliberate): chat confirmation is API-complete and tested but
  has NO production UI producer of conversation-bound actions yet — a typed
  "ok, please do this" always lands in the clarification branch until a chat→action
  flow binds proposals (code-review m7); proposal LLM leg bounded to 15 s then
  deterministic fallback (quick-add latency is bounded, not backgrounded);
  action single-flight is in-process only (single-process app); reminder dueAt is
  attach-time immutable (09:00 UTC convention, no edit UI yet); vault
  "must-not-exist" write mode for GUID-suffixed creates deferred (TOCTOU window is
  vanishingly small, code-review m4); extraction watermark is cache-only — a cache
  rebuild re-processes transcripts (dedupe keeps the proposal set stable, m10);
  native date input follows the browser locale (`mm/dd/yyyy` under DE — ui-review
  item 5); suggestion band eats ~330px on short viewports (collapse toggle exists,
  item 6); system-audio loopback for Audio→TODO is seam-only (Phase 8, NAudio/WASAPI
  + PipeWire monitor); Audio→TODO capture yields to Talk (409 on collision) — no
  mixer in v1.
- Phase-6 limitations (deliberate): embeddings default OFF — the production default
  is a Phase-7 decision; Nemotron is CPU-only on this box (`-ngl 0`, §8); the first
  hybrid search after startup can sit on the 15 s embed bound during a cold Nemotron
  spawn before degrading honestly to FTS (a startup warm-up ping would remove the
  wait — deferred); wiki bodies render as whitespace-preserving blocks (no Markdown
  library — deliberate, consistent with chat bubbles); the ~900px crush check was
  not re-run this round (harness shots are 1280×800; the list+detail structure
  mirrors Work Log, which survived that width); ui-review polish items deferred:
  context chip uses fill-only state (same label in both states), timestamp column
  floats between rows (matches the established TODO pattern), delete button has no
  destructive tint (two-step confirm protects the action, not the affordance);
  chat confirmation (Phase 5) still has no production UI producer of
  conversation-bound actions.
- `tests/smoke.spec.ts` + `playwright.config.ts` are a placeholder seed for the QA
  harness (it grows in Phases 1–3; see the `qa` agent's contract). The substantive
  E2E verification is `bash qa/run.sh <label>` → `qa/out/<label>/report.json`.