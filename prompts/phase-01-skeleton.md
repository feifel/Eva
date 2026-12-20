# Phase 1 — Skeleton: backend host + minimal Avalonia shell

**Platform:** Linux
**Spec refs:** SPECS.md §3 (architecture), §6.9 (config/secrets), §12 (repo layout), §13 (testing), §14 phase 1, §17 step 4

## Mission

Stand up the three-project skeleton per §12 and §17:

1. `Eva.Backend` — Generic Host + Kestrel on 127.0.0.1, DI, config (`appsettings.json`
   defaults + user config), Serilog rolling file logs, SQLite schema (§6.7) with
   repositories, MockProvider wired in.
2. `Eva.Web` — Blazor app served by the backend (minimal for now: host + routing).
3. `Eva.Shell` — Avalonia 11: tray icon + widget chrome rendering **mock data** from the
   backend API; buttons present but inert; ⛶ Maximized opens the browser UI.
4. Settings persistence.

## Definition of Done (SPECS.md §14)

- App starts, tray icon, widget renders, settings persist

## How to work

- Delegate: `backend-engineer` (host/DI/config/SQLite/MockProvider), then `ui-engineer`
  (widget chrome + tray) — one at a time.
- Start the QA harness now (`qa/`): a script that starts the app with MockProvider,
  screenshots widget + Blazor shell, and writes `qa/out/<label>/report.json` — the `qa`
  agent's contract depends on it.
- `dotnet test` from day one (xUnit, in-memory SQLite).

## Verification before phase end

- `qa` reports PASS; `code-reviewer` finds no BLOCKER/MAJOR; `ui-reviewer` gives the
  initial widget a baseline score.

## Report

What changed, QA verdict + test table, DoD status, known gaps (which buttons are inert).
Commit: `Phase 1: skeleton`.