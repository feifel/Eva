# Change Requests
- Drop the Support of Teamplates (I want to do it in a different way)
- change the audio and screenshot recording (see recording below):
  - The recording button, recods audio only. Once it is stopped it is added to the attachment list
  - There is a separate screenshot button that takes a full screen shot and add it to the attachment list
  - The user can then choose an action, e.g. add to the Todo list
- add a bullseye button: that is recording the audio into a ringbuffer of 10 Minute and takes Screenshots every 10 seconds also in a ring buffer. 
- Fix bug in Chat, that when sent a promt it remains in the text field
- Add GUP support for STT it is currently very slow
- Add Streaming support for TTS, i.e. split the text in sentences and then convert each sentence after the other and playback while convertions of subsequent sentences are still converted.
- Worklog changes
  - Log every interaction with the app in the WorkLog, is used for time tracking
  - Log users inactivity in the work log
  - If user is active but not interacting with the app for 10 minutes, take a screenshot and create a worklog entry from there.
    Screenshots are stored for 5 days and then deleted
  - Each worklog entry can have an optional Jira ticket number, that is used to lot work in Jira Tempo
- Add Tasks Task Type WorkLog submission, after each day add a Task request for Worklog Cleanup and submission: 
```
├── Tasks/                             # One folder per request type
│   ├── WorkLogSubmission/
│   │   ├── config.json                # Adapter selection + settings (§5.1.2)
│   │   ├── Workflow/
│   │   │   ├── 01-Requests/           # Pointer files: yyyy-MM-dd-#####
│   │   │   ├── 02-AiActionProposals/  # Pointer files: yyyy-MM-dd-#####
│   │   │   └── 03-ApprovedActions/    # Pointer files: yyyy-MM-dd-#####-action-NN.ptr
│   │   │   (completed requests: pointer deleted, data folder kept)
│   │   └── Data/
│   │       └── yyyy/
│   │           └── MM/
│   │               └── dd/
│   │                   └── 0000/      # We will only have one request p
│   │                       ├── metadata.json
│   │                       ├── request.md    # contains the recorded worklog
│   │                       ├── proposal.md   # contains the cleaned up version by AI
│   │                       ├── action-01.md  # Instruct how to send the worklog to JIRA Tempo
│   │                       ├── action-02.md  # Instruct how to send the worklog to EasyStep or put it to a report in the LLM Wiki
│   │                       └── log.jsonl
```
- Gui Redesign of the Widget:
 ┌──────────────────────────────────────────┐
 │  ✉   💬  ◆  ⎇  📕  ▦           ◎ x □ │
 │  ● 📷 ┌───────────────────────────┐ ▷ v │
 │  📎 + │ Text Area for Prompt      │   ⚙ │
 │       └───────────────────────────┘      │
 └──────────────────────────────────────────┘
  - In the first row we have Icons that are representing the Request Types
    If there is a request of that type a green dot is overlayed
  - In the top Rigt corner we have a x Icon to minimize the App and the square icon to open the Maximized view in a browser
  - 📷 to take a screenshot
  - ●  Recording button: start audio recording
  - ◎  Bullseye button: Toggels record audio in a 10 minute RingBuffer and takes screenshots every 10s
  - 📎 to show the attachements a number overlay indicates how many of them we have, when clicking a popup with the list is showing.
  - + is used to add attachments or Prompt Templates
      - Text from Cipboard
      - Screenshots from chache (ringbuffer)
      - Audio from cache (ringbuffer)
      - Prompts:
        - Translate from German to English
        - Translate from English to German
        - Please explain 
        - Provide more detail to
        - Please help me to fix the attached error
        - Please summarize
  - ▷ to send the Prompt to a quick chat, the response is shown in a flyout
  - v shows a dropdown with more actions
    - Sends the prompt to a new chat
    - Add to todo List
    - Add to Work log
    - Refine the promt text with AI
    - Read aloud DE
    - Read aloud EN
    - Shows a popup to Pick Audio and Screenshots from cache
  - ⚙ Configurations, LLM with Key
  - The Widget should be resizable and the Text Area shold grow with it.

- Redesign of the Blazor screens:
  - remove the Title
  - I don't want a dedicated Todo List tab, it should displayed alongaside other Requsts in the Reqeust tab
  - Tabs should be in this order:
    - Requests
    - Chats
    - Wiki
    - WorkLog
  - The Request Tab should have separate tabs  (NN=Number of items in the Requests folder):
    - ToDo NN 
    - E-Mails NN
    - Teams NN
    - Jira NN
      - Tab with JQL for Open Veracode tickets
      - Tab with JQL for Unassigned MP tickets
      - Tab with JQL for Sprint Tickets without Epic
      - Tab with JQL for unresolved Blocker Tickets
    - GitLab NN 
      - Tab with Old unmerged Merge Requests
      - Tab with Old unmerged Branches
    - ToBeDocumented NN
    - WorkLogSubmissions NN
  - In each tab I want to have a horizontal split view
    - Top: filterable list of Requests (All, open, done)
    - Bottom: The detail of the selected Request with tabs for each file
    - Metadata.json (readonly)
    - Request.md (readonly)
    - Proposal.md (readonly)
    - Action-NN.md (editable with buttons to approve)
    - log.jsonl (readonly)
---

## Wave 9 — Widget compaction & UX feedback (user feedback 2026-12-25)

User inspected the Wave-4 widget (isolated run) and reported four items. **Plan only —
implementation lands as Wave 9, after Wave 7 and BEFORE the Wave-8 final QA, so the final
QA covers it.** SPECS.md spec pass (§5.1 metrics + §14.1 wave-9 row + §16 rows) happens at
Wave-9 kickoff, once Wave 5a is committed (avoids mixing uncommitted edits in the tree).

1. **Missing top-row icons (bug).** Root cause: `GET /api/requests/counts`
   (`RequestBacklogCounterService.CountAllBacklog`) returns only the collector-seeder
   defaults (Mails/Teams) + task types that physically exist as `requests/<Type>/` folders.
   A fresh vault therefore renders a nearly empty icon row. §5.1 requires ONE icon per
   request task type ALWAYS (green dot only when backlog > 0). Fix: union with
   `RequestTypes.Known` (covers Mails/Teams/ToDo/Voice/WikiDraft/TodoFollowUp + Wave-6
   types as they register); glyph map must cover every known type.
2. **Capture-column layout deviates from the binding §5.1 sketch (bug).** §5.1's ASCII
   sketch (binding) shows the capture column as a **2×2 grid** (● 📷 / 📎 +) and the right
   controls as ▷ ▾ / ⚙ — the Wave-4 implementation renders 1×4 and 1×3 vertical stacks.
   Fix: 2×2 grids both sides (also compacts: 4 rows → 2).
3. **Compact everywhere (new requirement).** Less spacing across the widget — margins,
   column spacing, button size, popup padding, hint strip — and a smaller default window
   so the always-on-top widget covers less screen. Concrete metrics decided at Wave-9
   kickoff, judged by ui-review against a "compact" quality bar.
4. **Popup dropdowns must show ALL entries without a scrollbar (new requirement).** The
   ▾ actions card currently caps at MaxHeight=165 + ScrollViewer (Wave-4 min-size
   MUST-FIX). Fix: compact item rows (~24 px) + natural card height so all 8 actions fit
   at default AND minimum window size; keep a scroll fallback ONLY for unbounded lists
   (📎 attachments, cache picker). Verify at 380×240.
5. **Icons not optically centered in their buttons (user feedback, cosmetic).** Button
   padding is already 0; suspected cause: mixed font metrics — emoji glyphs (📷 📎 ✉ 💬
   🎙, color-emoji font em-box) vs text glyphs (● ▾ ⚙ + ◆ ?) sit at slightly different
   optical centers inside the same fixed-size button, and the green-dot overlay adds
   top-right asymmetry on row-0 icons. Fix: normalize glyph centering (consistent
   vertical alignment / per-glyph nudges / uniform glyph set), verified with zoomed
   screenshots of every button at default size.

Out of scope for Wave 9: Blazor (that's 5b), task-type registrations (6), adapters (7).

## Wave 10 — Post-program widget UX round 2 (user feedback 2026-12-25)

User feedback after the change-request program closed (commits `26ee250`…`03cda81`).
Six widget items; SPECS.md spec pass at kickoff (§5.1 Wave-10 bullets + sketch 🎤,
§5.2 Speech-to-text row, §14.1 wave-10 row, §16 rows). Wave 10 executes after the
closed program with its own review + QA gate.

1. **Resize on every edge.** The frameless widget resizes only via the bottom-right
   grip. Edges AND corners must be resize handles (~6 px hit zones inside the existing
   margins so no control is covered); the grip stays as the visible affordance.
2. **Default height hugs its content.** "The default height must be only the size the
   Icons need" — clarified with the user (2026-12-25): the WINDOW's default height
   shrinks to exactly what the laid-out content needs (icon row + capture grids +
   prompt + hint + margins, no dead space; the Wave-9 280 px default drops to the
   content height); the minimum height adjusts to the content minimum. Width keeps the
   Wave-9 metrics (400 default / 380 min).
3. **▾ action "Speech to text".** Converts the attached audio file(s) into text via
   STT and appends the transcript to the prompt text area (editable before send).
   RAM-only — transcription never persists the audio (§6.1; the AttachmentResolution
   "audio is not auto-transcribed" contract keeps its on-demand path via a new
   attachment-transcription seam). Honest hint when no audio attachment is present.
   The dropdown now carries 9 actions and must STILL fit without a scrollbar at
   default AND minimum window size.
4. **🎤 mic button left of ⚙.** Records from the microphone, on stop converts via STT
   and appends the transcript to the prompt text area (editable before send — the old
   Talk flow as a button). Right controls become ▷ ▾ / 🎤 ⚙ (2×2). Collision-guarded
   with the ● capture recording (shared mic — honest busy state, Phase-5 pattern).
5. **Opens bottom-right.** When the widget opens it is placed at the bottom-right
   corner of the primary screen's work area (small margin; every startup — no position
   persistence, the user's literal request; recorded as a decision in §16).
6. **Drag anywhere.** Currently dragging the widget is only possible on empty areas
   (interactive controls are excluded from the drag handler). Pressing on ANY
   icon/button and dragging past a small movement threshold must move the window;
   ordinary clicks (incl. the harness's XTEST clicks) must still fire; text input
   keeps caret/selection semantics (the prompt area is not drag-hijacked).

Out of scope for Wave 10: Blazor (unchanged surfaces), backend features beyond the
attachment-transcription seam the Speech-to-text action needs.

## Wave 12 — Requests UI unification (plan01.md, user 2026-12-27)

Replace the mixed Requests UI (horizontal split + per-file action tabs + the separate
TodoPanel surface) with ONE shared request workspace for every request type, including
ToDo. Binding contract: SPECS.md §5.5 Tab 1 + §6.10 (updated at Wave-12 kickoff) + the
§16 decision-log rows below. Summary of the binding decisions:

1. **Workspace shape:** per task-type subtab (kept from Wave 5b) → **Overview tab first**
   (All / Pending / Done filter, default **Pending**, scrollable, paginated at 100 via
   `GET /api/requests/page`) + **dynamic detail tabs** opened by double-clicking a row.
   Open detail tabs survive top-level tab switches within the browser session (no reload
   persistence — no request content in localStorage).
2. **Detail view:** header (subject, type, status, priority, created/updated, source,
   participants) followed by **exactly five tabs**: Metadata · Request · Proposal ·
   Actions · Logs. The per-action file tabs disappear. Attachments render inside the
   Request tab (metadata + download via a guarded route).
3. **Filter semantics:** Pending = `requested | proposed | approved | failed`;
   Done = `completed | rejected`. Approval moves to `approved` (executor completes later —
   the UI may show "Executing" but never pretends approval is execution).
4. **Actions tab:** one approve button (approves the SELECTED actions; unselected proposed
   actions flip to `rejected` in the same transition — existing pipeline semantics), one
   vertically stacked card per action with a **persisted** checkbox (`selected:` frontmatter,
   default true), a skill dropdown (machine-readable skill field schemas,
   `GET /api/skills?taskType=`), typed fields (validated server-side), and add/remove
   actions (`removed:` flag — files are never deleted; post-approval add/remove rejected).
5. **Proposal preservation:** `proposal.md` stays the immutable original AI proposal
   (machine-readable action block added); the final accepted action set is snapshotted
   separately on approval (`accepted-actions.jsonl`, append-only) for future learning —
   never used to train or call a model in this wave.
6. **ToDo migration:** TodoPanel is removed; the ToDo subtab is the shared workspace with
   the ToDo toolbar (quick-add → `ToDo` request via the existing facade, project/source
   filters, todo status/due/project editing through the request detail contract). Direct
   "Do it" leaves the overview — actions are reviewed + approved in the Actions tab (the
   direct-execution seam stays for chat confirmation + reminders, §16 Wave 5a).
7. **Fresh-vault seeding:** a freshly created vault gets exactly TWO demo requests per
   known UI task type (one pending, one done), clearly marked, idempotent via a vault
   marker; `requests:seedDemoRequests` (default on) — existing vaults are never touched.
8. **Kept features:** the Jira/GitLab saved-view chips (Wave 7b) survive as client-side
   overview filters; the NN backlog badges, SSE live refresh and the honest
   "not configured" state are unchanged.

Out of scope: reload persistence of open tabs, a new execution engine, new external
integrations, a general form builder, model training on the snapshot.
