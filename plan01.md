# Requests UI unification plan

## Goal

Replace the current mixed Requests UI with one shared request workspace for every
request type, including ToDo.

The shared workspace has:

1. A task-type subtab bar.
2. An overview tab for each task type.
3. Dynamic detail tabs opened by double-clicking a request row.
4. A detail header followed by exactly five tabs:
   - Metadata
   - Request
   - Proposal
   - Actions
   - Logs
5. Attachments shown inside the Request tab.

The overview tab is the first tab for every task type. It shows All / Pending /
Done, defaults to Pending, is scrollable, and pages at 100 records.

## Current-state findings

- `RequestsPanel.razor` currently uses a horizontal split: list on top, detail on
  the bottom.
- It has one detail file tab per action (`action-01`, `action-02`, ...).
- `TodoPanel.razor` is a separate, materially different UI.
- `EvaShell.razor` keeps all top-level panels mounted, so switching between
  Requests and Wiki already preserves component state within the current browser
  session.
- The pipeline API already has request detail, action refine, action subset
  approval, and request reject/retry operations.
- `proposal.md` is the durable AI proposal artifact. It must contain the
  proposed actions in the same semantic form as the Actions tab.
- The action API currently edits only summary/payload. It cannot change the
  action skill.
- Action payloads are raw YAML strings, and the skill contract currently has
  prose input-contract text but no machine-readable field schema.
- Request detail currently does not expose attachment metadata or a download
  endpoint.
- `GET /api/requests` has a limit but no real page/offset contract.

## Product decisions for the plan

These are safe defaults based on the existing pipeline:

- "Pending" means `requested`, `proposed`, `approved`, or `failed`.
- "Done" means `completed` or `rejected`.
- Approving moves a request to the pipeline's `approved` state; the executor
  subsequently moves it to `completed`. The UI may show "Executing" while this
  happens, but it does not pretend that approval itself is execution.
- Open detail tabs survive switching between Requests, Wiki, Chats, and
  WorkLog in the current browser session. Reload persistence is not required
  by the stated behavior.
- The action dropdown changes the skill/type of an existing action.
- Users can add and remove action rows.
- Action fields are saved to the vault. Checkbox selection is also persisted,
  so a user can leave and return without losing it.
- The original AI proposal is immutable after creation.
- The accepted/final action set is stored separately from the original
  proposal so it can be used for future learning.

If any of these defaults are wrong, the implementation can adjust before
editing code.

## Implementation plan

### Phase 0 - Specification and contract decisions

Update `SPECS.md` and `CHANGE_REQUESTS.md` so the UI contract is binding:

- Overview tab is first for every task type.
- Detail tabs are dynamic, opened by double-click.
- Detail tab order is Metadata / Request / Proposal / Actions / Logs.
- Pending is the default filter.
- 100 records per page.
- Open detail tabs survive top-level tab switches.
- Actions are one vertically stacked tab.
- One approve button approves the selected actions.
- Unselected actions are rejected during approval.
- Action fields are typed and persisted.
- Attachments are visible and downloadable.
- `proposal.md` contains the original AI action proposals.
- The final accepted actions are collected separately for future learning.
- Users can add and remove actions.
- A freshly created vault contains two test requests of every known request
  type, so all request-type UI states can be exercised immediately.

Also document the safe defaults above.

### Phase 1 - Shared request workspace shell

Create shared Blazor components instead of extending `RequestsPanel` and
`TodoPanel` independently:

- `RequestTypeWorkspace.razor`
  - Task-type subtab.
  - Overview tab.
  - Dynamic detail tabs.
  - Active-tab and open-tab state.
- `RequestOverview.razor`
  - All / Pending / Done filter.
  - Scrollable list.
  - 100-record pagination.
  - Double-click opens a detail tab.
- `RequestDetailWorkspace.razor`
  - Header.
  - Metadata / Request / Proposal / Actions / Logs tabs.
- `RequestAttachments.razor`
  - Attachment metadata and download links.

Keep `RequestsPanel.razor` as the task-type container, but remove the current
horizontal split and the ToDo-specific branch.

Replace `TodoPanel.razor` usage inside the Requests tab with the shared
workspace. Retain only ToDo-specific toolbar behavior that still matters:

- Quick-add.
- Optional project/source filters.
- Todo status and due/project editing through the request detail contract.

Do not keep two independent list/detail implementations.

### Phase 2 - Pagination and server-side filtering

Add a paged request query contract without breaking existing clients:

- `GET /api/requests/page`
- Query parameters:
  - `taskType`
  - `status` (`all`, `pending`, `done`)
  - `page`
  - `pageSize=100`
- Response:
  - `items`
  - `totalCount`
  - `page`
  - `pageSize`

Use the existing repository/cache query path. Filter before pagination.
The server should return at most 100 records per page.

Keep the existing `GET /api/requests` array contract for current callers.

Update `EvaApiClient` and `RequestModels.cs` for the paged contract.

### Phase 3 - Detail tab state and navigation

Store open detail tabs in `RequestsPanel` state:

- Composite key: task type + request id.
- Overview tab is always the first tab.
- Double-click creates or activates a detail tab.
- Detail tab labels use subject/title, with id fallback.
- Closing a detail tab removes it.
- Switching task-type subtabs preserves all open detail tabs.
- Switching the top-level Eva tab preserves the complete Requests state because
  `EvaShell` already mounts all panels.
- The active detail tab is remembered per task type.

Do not store sensitive request content in localStorage. Store only tab identity
and active selection if reload persistence is later requested.

### Phase 4 - Unified detail header and five-tab detail view

Implement the shared detail workspace:

- Header:
  - Subject/title.
  - Task type.
  - Status.
  - Priority.
  - Created/updated.
  - Source kind/reference.
  - Participants when present.
- Metadata tab:
  - Read-only `metadata.json`.
- Request tab:
  - Sanitized Markdown rendering.
  - Attachments list with name, type, size, and download.
- Proposal tab:
  - Read-only proposal Markdown.
  - `proposal.md` contains the original AI-generated action proposals, including
    the actions shown in the Actions tab at proposal time.
  - The proposal remains immutable after creation.
- Actions tab:
  - One approve button at the top.
  - All actions vertically stacked.
  - Per-action checkbox.
  - Per-action action-type dropdown.
  - Per-action typed fields.
  - Add action button.
  - Remove action button.
  - Unselected actions appear disabled/grayed.
- Logs tab:
  - Read-only append-only log events.

The existing per-action file tabs disappear. The existing request-level
approve/reject/retry controls move into the shared detail workspace.

### Phase 5 - Machine-readable action definitions

Introduce a reusable action-definition contract for each skill:

- Name/id.
- Display label.
- Applicable task types.
- `implementedBy`.
- Field definitions:
  - key
  - label
  - type (`text`, `textarea`, `email`, `url`, `date`, `datetime`, `number`,
    `boolean`, `markdown`, `json`)
  - required
  - max length
  - default
  - allowed values
  - multiline/markdown hint

The action definition lives once in the skill contract. It is reusable across
all request types that declare applicability.

For existing skills, seed definitions from `SkillDefaults`. For user-authored
skills, add a machine-readable schema section to `Skill.md` and validate it
during discovery.

Expose:

- `GET /api/skills?taskType=<Type>` - applicable action definitions.
- `GET /api/skills/{name}` - one definition.

The UI dropdown is populated only from applicable definitions.

### Phase 5A - Proposal/action data preservation

Keep the original AI proposal and the final accepted action set as separate
durable records:

- `proposal.md` remains the immutable original AI proposal.
- Its action section is the source of truth for the proposal-time action list.
- The Actions tab renders the live action records from `action-NN.md`.
- When the user edits, adds, removes, changes skill, or changes fields, the
  original `proposal.md` does not change.
- On approval, persist a final accepted action snapshot for future learning:
  - request id/task type
  - original proposal action id and final action id
  - skill/type
  - summary
  - typed payload/YAML
  - selected/unselected decision
  - approved timestamp
- Store the snapshot in `Data/.../<id>/accepted-actions.jsonl`, append-only and
  separate from `proposal.md` and the executable `action-NN.md` files.
- Each approval writes one JSONL record for the complete final decision,
  including selected and unselected actions.
- Do not use the snapshot to train or call any model in this phase.
- Keep the snapshot out of the normal request detail UI unless a later feature
  needs it.

The proposal parser and writer must ensure that proposal action records are
complete enough to be displayed and compared with the live Actions tab.

The proposal action section should use a stable machine-readable structure
inside `proposal.md`, for example YAML frontmatter or a fenced YAML block.
The human-readable proposal summary remains available for display.

### Phase 6 - Typed action editing and skill changes

Extend the request action refine contract:

- `skill`
- `summary`
- `fields` (typed key/value object)
- `payload` (optional raw compatibility field)

Server behavior:

- Validate the new skill against the task type.
- Validate fields against the selected skill's schema.
- Serialize validated fields into the existing YAML payload format.
- Preserve unknown fields only in a compatibility mode if required.
- Reject a skill change after approval/execution.
- Keep the existing `PATCH /actions/{actionId}` route additive.

The UI:

- Renders fields from the action definition.
- Uses a raw/rendered toggle for Markdown fields.
- Saves field changes through the existing action refine route.
- Shows validation errors inline.
- Keeps edits in component state while saving and restores them after SSE
  refresh.

The action dropdown can change the skill of an existing action. The action id
and action file slot remain stable.

### Phase 6A - Add/remove actions

Allow the Actions tab to modify the live action set:

- Add action:
  - User chooses a supported skill/action type.
  - A new `action-NN.md` file is allocated in the next available slot.
  - The action starts as `proposed`, selected by default.
  - The action is appended to the request's live action list.
- Remove action:
  - Remove only a proposed action that has not been approved/executed.
  - The action record is marked `removed` or moved to an append-only archive.
  - Do not delete the original action file or rewrite history.
  - The removed action is excluded from the Actions tab and approval subset.
- Persist add/remove operations through the pipeline API in a gated commit.
- Log `action.added` and `action.removed` events.
- Recalculate action ids/slots without renumbering existing files.
- Keep an action file's id stable after creation.
- Reject add/remove after approval/execution.
- Preserve the original `proposal.md`; add/remove changes only the live action
  set.

API additions:

- `POST /api/requests/{taskType}/{id}/actions`
  - Creates a new action from a skill and optional summary/payload.
- `DELETE /api/requests/{taskType}/{id}/actions/{actionId}`
  - Removes a proposed action without destroying its audit record.

The UI should show a clear Add action button and a remove affordance on each
action card. Removal requires a confirmation when the action has user edits.

### Phase 7 - Persistent action selection

Persist the selected/checked state with the action record:

- Add a review-selection field to `action-NN.md` frontmatter:
  - `selected: true|false`
- Default missing/legacy values to `true`.
- Update parsers, writers, cache projection, and rebuild logic.
- Add a PATCH route for selection only, or include selection in the refine
  contract.
- On SSE refresh, preserve selection if the server has it.
- On approval:
  - The selected actions are approved.
  - Every unselected proposed action is rejected in the same transition.

This makes selection survive tab switches and browser reloads. It also avoids
keeping approval choices only in Blazor memory.

The selected flag is part of the live action record, not the original
`proposal.md`.

### Phase 8 - Attachments

Add attachment projection to request detail:

- `RequestDetailDto.Attachments`
- Attachment name, relative path, size, MIME type, kind, and skipped/placeholder
  state.

Add a safe download route:

- `GET /api/requests/{taskType}/{id}/attachments/{attachmentId}`
- Validate task type, request id, and attachment path.
- Resolve only inside the request's `attachments/` folder.
- Return MIME type and `Content-Disposition`.
- Never expose absolute vault paths.

Render attachment cards in the Request tab. Keep the existing vault attachment
contract and privacy rules.

### Phase 9 - ToDo behavior migration

Move ToDo-specific behavior into the shared request workspace without keeping
the old TodoPanel:

- Quick-add creates a `ToDo` request.
- Existing todo status open/done remains available in the detail header or
  Metadata/Request area.
- Due/project/source/attachment remain visible.
- Existing direct "Do it" behavior is removed from the overview. Actions are
  reviewed in the shared Actions tab and approved together.
- Todo-specific edit fields are mapped to the request detail contract.
- If the existing todo API cannot represent all fields, add a ToDo projection
  to `RequestDetailDto` rather than creating another UI.

The result is one list/detail interaction model for ToDo, Mails, Teams, Jira,
GitLab, and future task types.

### Phase 10 - UI styling and interaction

- Reuse the existing request/todo visual tokens.
- Overview rows support single-click selection and double-click open.
- Detail tabs use a horizontal tab strip, with active tab state.
- The Actions tab uses one vertically stacked card per action.
- Selected action cards are normal; unselected cards are muted and disabled.
- Markdown fields have a raw/rendered toggle.
- Keep keyboard navigation, ARIA tab roles, focus behavior, and Escape close.
- Ensure 100-record pagination remains usable at narrow widths.
- Update EN/DE resources and parity tests.

### Phase 10A - Fresh-vault request seeding

Create a vault seeder that runs only when a vault is first created:

- Create exactly two requests for every request type displayed in the Requests
  tab.
- Include the fixed UI types:
  `ToDo`, `Mails`, `Teams`, `JiraTickets`, `GitLab`,
  `ToBeDocumented`, `WorkLogSubmission`, and `WikiDraft`.
- Include code-registered and collector-seeded types as they are added to the
  request-type registry.
- Make the two requests distinct enough to test the UI:
  - one pending request
  - one done request
- Give each request a valid subject, request Markdown, metadata, proposal,
  actions, and log trail.
- Create at least two actions on the pending request so stacked Actions-tab,
  checkbox, add/remove, and approval behavior can be tested.
- Use only supported skills for the task type.
- Keep the seed requests clearly marked as test/demo records.
- Do not overwrite or add seed records to an existing vault.
- The seeder must be idempotent and record a vault-level marker so a later
  restart cannot duplicate requests.
- Add a test that creates a fresh vault and verifies exactly two records per
  known task type.

This seeding is for a freshly created vault. If production fake data is not
acceptable, gate it behind an explicit fresh-vault/test configuration while
still keeping the default test/dev vault behavior.

### Phase 11 - Tests and QA

Backend:

- Paged query: page size 100, filters, ordering, task-type composite keys.
- Action schema parsing and validation.
- Skill change validation.
- Selection persistence and approval subset behavior.
- Attachment metadata/download path guards.
- ToDo projection and edit round trips.
- Cache rebuild and migrations.
- Proposal action list round trips and immutability.
- Accepted action snapshot creation and append-only behavior.
- Add/remove action API behavior, id allocation, audit trail, and
  post-approval rejection.
- Fresh-vault seeding creates exactly two requests per known task type.

Web contracts:

- Paged DTO round trips.
- Action definitions DTO round trips.
- Request detail attachment DTO round trips.
- Existing `RequestsWebContractTests` remain green.

Blazor/harness:

- Pending is the default.
- All/Pending/Done filtering.
- 100-record pagination.
- Double-click opens a detail tab next to Overview.
- Detail tab state survives Requests -> Wiki -> Requests.
- Five detail tabs appear exactly once.
- Actions tab stacks multiple actions.
- Checkbox selection disables unselected action cards.
- Action dropdown changes skill and fields.
- Markdown raw/render toggle.
- Save/reload preserves fields and selection.
- Add action creates a new stacked action card.
- Remove action removes it from approval and preserves its audit record.
- `proposal.md` remains unchanged after edits/add/remove.
- Accepted action snapshot is created on approval.
- Approve all selected actions; unselected actions rejected.
- Attachments render/download.
- ToDo overview/detail matches the shared request UI.
- EN/DE parity and screenshots.

Run the smallest relevant tests first, then the full xUnit suite and the QA
harness. The UI review must inspect the overview, detail tabs, and Actions tab
at desktop and narrow widths.

## Acceptance checklist

- Every request task type uses the same overview/detail workspace.
- ToDo no longer uses a separate list/detail UI.
- Overview is the first tab and is selected by default.
- Pending is the default filter.
- All / Pending / Done are available.
- Lists page at 100 records.
- Double-click opens a detail tab next to Overview.
- Open detail tabs survive top-level tab switches.
- Detail has exactly Metadata / Request / Proposal / Actions / Logs.
- Request attachments are visible and downloadable.
- Actions are vertically stacked in one Actions tab.
- One approve button approves selected actions.
- Unselected actions are visibly inactive.
- Action dropdown uses reusable skill definitions.
- Typed fields render, including Markdown raw/render toggle.
- Action edits and selections persist.
- Original AI proposal actions remain unchanged.
- Final accepted action set is collected separately.
- Users can add and remove proposed actions.
- A freshly created vault contains two requests for every known task type.
- Approval uses current pipeline semantics and executor completion.
- No request content is stored in localStorage.
- EN/DE resources and tests remain in parity.

## Suggested implementation order

1. Spec and contract.
2. Paged request API and DTO.
3. Shared overview/workspace shell.
4. Detail tabs and tab-state migration.
5. Proposal/action preservation contract.
6. Action schema and typed fields.
7. Add/remove action API.
8. Selection persistence.
9. Attachments.
10. ToDo behavior migration.
11. Fresh-vault request seeding.
12. Styling, i18n, tests, QA, and UI review.

## Non-goals for the first implementation

- Reload persistence of open tabs.
- A new action execution engine.
- New external integrations.
- A general-purpose visual form builder outside the action schema.
- Training or using the accepted-action snapshot for proposal improvement.
