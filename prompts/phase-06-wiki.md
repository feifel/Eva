# Phase 6 — Wiki maintenance

**Platform:** Linux (last Linux phase — Phase 7 switches to the Windows machine)
**Spec refs:** SPECS.md §5.5 tab 4 (Wiki), §6.8 (Wiki service), §14 phase 6, §15 risk 7 (sqlite-vec)

## Mission

1. **Wiki repo integration:** Markdown + YAML frontmatter entries (title, tags, created,
   source chat/todo/screenshot) in a configured Git repo; saving = commit (LibGit2Sharp
   or git CLI).
2. **Template 3** "Create a knowledge entry for LLM wiki": LLM drafts the entry → preview
   → save to the Wiki Inbox. The user can approve, edit & approve, or discard it.
3. **Search:** FTS5 + embedding similarity — sqlite-vec if the extension loads in
   Microsoft.Data.Sqlite, otherwise BLOB + manual cosine similarity (§15 risk 7; verify
   extension loading early in the phase).
4. **Wiki tab:** Inbox + accepted entry list, search, and toggling accepted entries as
   **chat context** (grounding via `additionalContext` / system context — §5.5).

## Definition of Done (SPECS.md §14)

- AI-generated proposal enters the Inbox; edit/approve commits it; discard removes it;
  accepted entries are searchable and usable as context

## How to work

- `backend-engineer` (wiki service, git commits, embeddings), then `ui-engineer`
  (Wiki tab) — one at a time.

## Verification before phase end

- `qa`: template 3 → preview → Inbox draft → edit/approve → commit appears in the repo;
  discard removes a draft; pending drafts are not searchable/context; search finds
  accepted entries; context toggle affects chat grounding. `code-reviewer`: git error
  handling (conflicts, dirty repo), embedding fallback path.

## Report

What changed, QA verdict + test table, DoD status, embedding strategy chosen (sqlite-vec
vs BLOB) and why.
Commit: `Phase 6: wiki maintenance`.