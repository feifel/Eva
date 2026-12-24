# AIWorkFlow — Specification (SPECS.md)

A file-based, folder-driven workflow system that turns incoming work requests (E-Mail, Teams, Jira, manual todos, scheduled checks) into AI-generated action proposals, human-approved actions, and finally executed actions.

**Core principle:** Every request moves through a pipeline of folders. Each folder has **exactly one writer (producer)** and **exactly one reader (consumer)**. The file system itself is the message bus and the state machine.

---

## 1. Goals & Non-Goals

### Goals
- Unify all incoming work (E-Mail, Teams, Jira, scheduled checks, manual todos) into one consistent workflow.
- Keep all state inspectable as plain text files on disk (no database required).
- Human-in-the-loop: AI proposes, human approves, system executes.
- Permanent, auditable data archive per request (metadata, request content, every action and its result).
- Extensible: adding a new request type = adding a new folder under `Tasks/` + a new `Skill.md`.

### Non-Goals (v1)
- No database, no message queue, no cloud storage.
- No real-time SLA requirements (polling-based processing is acceptable).
- No multi-user collaboration (single user, single machine).

---

## 2. Directory Structure

```
MyWork/
├── Agents.md                          # Global agent instructions (persona, rules, tone, safety)
├── Skills/                            # Reusable skill definitions per action type
│   ├── EMailAction/
│   │   └── Skill.md
│   ├── TeamsAction/
│   │   └── Skill.md
│   ├── JiraTicketTriage/
│   │   └── Skill.md
│   ├── JiraComment/
│   │   └── Skill.md
│   ├── CreateFollowUpRequest/
│   │   └── Skill.md
│   └── AddToLLMWiki/
│       └── Skill.md
├── Wiki/                              # LLM wiki (lives in this repo); target of the AddToLLMWiki skill
│   └── <topic>.md
├── Tasks/                             # One folder per request type
│   ├── Mails/
│   │   ├── config.json                # Adapter selection + settings (§5.1.2)
│   │   ├── Workflow/
│   │   │   ├── 01-Requests/           # Pointer files: yyyy-MM-dd-#####
│   │   │   ├── 02-AiActionProposals/  # Pointer files: yyyy-MM-dd-#####
│   │   │   └── 03-ApprovedActions/    # Pointer files: yyyy-MM-dd-#####-action-NN.ptr
│   │   │   (completed requests: pointer deleted, data folder kept)
│   │   └── Data/
│   │       ├── .seen.json             # Dedup index (externalId → request id), see §5.1.1
│   │       └── yyyy/
│   │           └── MM/
│   │               └── dd/
│   │                   └── #####/     # One folder per request
│   │                       ├── attachments/   # E-Mail attachments, images, other binary files
│   │                       ├── metadata.json
│   │                       ├── request.md
│   │                       ├── proposal.md
│   │                       ├── action-01.md
│   │                       ├── action-02.md
│   │                       └── log.jsonl
│   ├── Teams/
│   ├── JiraTicketTriage/
│   ├── JiraRoadMapReadynessTracker/
│   ├── JiraBlockerMonitor/
│   ├── AddToLLMWiki/
│   ├── ManualTodoList/
│   ├── GitLabCodeReviews/
│   └── GitLabHygiene/
└── Tools/                             # .NET solution with the services
    ├── AiWorkFlow.Collector/          # Writes to 01-Requests
    ├── AiWorkFlow.Proposer/           # Reads 01, writes 02
    ├── AiWorkFlow.ReviewApp/          # Reads 02, writes 03
    └── AiWorkFlow.Executor/           # Reads 03, executes, deletes pointer
```

### Rules
- `Workflow/` folders contain **only pointer files** (tiny text files). They are transient.
- `Data/` folders contain the **permanent record**. They are never deleted.
- A pointer file's name is derived from the request ID; its content is the relative path to the data folder.
- Task type folder names are PascalCase and must match a registered task type (see §9).

---

## 3. File Formats

### 3.1 Pointer File

A pointer file is a plain UTF-8 text file with the **`.ptr` extension**. Its entire content is one line: the path to the data folder, relative to the pointer file's own location.

Example — `Tasks/Mails/Workflow/01-Requests/2026-12-24-00007.ptr`:

```
../../Data/2026/12/24/00007
```

Rules:
- Exactly one line, no trailing metadata.
- Path uses forward slashes, is relative, and resolves to an existing data folder.
- Pointer files are **moved** (atomic rename) between workflow folders — never edited in place.

### 3.2 Request ID

Format: `yyyy-MM-dd-#####`

- `yyyy-MM-dd` = date the request was created (local time).
- `#####` = zero-padded, monotonically increasing sequence number **per task type per day**, starting at `00001`.
- The sequence number is assigned by the writer of `01-Requests` (the Collector) and is unique per task type per day.
- Action pointer files append `-action-NN` (e.g., `2026-12-24-00007-action-01`).

### 3.3 `metadata.json`

Lives in every data folder. Contains only the **current state** of the request — the event trail lives in `log.jsonl` (see §3.7). Created by the Collector; the `status` field may be updated in place by the process that transitions the request (Proposer, ReviewApp, Executor). All other fields are immutable after creation.

```json
{
  "id": "2026-12-24-00007",
  "taskType": "Mails",
  "externalId": "graph:inbox:AAMkADY5...",
  "source": {
    "kind": "microsoft-graph",
    "reference": "AAMkADY5...​",
    "url": null
  },
  "createdAt": "2026-12-24T09:15:00+01:00",
  "status": "requested",
  "priority": "normal",
  "subject": "Re: Quarterly report",
  "participants": ["alice@contoso.com"]
}
```

`metadata.json` holds no event history — appending events to a JSON array would require rewriting the whole file on every change, which is not concurrency-safe when multiple services touch the request. Instead, every state change is appended as one line to `log.jsonl` (§3.7), which is the **single source of truth** for the event trail.

`externalId` is the **deduplication key** assigned by the Collector (see §5.1.1). It is namespaced by source kind (`graph:`, `jira:`, `gitlab:`, `manual:`) and identifies the *specific event* that produced the request, not just the originating object.

Status values (derived from file location, mirrored here for convenience):

| Status | Meaning |
|---|---|
| `requested` | Pointer in `01-Requests` |
| `proposed` | Pointer in `02-AiActionProposals` |
| `approved` | Pointer in `03-ApprovedActions` |
| `completed` | All actions executed; pointer deleted, data folder kept |
| `rejected` | User rejected the proposal; data folder kept, pointer deleted |
| `failed` | Execution failed permanently; see §7.3 |

### 3.4 `request.md`

Human/LLM-readable description of the request. Markdown. Created by the Collector.

```markdown
# Request 2026-12-24-00007

- **Type:** Mails
- **From:** alice@contoso.com
- **Subject:** Re: Quarterly report
- **Received:** 2026-12-24T09:14:32+01:00

## Body

Hi, can you send me the latest quarterly report by Friday?
...

## Attachments

- [quarterly-report.pdf](attachments/quarterly-report.pdf)
- [screenshot.png](attachments/screenshot.png)
```

### 3.4.1 `attachments/` folder

Each data folder contains an `attachments/` subfolder for binary files belonging to the request:

- **Contents:** E-Mail attachments, images pasted/referenced in Teams messages, files from Jira issues, or any other binary payload. Created empty by the Collector when the data folder is created.
- **Naming:** sanitized original file name; on collision, append `-1`, `-2`, … (e.g., `report.pdf`, `report-1.pdf`). Never overwrite an existing file.
- **References:** `request.md` and `action-NN.md` files reference attachments with **relative paths** (`attachments/<filename>`), so the data folder is fully self-contained and portable.
- **Size limits:** configurable per task type in `config.json` (default: skip attachments larger than 25 MB; record a placeholder note in `request.md` instead of the file).
- **Lifecycle:** written by the Collector (inbound) or the Executor (outbound, e.g., files generated for a reply); never modified afterwards. Attachments are part of the permanent audit trail and are never deleted.
- **Security:** the Executor validates attachment paths before use — they must resolve inside the request's own data folder (no path traversal, no absolute paths, no `..`).

### 3.5 `proposal.md`

Created by the Proposer. Contains the AI-generated action proposals in a machine-parseable form (front matter + markdown body).

```markdown
---
proposedAt: 2026-12-24T09:16:10+01:00
model: <model-id>
confidence: high
---

## Proposed Actions

### action-01
- **skill:** EMailAction
- **summary:** Reply to Alice with the quarterly report attached
- **draft:** |
  Hi Alice,
  please find the quarterly report attached...

### action-02
- **skill:** AddToLLMWiki
- **summary:** Add note that the quarterly report was requested
```

The Proposer writes one `action-NN.md` stub per proposed action into the data folder (see §3.6) so the ReviewApp can refine them individually.

### 3.6 `action-NN.md`

One file per action. Created by the Proposer as a stub, refined/approved by the ReviewApp, executed by the Executor.

```markdown
---
id: action-01
skill: EMailAction
status: proposed        # proposed | approved | rejected | executed | failed
approvedAt: null
executedAt: null
---

## Summary
Reply to Alice with the quarterly report attached.

## Payload
```yaml
to: alice@contoso.com
subject: "Re: Quarterly report"
body: |
  Hi Alice,
  please find the quarterly report attached...
attachments:
  - attachments/quarterly-report.pdf   # relative to the data folder
```

## Result
<!-- Filled in by the Executor after execution -->

### 3.7 `log.jsonl`

Append-only JSON Lines audit log per data folder. **This is the single source of truth for the event trail** — `metadata.json` deliberately contains no history (§3.3). Every state change appends exactly one line:

```json
{"at":"2026-12-24T09:15:00+01:00","actor":"collector","event":"request.created"}
{"at":"2026-12-24T09:16:10+01:00","actor":"proposer","event":"proposal.created","actions":["action-01","action-02"]}
{"at":"2026-12-24T10:02:00+01:00","actor":"user","event":"request.approved","actions":["action-01","action-02"]}
{"at":"2026-12-24T10:02:30+01:00","actor":"executor","event":"action.executed","action":"action-01","result":"success","detail":"Message sent via Graph API, id=..."}
```

Rules:
- **Append-only:** services only ever append lines; the file is never rewritten or truncated.
- **Concurrency-safe:** each service appends only its own events; a half-written line (crash mid-write) is detected by a failed JSON parse of the last line and truncated on next read.
- **Event names:** dotted, e.g., `request.created`, `proposal.created`, `request.approved`, `request.rejected`, `action.executed`, `action.failed`, `request.completed`.
- **Actors:** `collector`, `proposer`, `user` (via ReviewApp), `executor`.

---

## 4. Workflow State Machine

```mermaid
stateDiagram-v2
    [*] --> Requested: Collector creates data folder + pointer in 01-Requests
    Requested --> Proposed: Proposer moves pointer to 02-AiActionProposals
    Proposed --> Approved: ReviewApp moves pointer to 03-ApprovedActions
    Proposed --> Rejected: ReviewApp deletes pointer (data kept)
    Approved --> Executed: Executor runs actions, deletes pointer
    Executed --> Failed: Executor cannot complete (retry policy, §7.3)
    Failed --> Executed: Manual retry via ReviewApp
    Executed --> [*]
```

### Folder ownership matrix

| Folder | Writer (producer) | Reader (consumer) |
|---|---|---|
| `01-Requests` | Collector | Proposer |
| `02-AiActionProposals` | Proposer | ReviewApp |
| `03-ApprovedActions` | ReviewApp | Executor |

There is no `04-Completed` folder: once the Executor finishes a request, the pointer is **deleted**. The data folder (with `log.jsonl` and all action files) is the permanent record.

**Invariant:** A pointer file exists in exactly one workflow folder at a time. Transitions are performed with an atomic file move (`File.Move` within the same volume). This is the only synchronization primitive needed, given the single-writer/single-reader rule.

---

## 5. Components (.NET)

All components are .NET services in the `Tools/` solution. They share a common library `AiWorkFlow.Core` (models, file format parsers, pointer move helpers, logging).

### 5.1 `AiWorkFlow.Collector` — writer of `01-Requests`

- Runs on a schedule (e.g., every 5 minutes) or on demand.
- **Config-driven adapters:** the Collector discovers task types by scanning `Tasks/*/config.json` (§5.1.2). Each config selects one of the built-in adapter engines and passes adapter-specific settings. Adapters are implemented **once** and parameterized by config — new Jira projects, queries, or monitored channels require only a new `config.json`, no new code.
- Built-in adapter engines:
  - **`graph` adapter:** polls mailbox and Teams messages (delta query / `messages` endpoint) per configured folder/channel; converts to request.
  - **`jira` adapter:** polls Jira via a configured JQL query (e.g., new tickets assigned to me, new comments, blockers).
  - **`gitlab` adapter:** runs configured hygiene/review checks (stale branches, pending merge requests, code reviews) per configured project.
  - **`manual` adapter:** watches an `inbox.txt` / simple CLI (`dotnet run -- add-todo "..."`) or a designated folder for user-dictated todos.
  - **`custom` adapter:** escape hatch — a named adapter implemented in code and registered in `config.json`, for genuinely novel sources.
- For each new request:
  1. Allocate next sequence number for the day (per task type).
  2. Create `Data/yyyy/MM/dd/#####/` with `metadata.json`, `request.md`, `attachments/`, `log.jsonl`.
  3. Store inbound attachments (mail attachments, Teams images, Jira files) into `attachments/` and reference them in `request.md`.
  4. Write pointer file into `01-Requests`.
- **Idempotency:** see §5.1.1.

#### 5.1.2 Per-task-type `config.json`

Every task type folder contains a `config.json` that fully describes how its requests are collected. Everything about a task type is co-located in its folder:

```json
{
  "taskType": "JiraBlockerMonitor",
  "adapter": "jira",
  "pollIntervalMinutes": 15,
  "settings": {
    "jql": "project = BLOCKERS AND status = Blocked AND sprint in openSprints()",
    "eventScope": "issue",
    "reReportPolicy": "deterministic"
  }
}
```

- **`taskType`:** must match the folder name (PascalCase).
- **`adapter`:** selects the adapter engine (`graph`, `jira`, `gitlab`, `manual`, `custom`).
- **`pollIntervalMinutes`:** overrides the global default polling interval.
- **`settings`:** adapter-specific parameters; the contract is defined per adapter engine (e.g., `jql` + `eventScope` for `jira`, `mailboxFolder`/`channelIds` for `graph`, `checks` for `gitlab`). Secrets are never stored here — only references (e.g., `"connection": "jira-contoso"` pointing to a credential configured outside the workflow tree, §7.5).
- **Multiple configs per source:** e.g., two Jira projects with different queries = two task type folders, each with its own `config.json`.
- The Collector validates each `config.json` at startup; invalid configs are logged and skipped (the rest of the system keeps running).

#### 5.1.1 Deduplication via `externalId`

Every request carries a flat, namespaced `externalId` in `metadata.json` that the Collector uses to decide whether an item has already been processed:

- **Format:** `<source-kind>:<scope>:<specific-event-id>`, e.g.:
  - `graph:inbox:AAMkADY5...` — a specific mail message
  - `graph:teams:19:meeting_..._message` — a specific Teams message
  - `jira:comment:ISSUE-123:comment-456` — a specific comment/update event (the issue key alone is **not** enough, since multiple events on one issue must produce separate requests)
  - `gitlab:stale-branch:repo!123` — a deterministic condition-based ID for scheduled checks
  - `manual:<uuid>` — manually created todos (no external source)
- **Index:** per task type, the Collector maintains `Tasks/<Type>/Data/.seen.json`, a map of `externalId → request id`. On each poll it loads the index into memory, skips items whose `externalId` is already present, and appends new entries after creating the request.
- **Pruning:** entries older than a configurable retention window (default 90 days) are pruned from `.seen.json`, since the Collector's polling window is bounded anyway.
- **Re-reporting policy:** scheduled checks may either use a deterministic ID (report once per condition) or include the check date in the ID (re-report every run) — decided per adapter via the `reReportPolicy` setting in the task type's `config.json` (§5.1.2).
- **Fallback:** if `.seen.json` is missing or corrupt, the Collector rebuilds it by scanning `metadata.json` files of recent data folders.

### 5.2 `AiWorkFlow.Proposer` — reader of `01`, writer of `02`

- Watches `01-Requests` (FileSystemWatcher + debounce, or polling fallback).
- For each pointer:
  1. Read `request.md` + `metadata.json`.
  2. **Discover skills:** scan `Skills/*/Skill.md`, parse the front matter (§6.2), and filter to skills whose `taskTypes` includes the current task type (plus skills with `taskTypes: [*]`).
  3. Call the LLM with `Agents.md` + the filtered `Skill.md` contents + request content.
  4. Parse the structured response into `proposal.md` + `action-NN.md` stubs in the data folder.
  5. Append to `log.jsonl`, update `metadata.json` status.
  6. **Move** the pointer from `01-Requests` to `02-AiActionProposals`.
- On LLM/parse failure: leave pointer in `01-Requests`, increment a retry counter in `metadata.json`; after N attempts, move pointer to `01-Requests/_failed/` (subfolder, still read by Proposer only for manual retry) and log the error.

### 5.3 `AiWorkFlow.ReviewApp` — reader of `02`, writer of `03`

- Interactive .NET app (console TUI or WPF/Blazor — implementation choice; the spec only requires the file contract).
- Lists all pointers in `02-AiActionProposals` across all task types.
- For a selected request, shows `request.md` and each `action-NN.md`; user can:
  - **Refine** an action (edit summary/payload → rewrites `action-NN.md`).
  - **Approve** one or more actions → sets `status: approved` in the action file, then moves the request pointer to `03-ApprovedActions`.
  - **Reject** the whole request → deletes the pointer, sets `status: rejected` in `metadata.json`, logs it.
- Only approved actions are referenced by the pointer in `03-ApprovedActions`; rejected action files stay in the data folder with `status: rejected`.

### 5.4 `AiWorkFlow.Executor` — reader of `03`

- Watches `03-ApprovedActions`.
- For each pointer:
  1. Read the data folder; find all `action-NN.md` with `status: approved`.
  2. For each action, load the corresponding `Skills/<skill>/Skill.md` and execute it via the skill runner (see §6).
  3. Write the result into the action file (`status: executed|failed`, `executedAt`, `## Result` section) and append to `log.jsonl`.
  4. When **all** actions are terminal (executed or failed): **delete** the pointer (the data folder is the permanent record, see §7.4).
- Executes actions **sequentially per request**, in `action-NN` order. Different requests may run in parallel (bounded).
- **Idempotency:** before executing, check the action file's `status`; never re-execute an `executed` action. External side effects that support idempotency keys should use the action id as the key.

---

## 6. Skills System

**Separation of concerns:** `Agents.md` = policy, `Skills/` = discovery, `Skill.md` = contract. `Agents.md` never enumerates skills — the "what/when" of each skill lives only in its `Skill.md`, so there is a single source of truth that cannot drift.

### 6.1 `Agents.md` (root)

Global instructions for every LLM interaction. Contains **policy only**, never a skill catalog:

- Persona and general rules (tone, language, privacy).
- The **proposal output contract**: the structured format the LLM must return (which becomes `proposal.md` + `action-NN.md` files).
- General safety rules (e.g., "never propose sending to external domains without an explicit approval flag", "prefer `NoAction` when unsure").
- A short pointer: *"Available skills are discovered from the `Skills/` folder at runtime — see each `Skill.md`."*

### 6.2 `Skills/<SkillName>/Skill.md`

Each skill describes one kind of action the system can perform. A `Skill.md` starts with a **machine-readable front matter block** (same style as action files) that drives discovery and execution:

```markdown
---
name: EMailAction
purpose: Send or reply to an email via Microsoft Graph
whenToUse: The request requires answering or forwarding an email
taskTypes: [Mails]
implementedBy: AiWorkFlow.Skills.EMailAction
---

# Skill: EMailAction

## Input contract
YAML payload with: to, cc, subject, body, attachments (paths relative to data folder).

## Validation rules
- to must be a valid address
- body must not be empty
- attachments must exist

## Safety
- Never send to external domains without explicit user approval flag.
```

Front matter fields:

| Field | Used by | Purpose |
|---|---|---|
| `name` | Proposer, Executor | Unique skill identifier; must match the folder name |
| `purpose` | Proposer (LLM prompt) | One-line description of what the skill does |
| `whenToUse` | Proposer (LLM prompt) | Guidance for the LLM on when to propose this skill |
| `taskTypes` | Proposer | Task types that may use this skill; `[*]` = all task types |
| `implementedBy` | Executor | .NET type/assembly that executes the skill |

Discovery & usage:

- The **Proposer** scans `Skills/*/Skill.md` at proposal time, parses the front matter, filters by the current task type, and injects the matching `Skill.md` contents into the LLM prompt (§5.2 step 2).
- The **Executor** resolves `implementedBy` to run the action deterministically, and applies the `## Validation rules` + `## Safety` sections before execution.
- Skills are plain folders; **adding a skill = adding a folder** — no changes to `Agents.md`, no config registration for discovery (only the implementation assembly must be registered for the Executor).

### 6.3 Built-in skills (v1)

| Skill | Purpose |
|---|---|
| `EMailAction` | Send/reply to mail via Graph API |
| `TeamsAction` | Send/reply to Teams message/channel via Graph API |
| `JiraComment` | Add comment to a Jira issue |
| `JiraTransition` | Transition a Jira issue (status change) |
| `CreateFollowUpRequest` | Create a new request in `01-Requests` of another task type (e.g., `AddToLLMWiki`) |
| `AddToLLMWiki` | Append/update an entry in the LLM wiki (`Wiki/` folder in this repo) |
| `NoAction` | Explicitly do nothing (proposal option) |

---

## 7. Cross-Cutting Concerns

### 7.1 Atomicity & Concurrency
- All state transitions = atomic `File.Move` of a pointer file within the same volume.
- Single instance per role enforced via a named mutex / lock file (`<folder>/.lock`) at startup.
- `FileSystemWatcher` events are debounced (e.g., 500 ms) and re-validated (file may have moved already) before processing.
- Readers tolerate a pointer disappearing mid-processing (another instance already took it) — treat as "skip".

### 7.2 Idempotency
- Collectors dedupe by external reference (§5.1).
- Executor never re-executes `executed` actions (§5.4).
- All services are safe to restart at any time; state is fully recoverable from the folders.

### 7.3 Failure Handling
- Transient failures (network, API 429/5xx): retry with exponential backoff inside the Executor; max 5 attempts per action per run.
- Permanent failure: action file gets `status: failed` + error in `## Result`; the request pointer is deleted only if no other action is pending; otherwise it stays in `03-ApprovedActions` for manual retry from the ReviewApp.
- A global `_deadletter/` folder per workflow stage catches pointers that repeatedly fail processing (e.g., corrupt proposal).

### 7.4 Archiving
- There is no archive folder: after execution the Executor **deletes the pointer**. The **data folder is never deleted** — it is the permanent audit trail (`metadata.json`, `log.jsonl`, action files, attachments).
- Optional: nightly job compresses data folders older than 1 year into `.zip` (out of scope for v1).

### 7.5 Secrets & Configuration
- No secrets in `MyWork/`. Secrets (Graph client secret, Jira token, LLM API key) live in environment variables or user-secrets / DPAPI-protected config outside the workflow tree.
- `MyWork/config.json` (non-secret, global): paths, default polling interval, retention, LLM model selection, retry limits, named connections (credential references used by task type configs).
- `Tasks/<Type>/config.json` (non-secret, per task type): adapter selection and adapter-specific settings (§5.1.2).

### 7.6 Observability
- Every state change is appended to the request's `log.jsonl` — the single source of truth for the event trail (§3.7).
- Each service writes its own rolling log file under `MyWork/.logs/<service>.log`.
- Optional: a `Dashboard` command in the ReviewApp aggregates open pointers per stage across all task types.

### 7.7 Security
- The Executor is the only component with write access to external systems (Graph, Jira, GitLab).
- LLM output is treated as untrusted: proposals are only *proposed*; nothing external is triggered without a human-approved action file.
- Payload validation per skill runs before execution (schema + safety rules from `Skill.md`).

---

## 8. Naming & Format Conventions (summary)

| Item | Convention |
|---|---|
| Request pointer | `yyyy-MM-dd-#####.ptr` |
| Action pointer | `yyyy-MM-dd-#####-action-NN.ptr` |
| Data folder | `Data/yyyy/MM/dd/#####/` |
| Sequence numbers | Zero-padded to 5 digits, per task type per day, assigned by Collector |
| Action numbering | `01`, `02`, … assigned by Proposer in proposal order |
| Encoding | UTF-8 (no BOM), LF line endings |
| Timestamps | ISO 8601 with offset |
| Task type folder | PascalCase, described by its own `config.json` (§5.1.2) |

---

## 9. Extensibility: Adding a New Request Type

**Default path (no code):**

1. Create `Tasks/<NewType>/Workflow/{01-Requests,02-AiActionProposals,03-ApprovedActions}` and `Tasks/<NewType>/Data/`.
2. Create `Tasks/<NewType>/config.json` selecting an existing adapter engine and its settings (e.g., a new Jira query for a different project — copy an existing config as template).
3. Add/adjust `Skills/<SkillName>/Skill.md` files as needed (skills are discovered automatically via front matter, §6.2).

**Code path (only when needed):**

4. Implement a new adapter engine or a `custom` adapter, and any new skill implementations.

No changes to the Proposer, ReviewApp, or Executor are required — they are task-type agnostic.

---

## 10. Acceptance Criteria (v1)

1. A scheduled check (e.g., Jira query) produces a pointer in `01-Requests` within one polling cycle; the data folder contains valid `metadata.json`, `request.md`, `log.jsonl`.
2. The Proposer produces `proposal.md` + action stubs and moves the pointer to `02-AiActionProposals`; the `01` folder no longer contains it.
3. The ReviewApp can refine, approve (subset of actions), or reject; approved pointers appear in `03-ApprovedActions`.
4. The Executor runs approved actions in order, records results in the action files and `log.jsonl`, and deletes the pointer.
5. Restarting any service at any time loses no state and never duplicates an external side effect.
6. Adding a new task type requires only folder creation + a `config.json` (+ skill files; adapter/skill code only for genuinely new sources).
7. All workflow state is human-readable without any tooling (plain text/JSON/Markdown).

---

## 11. Open Questions (to decide during implementation)

- ReviewApp UI: console TUI vs. WPF vs. local Blazor page?
- LLM provider/model for the Proposer (local vs. API)?

### Decided

- Pointer file extension: **`.ptr`**.
- `04-Completed`: **not needed** — the Executor deletes the pointer after execution; the data folder is the permanent record.
- LLM wiki: **lives in this repo** under `MyWork/Wiki/` (target of the `AddToLLMWiki` skill).