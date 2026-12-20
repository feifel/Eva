# Phase 2 — Chat interface: Blazor Chat tab + widget prompt + SSE streaming

**Platform:** Linux
**Spec refs:** SPECS.md §5.1–§5.3 (widget, attachments, templates), §5.5 tab 3 (Chat), §6.3 (LLM providers), §14 phase 2

## Mission

1. Blazor Chat tab: conversation list, history persisted in the Git vault with the
   SQLite index providing full-text search (`messages_fts`), streaming responses via
   SSE, template picker identical to the widget.
2. Widget: one-line prompt + send; attachment buttons **Text + Clipboard** (Screen comes
   in Phase 8); editable template dropdown with the 8 defaults (§5.3) incl. placeholder
   rendering (`{text}`, `{screenshot}`, `{prompt}`, `{worklog}`, `{wiki_context}`).
3. `OpenAiCompatProvider` (§6.3) pointed at any OpenAI-compatible endpoint (llama-server,
   Azure OpenAI, OpenRouter); provider selection via config. On the Linux dev machine the
   GPU is occupied by the user-managed Strata server (SPECS.md §8 Linux-dev note) — dev
   and E2E runs use MockProvider (§13); no second local model server on this box.
4. Widget responses stream into the Chat tab (or a flyout when the maximized view is
   closed); conversations start from the widget input.

## Definition of Done (SPECS.md §14)

- End-to-end: prompt with text attachment → streamed answer persisted in the Git vault,
  indexed in SQLite and searchable in the browser UI

## How to work

- `backend-engineer` (providers, SSE, persistence, FTS5), then `ui-engineer` (Chat tab,
  widget prompt/templates) — one at a time.
- MockProvider stays the default for tests/dev (§13).

## Verification before phase end

- `qa` E2E: prompt → stream → persist → search; `code-reviewer` (async/SSE cleanup,
  FTS5 sync tables); `ui-reviewer` on Chat tab + widget.

## Report

What changed, QA verdict + test table, DoD status, known gaps.
Commit: `Phase 2: chat interface`.