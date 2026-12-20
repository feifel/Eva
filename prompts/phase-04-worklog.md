# Phase 4 — Worklog generation

**Platform:** Linux (the full automatic 60 s tick is verified on Windows in Phase 8)
**Spec refs:** SPECS.md §5.4 (recording toggles), §6.1 (pipeline), §6.2 (capture degradation), §14 phase 4

## Mission

1. **Stage 0/1 pipeline** (§6.1): tick every 60 s while screen recording is ON and the
   user is not idle; rule engine (config-based patterns, e.g. regex per project) first —
   unambiguous → write entry, done; else stage 1 VLM classification with the §6.1 JSON
   schema + confidence (via the Phase-3 ModelManager — CPU-only on this dev machine,
   SPECS.md §8); dedupe (same window context → no new entry, extend current span).
2. **Segments/breaks:** recording OFF closes the current task span and starts a break;
   ON starts a new work segment. Idle detection may suggest a break, the toggle is
   authoritative.
3. **Work Log tab** (§5.5 tab 2): timeline of segments/breaks, per-entry detail (date,
   project, task, activity, source stage, confidence, window title/process), review/edit,
   day/week grouping, filters, Markdown/CSV export.
4. **Linux degradation per §6.2:** detect session type (`XDG_SESSION_TYPE`) at startup
   and record degraded state visibly. If the Wayland capture path has no portal support,
   stage 0 is unavailable and automatic stage 1 capture is skipped; manually attached
   screenshots still use the separate screenshot→VLM path from Phase 3.

## Definition of Done (SPECS.md §14)

- Pipeline produces entries with confidence values; segments and breaks recorded;
  review/edit works

## How to work

- `backend-engineer` (pipeline, rule engine, segments, dedupe), then `ui-engineer`
  (Work Log tab), then `platform-engineer` (capture degradation + session detection) —
  one at a time.

## Verification before phase end

- xUnit: rule engine, segment/break logic, dedupe (§13).
- `qa`: toggle recording → entries appear → edit works → export produces files;
  `code-reviewer`: 60 s loop allocations, SQLite concurrency.

## Report

What changed, QA verdict + test table, DoD status, how Linux degradation behaved.
Commit: `Phase 4: worklog generation`.