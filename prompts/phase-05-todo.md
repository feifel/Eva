# Phase 5 — ToDo list maintenance

**Platform:** Linux
**Spec refs:** SPECS.md §5.5 tab 1 (TODO), §5.4 (Audio→TODO), §6.5 (voice TODO extraction), §6.8 (action handlers), §14 phase 5

## Mission

1. **TODO tab:** todos with title, status, due date, source (`manual | voice | worklog |
   screenshot | template`) and attachment; quick-add field; filters (open/done, source,
   project).
2. **AI action proposals:** every todo shows at least one suggested next action; the user
   confirms with "Do it" or by saying/typing **"ok, please do this"** in chat; the
   proposal is bound to the conversation; outcomes are logged back onto the todo
   (`todo_actions`).
3. **Action-handler registry** (§6.8) with the platform-independent handlers:
   `todo.create`, `todo.schedule_reminder`, `wiki.create_entry`, `text.copy`, `url.open`.
   The `wiki.create_entry` handler creates a pending Wiki Inbox proposal, not an
   accepted Wiki entry.
4. **Audio→TODO toggle** (§5.4): rolling VAD-bounded mic chunks → STT → transcripts
   stored (searchable) → LLM pass over recent transcripts proposes todo entries (source
   `voice`), shown for one-click accept/edit/reject. Visible recording indicator in
   widget + tray while active.

## Definition of Done (SPECS.md §14)

- Voice TODO appears with suggestion; todo suggestion executes end-to-end

## How to work

- `backend-engineer` (todos, action registry, extraction pass), then `voice-engineer`
  (transcript flow), then `ui-engineer` (TODO tab + indicators) — one at a time.

## Verification before phase end

- `qa`: create todo → proposal → "ok, please do this" → outcome logged; voice TODO
  roundtrip with accept/reject. `code-reviewer`: handler registry, scheduler passes,
  recording-indicator privacy rules (§9: off by default, visible indicator).

## Report

What changed, QA verdict + test table, DoD status, known gaps.
Commit: `Phase 5: todo maintenance`.