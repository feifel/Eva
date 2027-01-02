# SPECS.md — Eva (Windows)

> **Date:** 2026-12-20 (rev. 2026-12-20 — WPF → Avalonia shell, thin-client widget; agent-team workflow) · **Status:** Draft, Windows-first, Linux-ready
> **Purpose:** Self-contained specification and context document. Use it as the starting context for every AI-assisted development session.
> **Team:** Implementation is executed by an AI agent team — workflow in [`AGENTS.md`](AGENTS.md), role definitions in `.opencode/agents/`, per-phase kickoff prompts in `prompts/`. Roles deliberately live outside this spec to keep it tool-agnostic.
> **Project directory (on Windows):** `Eva/` — this document lives there as `SPECS.md`.

---

## 1. Overview

**Eva** is a Windows desktop app (tray widget) for a single .NET developer on a corporate machine. Eva observes work automatically (window context, screenshots, speech), builds a structured **work log**, surfaces **M365 Copilot knowledge** via the Graph API, provides **voice input/output** (STT/TTS), and integrates **JIRA** plus a **Wiki/Todo** Markdown repo.

The UI is a **small always-on-top widget** (minimal Avalonia shell: tray icon + widget chrome only) with live counters, attachment buttons, a template dropdown and a one-line AI prompt — plus a **maximized view** with four tabs (TODO List, Work Log, Chat, LLM Wiki), implemented as a **Blazor browser UI** served by the .NET backend on localhost.

All logic (capture, audio, worklog, LLM, storage, scheduler) lives in a **cross-platform .NET 10 backend**. The Avalonia shell is deliberately minimal (always-on-top widget + tray icon) and is a **thin client**: the backend renders state (REST/SSE), the shell only displays it and sends commands. Because Avalonia is cross-platform, the **same widget codebase runs on Windows and Linux** — the Linux port only swaps the platform capture/audio implementations and the tray integration, not the shell.

### Guiding principles

| # | Principle | Consequence |
|---|---|---|
| 1 | **Windows-first, Linux-ready** | Windows is the target platform; all logic in a cross-platform .NET 10 backend; the Avalonia shell is cross-platform too (same widget code on Windows and Linux) |
| 2 | **Solo maintainer, AI-assisted development** | One backend language (.NET/C#), mature toolchains, no exotic dependencies |
| 3 | **Corporate machine: 64 GB RAM, 8 GB VRAM** | Plenty of system memory; VRAM is the real constraint — manage model coexistence deliberately |
| 4 | **Privacy before automation** | Heuristics (window titles) before VLM; screenshots only in RAM unless the user explicitly attaches one |
| 5 | **English by default, German optional** | UI defaults to English (i18n-ready, German as optional string set), STT/TTS default to English (German selectable) — **STT exception (Wave 1 addendum, 2026-12-25): STT default is `auto` (engine detection), see §6.5 + §16**; VLM prompts in English (screen content is English) |

---

## 2. Context & Constraints

### User profile

- .NET developer (C#, day job), solo, building with AI assistance
- Writes/reads German; work system runs in English
- Work machine: Windows, **64 GB RAM, 8 GB VRAM**
- Corporate Microsoft 365 environment: M365 Copilot licensing and admin-consent processes apply; SmartScreen/antivirus; restricted admin rights possible

### Research findings carried over from earlier discussions

1. **M365 Copilot access:** An official path exists — the Microsoft Graph **Copilot Chat API** (`POST /beta/copilot/conversations/{id}/chat`, plus streaming via `chatOverStream`). **Decision: call Graph directly via MSAL**, no intermediary gateway.
2. **VisionPsy2 (verified, Dec 2026):** Tether AI Research / QVAC, sub-1B VLM (490M/850M) on a Qwen3.5 base, **Apache 2.0** (marketing wording "for research and education" — see Risks), **official GGUF builds with mmproj** (Q4_K_M-imat + mmproj-q8 = **~578 MB**), runs on llama.cpp / Transformers / vLLM. Benchmarks: #1 below 4B parameters (69.30 avg over 26 tasks), on par with models 5.6× larger.
3. **Libra-TTS (verified, Nov 2026):** 0.3B TTS distilled from Qwen3-TTS-12Hz-1.7B, **Apache 2.0**, 16 languages including **German**, 8 fixed voices, backends MLX/CUDA/**ONNX (CPU)**, ~1–1.5 GB weights, Python library + CLI (no official OpenAI-form server → we ship a ~50-line wrapper). Young project → pin the revision.
4. **STT:** faster-whisper **large-v3-turbo (int8)** (~0.6–1.6 GB) — the de-facto standard, solid for German (`small` is disappointing; stay with Turbo).

---

## 3. Architecture

### Process model

```
┌──────────────────────────────────────────────────────────────┐
│ Eva — ONE .NET 10 process                                    │
│                                                              │
│  Avalonia shell (MINIMAL — thin client, cross-platform)      │
│  ├── Tray icon + compact always-on-top widget                │
│  │   (counters, attachment buttons, template dropdown,       │
│  │    one-line prompt, recording toggles)                    │
│  │   → renders backend state via REST/SSE, sends commands    │
│  └── Opens the maximized view in the default browser         │
│                                                              │
│  Backend (CROSS-PLATFORM .NET 10 — all logic lives here)     │
│  ├── ASP.NET Core host: serves the Blazor UI + REST/SSE API  │
│  │   on 127.0.0.1:<port>                                     │
│  ├── Worklog pipeline (stage 0/1, segments, breaks)          │
│  ├── Capture (IScreenCaptureProvider: WGC on Windows,        │
│  │          root XGetImage on X11, portal on Wayland — two   │
│  │          implementations, one interface; window titles,   │
│  │          region-select overlay, clipboard)                │
│  ├── AudioCapture (NAudio/WASAPI mic + system-audio          │
│  │          loopback) → HTTP → sidecar                       │
│  ├── Counters service (M365 mail/Teams, JIRA, Roadmap)       │
│  ├── LlmProvider (M365Graph, GitHubCopilot, OpenAiCompat,    │
│  │          Mock)                                            │
│  ├── ActionHandlers ("ok, please do this")                   │
│  ├── Storage (Git vault + SQLite/FTS5 cache [+ sqlite-vec])  │
│  ├── Scheduler (BackgroundService + PeriodicTimer)           │
│  ├── JiraClient (REST) / WikiService (Git + Markdown)        │
│  └── ModelManager (llama-server lifecycle, model downloads)  │
└──────┬──────────────────┬──────────────────┬─────────────────┘
       │ HTTP (localhost) │ HTTP (localhost) │ HTTP (localhost)
┌──────▼───────┐ ┌────────▼────────┐ ┌───────▼─────────────────┐
│ Browser tab  │ │ llama-server    │ │ Python voice sidecar    │
│ (Blazor UI)  │ │ (llama.cpp)     │ │ (FastAPI, PyInstaller)  │
│ · TODO /     │ │ · VisionPsy2    │ │ · faster-whisper (STT)  │
│   WorkLog /  │ │   -850M Q4 +    │ │ · Libra-TTS (TTS)       │
│   Chat / Wiki│ │   mmproj        │ │ · OpenAI audio-form     │
│              │ │ · OpenAI-compat │ │   wrapper               │
│              │ │ · optional chat │ │ · stateless             │
│              │ │   LLM           │ │                         │
└──────────────┘ └─────────────────┘ └─────────────────────────┘
```

**One .NET process, two UI surfaces:** the Avalonia shell (tray + always-on-top widget) and the Blazor browser UI (maximized view) run in the same process, sharing in-process DI — no IPC between UI and services. The Avalonia shell is deliberately minimal and is a **thin client**: the backend renders state (REST/SSE), the shell displays it and sends commands — exactly the same API the browser uses.

- **Cross-platform backend, cross-platform shell:** all logic (capture, audio, worklog, LLM, storage, scheduler) is plain .NET 10 and runs unchanged on Linux. The Avalonia shell is cross-platform too (same widget code on Windows and Linux); only the platform capture/audio implementations and tray integration are OS-specific. A Linux port swaps those implementations behind their interfaces — the shell, backend, Blazor UI and sidecar stay unchanged.
- **Blazor for the maximized view:** the four tabs are a Blazor app served by the backend on localhost — written once, reused unchanged on Linux.

### Why this shape

- **Avalonia + .NET core in one process:** UI and logic are one language, one solution, one binary. No IPC between UI and services (in-process DI). Avalonia renders everything itself via Skia (no native controls), so the widget looks identical on Windows and Linux, and frameless/always-on-top/transparent windows are first-class. Tray icon: native tray on Windows, StatusNotifierItem/AppIndicator on Linux (KDE honors always-on-top via `Topmost=true` or window rules).
- **Server renders, shell displays:** the widget contains no business logic and no rendering of its own beyond layout — all state (counters, templates, recording status) comes from the backend REST/SSE API, all commands (capture, prompt, toggles) go back via REST. The same contract serves the Blazor browser UI, so widget and maximized view can never drift apart.
- **Single-binary local runtime:** `llama-server` (llama.cpp) exposes an OpenAI-compatible HTTP API for VisionPsy2 and optional local chat models. Eva spawns, binds to localhost, and controls its lifecycle.
- **Python only for voice (MVP):** faster-whisper and libra-tts have their most mature/first-party paths here. The sidecar is **stateless** (pure STT/TTS server); microphone capture lives in the .NET core (NAudio/WASAPI is first-class on Windows). The HTTP contract keeps the door open to replace the sidecar later without core changes.
- **Models are not shipped in the installer:** they are downloaded on first start (manifest + SHA256 check, cache under `%LOCALAPPDATA%\Eva\models`). An offline installer variant is available for air-gapped/firewalled machines.
- **All components run as local processes.** The app is fully functional offline except for the configured cloud providers (M365 Graph, JIRA, optionally Azure OpenAI).

---

## 4. Technology Stack

| Layer | Technology | Version/Note |
|---|---|---|
| UI (shell) | **Avalonia UI** (XAML, MVVM, Skia-rendered) — minimal: tray icon + always-on-top widget only; thin client over the backend REST/SSE API | Avalonia 11.x; CommunityToolkit.Mvvm; cross-platform (`net10.0`) — same widget code on Windows and Linux; tray via native tray (Windows) / StatusNotifierItem (Linux) |
| UI (maximized view) | **Blazor** (browser UI, served by the backend) | tabs TODO/WorkLog/Chat/Wiki; runs in the default browser on localhost; reusable unchanged on Linux |
| DI/Hosting | Microsoft.Extensions.DependencyInjection + Generic Host + ASP.NET Core (Kestrel) | inside the single .NET process; serves Blazor UI + REST/SSE API on 127.0.0.1 |
| Language/Runtime | **.NET 10** (LTS) | C# 14; backend and Avalonia shell are both cross-platform (`net10.0`) |
| Capture | Windows.Graphics.Capture (WinRT) + P/Invoke (window titles) | Win10 1903+; `EnumWindows`/`GetWindowText`/`GetForegroundWindow`; region overlay window; behind `IScreenCaptureProvider` — **two implementations, not one**: WGC on Windows, root-window `XGetImage` on X11 (implemented 2026-12-26, §6.2/§16); PipeWire ScreenCast portal on Wayland still unimplemented; no shared pixel-capture path exists (Wayland blocks it by design) |
| Text extraction | **VisionPsy2 only** (no Windows.Media.Ocr) | single OCR/VLM path on all platforms; simpler and portable |
| LLM (local) | **llama-server** (llama.cpp release binary) | VisionPsy2-850M Q4_K_M-imat + mmproj-q8 (~578 MB); optional local chat LLM |
| Embeddings (local) | **Nemotron-3-Embed-1B-Q4_K_M-GGUF** via a dedicated `llama-server` embedding process | text-only, 2048D L2-normalized vectors; fixed model/version for Wiki indexing and search |
| LLM (cloud) | **M365 Copilot Graph API** (Windows only) · **GitHub Copilot API** · **any OpenAI-compatible endpoint** | Graph API is `/beta` → see Risks; M365 unavailable on Linux → GitHub Copilot / OpenAI-compatible fallback |
| M365 auth | MSAL.NET (Microsoft.Identity.Client), delegated permissions | Windows broker or system browser, DPAPI token cache; Windows only |
| STT | **faster-whisper** large-v3-turbo (int8) | Python, in sidecar; `language="en"` default, `de` selectable |
| TTS | **Libra-TTS** (Ekam, Apache 2.0) | Python, in sidecar; 8 voices, `de` supported; pin revision |
| Voice wrapper | FastAPI + uvicorn | OpenAI audio form (`/v1/audio/speech`, `/v1/audio/transcriptions`) |
| Audio capture (.NET) | NAudio (WASAPI): microphone + system-audio loopback | backend-side; manual start/stop, level indicator in UI; behind `IAudioCaptureProvider` (Linux: PipeWire monitor source later) |
| Local index/cache | SQLite (`Microsoft.Data.Sqlite`) + **FTS5** + optional **sqlite-vec** | rebuildable from the Git vault; extension loading to be verified (fallback: BLOB + manual cosine similarity) |
| Scheduler | BackgroundService + PeriodicTimer (60 s tick); Quartz.NET later if needed | no external cron infrastructure |
| JIRA | Cloud REST v3 + API token / Server or Data Center REST v2 + Bearer PAT | Target deployment → open questions |
| Durable data | Markdown/JSON/JSONL in a separate Git data repo | Markdown + YAML frontmatter for Wiki/Todos; JSONL for append-oriented worklog/transcripts |
| Logging | Serilog (file sink, rolling) | `%LOCALAPPDATA%\Eva\logs`, no telemetry |
| Secrets | Windows Credential Manager / DPAPI (`ProtectedData`) | tokens/keys never in plaintext config |
| Installer | Inno Setup (v1) | code signing recommended |
| Python (dev/sidecar build only) | Python 3.12+ (tinyasr wheels) | PyInstaller for distribution |

---

## 5. User Interface

### 5.1 Compact widget (always on top)

Small, frameless, always-on-top window; **resizable** (the prompt text area grows with it); draggable; tray icon when closed. Dark theme by default.

**Implementation:** minimal Avalonia shell — the widget contains no business logic. **The backend renders, the shell displays:** the widget renders state from the backend API (request-type pending counts, recording state, attachment list) and sends commands (capture, prompt, actions) via REST/SSE — the same API the Blazor UI uses. The **🗖** button opens the Blazor UI (`http://127.0.0.1:<port>`) in a **dedicated, reused browser window** — Chromium app mode on Windows, with the launcher remembering and re-activating the window it opened so repeated clicks never spawn duplicates (Wave 13, user request: "always open it in the same tab"). The same Avalonia widget code runs on Windows and Linux; on Linux the tray uses StatusNotifierItem/AppIndicator and always-on-top is achieved by `Topmost=true` (KDE window rules as fallback).

```
┌──────────────────────────────────────────────────────┐
│  ✉   💬  ◆  ⎇  📕  ▦                    ◎   ✥   🗕   🗖   ✕  │  request-type icons · bullseye · move · compact · maximized · minimize
│  ● 📷 ┌───────────────────────────────────────┐ ▷  ▾ │
│  📎 +  │ Text area for prompt (grows)         │ 🎤 ⚙ │
│        └───────────────────────────────────────┘      │
└──────────────────────────────────────────────────────┘
```

- **First row — request-type icons:** one icon per request task type (✉ Mails, 💬 Teams, ◆ ToDo, ⎇ GitLab, 📕 WorkLogSubmission, ▦ ToBeDocumented, …). A **green dot** is overlaid on an icon while that type has PENDING requests (§5.6 — pointers in the workflow stages `01`/`02`/`03`). Click → Requests tab (§5.5) filtered to that type. **The full icon set renders ALWAYS — even with zero pending (the green dot is the only state signal); an empty icon row on a fresh vault is a bug, not a state (Wave 9, user feedback 2026-12-25).** The icon set is the union of the code-registered task types (`TaskTypeNames.Known`), the collector-seeder defaults and physically present `requests/<Type>/` folders; the glyph map covers every known type.
- **Top right (Wave 13 order, left→right):** ◎ **bullseye** toggle (ambient ring-buffer capture, §5.2) · ✥ **move** (press-and-drag handle relocates the whole window) · 🗕/🗗 **compact** (shrink to the icon row only, park bottom-right; 🗗 restores the full widget clamped fully into the work area) · 🗖 **maximized view** in a dedicated, reused browser window · ✕ **minimize to taskbar** (Teams-style — NOT hide-to-tray, NOT close; the tray's Quit remains the only shutdown). No red hover wash on ✕ — it shares the standard button hover.
- **Capture column:** renders as a **2×2 grid** (● 📷 / 📎 +) and the right-side controls as **▷ ▾ / 🎤 ⚙** (2×2 — row 2: mic + settings; Wave 10 added 🎤) — per the binding sketch above (Wave 9: the Wave-4 1×4/1×3 vertical stacks were a deviation from it). ● **record** — audio-only recording; on stop the clip lands in the attachment list. 📷 **screenshot** — full-screen capture → attachment list. 📎 **attachments** — count overlay; click opens a popup listing/removing the current attachments. **+** add menu — clipboard text, cached screenshots/audio, fixed prompts (§5.3).
- **Prompt text area:** multi-line, grows with the window; attachments ride along. **▷** sends the prompt to a **quick chat** (response in the flyout). **▾** opens the action dropdown (§5.2). **⚙** opens configuration (LLM provider + key, recording, worklog, …).
- **Compactness (Wave 9, user feedback 2026-12-25):** compact everywhere — root margin 8,6,8,6, buttons 28×28, popup item rows ~24 px, tighter column/hint spacing, and a smaller default window (**400×280**, min 380×240) so the always-on-top widget covers less screen. The **▾ / 📎 / + / ⚙ menus are dedicated borderless Topmost owner-child windows** (Wave 11, §16) — they stay above the widget, may extend beyond it, and use no dim veil. The ▾ menu has all nine actions in ONE column, no scrollbar, natural height independent of widget size (the scroll fallback stays ONLY for unbounded lists — 📎 attachments, cache pickers). Icons are **optically centered** in their buttons, consistent across emoji and text glyphs (no mixed-font-metric drift).
- **Wave 10 (user feedback 2026-12-25, round 2) — binding:**
  - **Resize on every edge:** edges AND corners are resize handles (~6 px hit zones inside the existing margins so no control is covered); the visible bottom-right grip was REMOVED in Wave 14 (user request) — all four corners now carry transparent 8×8 grips driving the same manual resize loop (Wave 14 bullet below).
  - **Default height hugs its content:** the window's default height is exactly what the laid-out content needs (icon row + capture grids + prompt + hint + margins — no dead space; the Wave-9 280 px default shrinks to the content height); the minimum height adjusts to the content minimum. Width keeps the Wave-9 metrics (default 400, min 380).
  - **Opens bottom-right:** every startup places the window at the **bottom-right corner** of the primary screen's work area (small margin; no position persistence — the user's literal request, recorded as a decision in §16).
  - **Drag anywhere:** pressing on ANY icon/button/empty area and dragging past a small movement threshold moves the window; ordinary clicks (including the harness's XTEST clicks) must still fire; text input keeps caret/selection semantics (the prompt area is not drag-hijacked).
  - **🎤 mic button** (right controls, row 2, left of ⚙): records from the microphone, on stop converts via STT and **appends the transcript to the prompt text area** (editable before send — the old Talk flow as a button). Collision-guarded with the ● capture recording (shared mic — honest busy state, the Phase-5 pattern).
- **Wave 13 (user requests 2027-01-02) — binding:**
  - **Startup placement is size-aware:** the bottom-right placement converts the window's DIP size to physical pixels with the screen scaling before the work-area math (the DIP/physical mix parked the window ~300 px past the right edge on the 175 % display — measured). Restore-from-compact clamps the FULL widget back into the work area.
  - **Window-control cluster** (top right, left→right ◎ ✥ 🗕/🗗 🗖 ✕): ✥ = press-and-drag move handle; 🗕 = compact mode (icon row only, parked bottom-right, still draggable, resize gated), 🗗 restores; 🗖 = maximized view in a dedicated, reused browser window (Chromium app mode + launcher-side window tracking/re-activation — Chromium's own reuse proved unreliable on the work machine's Edge); ✕ = minimize to taskbar (Teams-style; the old hide-to-tray ✕ and its dead interface member are gone).
  - **Top-left resize corner** without an icon (transparent 8×8 DIP grip): `BeginResizeDrag(NorthWest)` is a no-op on this frameless Windows window, so the corner runs an explicit capture-based resize loop (screen-space deltas, min-size clamp, SE corner pinned).
  - **Wave 14 (user requests 2027-01-02) — binding:**
    - **Four-corner resize, no visible grip:** the SE grip dot is gone; all four corners carry transparent 8×8 grips running the Wave-13 manual capture-based loop generalized per corner (NW/NE/SW/SE bounds math, min-size clamp, WORK-AREA clamp added here, scale captured at press, `PointerCaptureLost` termination); in compact mode resize stays gated and a corner drag falls through to move. **Wave-14 follow-up (same day, QA reduced gate MAJOR-1):** the in-widget popup overlay and its dim veil are RETIRED — at 118 DIP the dim Button's arrange rect collapsed to 0×0 (live visual-tree dump: no veil ever painted, dismiss never fired) and the overlay cards sized for the old 280-DIP widget no longer fit (the Prompts card's ~202-DIP content in a ~69-DIP slot); the Prompts / cache-picker / worklog-confirm cards are now dedicated owner-child Topmost windows (the Wave-11 pattern: above the widget with a flip-below fallback, closed by outside-click / Escape / toggle). The cache picker deliberately stays open on a pick (non-destructive multi-pick).
    - **Content-hugging height 400×118 (min 380×118):** the prompt area equals the 60-DIP button-cluster height at the default size (Row 1 stays a STAR row and grows when the window is enlarged); the horizontal separator above the hint strip is removed — the status strip sits directly under the prompt.
    - **Neutral send button + centered flyout ✕:** ▷ shares the `capture-btn` family style (the violet round is gone — user request) with its icon optically centered; the Quick Chat flyout's ✕ is a vector `Path` centered on both axes (the text glyph's ink is asymmetric inside its em box — box-centering alone left a visible offset).

### 5.2 Capture, attachments and actions

**Attachment list (RAM-only):** captured and added items — recorded audio, screenshots, clipboard text, ring-cache picks — form the **attachment list** of the current prompt session. The list lives **only in RAM** until an action consumes it or explicitly persists one item (e.g. "Add to Todo list" persists the screenshot as a todo attachment); otherwise it is dropped after send. The 📎 button shows a **count overlay**; clicking it opens a popup that lists the attachments (remove individually).

**Capture controls:**

| Control | Behavior |
|---|---|
| **● Record** | Start/stop microphone recording. On stop, the recording is added to the attachment list as an audio attachment (transcribed via STT on demand or when an action needs text). No automatic todo extraction from recordings. |
| **📷 Screenshot** | Full-screen capture in the backend at **native screen resolution** (DPI-aware; user-facing captures are never downscaled — §16) → added to the attachment list. |
| **◎ Bullseye (toggle)** | Ambient capture: microphone audio into a **10-minute ring buffer** and a screenshot **every 10 seconds** into a screenshot ring buffer. Both caches are RAM-only and evict by age (oldest dropped first). While active: widget + tray recording indicator. |
| **+ Add** | Menu: *Text from clipboard* · *✂ Partial screenshot* (region-select overlay — one window per screen, drag a rectangle, Esc/right-click cancels; the backend crops the region at native resolution → attachment list; all Eva windows stay hidden until the crop completes, §16) · *Screenshots from cache (ring buffer)* · *Audio from cache (ring buffer)* · *Prompts* — the fixed prompt list (§5.3). |

All capture and audio recording happens **in the .NET backend**, not in the browser — the widget and the Blazor UI are thin clients that trigger and display results. This keeps the capture path identical on Windows and (after swapping the platform implementation) on Linux.

**Prompt actions (▾ dropdown):**

| Action | Behavior |
|---|---|
| **Send to new chat** | Prompt + attachments go to a new conversation; the Chats tab opens/refreshes. |
| **Quick chat (▷)** | Prompt + attachments go to the quick chat; the response is shown in the widget flyout. |
| **Add to Todo list** | Creates a todo request (§5.5/§6.10 task type `ToDo`) from prompt + attachments; a screenshot attachment is persisted with the todo, audio is transcribed. |
| **Add to worklog** | Appends a manual worklog entry (§6.1). |
| **Refine with AI** | Rewrites the prompt text via the LLM; the result is editable before send. |
| **Speech to text** | Transcribes the attached audio file(s) via STT and **appends the transcript to the prompt text area** (editable before send). RAM-only — transcription never persists the audio (§6.1). Honest hint when no audio attachment is present. (Wave 10) |
| **Read aloud DE / EN** | TTS speaks the prompt text (or selection) in German or English — streaming, sentence-by-sentence (§6.5). |
| **Pick from cache** | Popup to pick audio/screenshots from the bullseye ring caches into the attachment list. |

### 5.3 Prompt list (fixed — the template system is removed)

The template system (editable dropdown, CRUD, vault `templates/` store — earlier §5.3) is **removed** by the 2026-12-25 change request. Its flows are re-pointed: **Read aloud** is a ▾ action (DE/EN); **wiki drafts** come from the chat draft flow + proposer skill (§6.10); **screenshot → todo** is the *Add to Todo list* action on a screenshot attachment; **VLM text extraction** runs through the chat/vision path. In its place, the **+** menu offers this **fixed prompt list** (inserted into the prompt area; the user edits before send):

1. Translate from German to English
2. Translate from English to German
3. Please explain …
4. Provide more detail to …
5. Please help me to fix the attached error
6. Please summarize

### 5.4 Recording model

The old toggles (**⏺ Rec 60s** screen recording and **🎙 Audio→TODO** continuous capture) are **removed** by the 2026-12-25 change request:

- **● Record** records audio only; on stop the clip becomes an attachment (§5.2) and the user chooses the action (e.g. add to the Todo list).
- **◎ Bullseye** keeps the rolling 10-minute audio ring buffer + screenshots every 10 s; nothing is persisted unless the user picks a cached item into the attachment list and acts on it.
- **Worklog time tracking is always-on and interaction-based** (§6.1) — it no longer depends on a recording toggle.

Visible recording indicators in widget + tray while record or bullseye is active (mic-in-use is also shown by the OS). The system-audio loopback opt-in (§6.2) applies to record/bullseye capture when enabled.

### 5.5 Maximized view — Blazor browser UI

Opened via the **□** button, which opens `http://127.0.0.1:<port>` in the default browser. Implemented as a **Blazor app served by the .NET backend** — the same UI runs unchanged on Linux. **There is no app title in the header** (removed by the 2026-12-25 change request). Remembers the last tab (localStorage); the browser tab can be pinned/bookmarked like a normal window. All data flows through the backend REST/SSE API (streaming chat responses via SSE); the backend pushes state changes (pending counts, recording state, new requests) to open browser tabs.

**Tabs, in this order: Requests · Chats · Wiki · WorkLog.** There is **no dedicated Todo tab** — todos live in the Requests tab as task type `ToDo` alongside the other request types.

**Tab 1 — Requests (ReviewApp)**
- One **subtab per task type**, each labelled with its pending count (**NN** = number of pointer files in that type's workflow stages `01-Requests`/`02-AiActionProposals`/`03-ApprovedActions`, §5.6): **ToDo NN · E-Mails NN · Teams NN · Jira NN · GitLab NN · ToBeDocumented NN · WorkLogSubmissions NN** (plus **WikiDraft** for AI-generated wiki drafts — kept as its own subtab so nothing is hidden).
- **Jira subtab — saved JQL views:** open Veracode tickets · unassigned MP tickets · sprint tickets without Epic · unresolved blocker tickets (each view is a configured JQL query; adapter lands with the JIRA wave, §14). **GitLab subtab — saved views:** old unmerged merge requests · old unmerged branches. Both render as client-side filter **chips** over the overview list (Wave 7b, kept by Wave 12).
- Until an adapter is configured, its subtab renders an honest **"not configured"** state (no fake data).
- **Shared request workspace (Wave 12, supersedes the Wave 5b horizontal split):** every subtab is ONE workspace with two levels of tabs:
  - **Overview tab (always first):** All / **Pending** (default) / Done filter — Pending = `requested | proposed | approved | failed`, Done = `completed | rejected`; scrollable list, paginated at 100 records (`GET /api/requests/page`); single-click selects, **double-click opens a detail tab**.
  - **Dynamic detail tabs:** one per opened request (composite key taskType + id; label = subject with id fallback; close button; the active tab is remembered per task type). Open tabs survive top-level tab switches within the browser session (the panels stay mounted); reload persistence is NOT required and no request content is stored in localStorage.
- **Detail workspace:** a header (subject, task type, status, priority, created/updated, source kind/reference, participants) followed by **exactly five tabs**:
  - **Metadata** — read-only `metadata.json`.
  - **Request** — sanitized Markdown rendering + **attachment cards** (name, type, size, skipped/placeholder state, download via `GET /api/requests/{taskType}/{id}/attachments/{attachmentId}` — path-guarded, never absolute vault paths).
  - **Proposal** — read-only `proposal.md`: the **immutable original AI proposal** (machine-readable action block = the proposal-time action list).
  - **Actions** — one vertically stacked card per action: checkbox (**persisted** `selected:` frontmatter, default true), skill dropdown (populated only from applicable machine-readable skill definitions, `GET /api/skills?taskType=`), **typed fields** validated against the skill's field schema, add/remove action affordances (post-approval changes rejected; removed actions keep their audit record). **One approve button** approves the selected actions — unselected proposed actions flip to `rejected` in the SAME transition (§6.10 semantics, hinted before the click). Unselected cards render muted/disabled. Request-level **reject** (two-step) and **retry** (failed requests) live here too.
  - **Logs** — read-only append-only `log.jsonl` trail.
- Action editing (refine) extends to **skill changes** (the dropdown changes the skill of a proposed action; id/file slot stay stable) and typed field sets serialized into the existing YAML payload; `proposal.md` is never modified by edits/adds/removes. On approval the **final accepted action set** is snapshotted append-only to `accepted-actions.jsonl` (decision record for future learning — never used to train or call a model in this wave).
- **ToDo subtab:** the SAME workspace for task type `ToDo` (todos ARE ToDo requests, Wave 5a) plus the ToDo toolbar: quick-add (creates a `ToDo` request via the existing facade), optional project/source filters, and todo status (open/done)/due/project editing through the request detail contract (the `todo` metadata extension projection). Direct **"Do it" is removed from the overview** — actions are reviewed and approved in the shared Actions tab; the direct-execution seam (§16 Wave 5a) stays for the chat confirmation and the reminder sweep.
- **Fresh-vault seeding (Wave 12):** a freshly created vault contains exactly TWO demo requests per known UI task type (one pending, one done, clearly marked as test/demo, valid subject/body/proposal/actions/log) so every request-type UI state is exercisable immediately; idempotent via a vault-level marker, never touches an existing vault; config `requests:seedDemoRequests` (default on).

**Tab 2 — Chats**
- Sidebar: list of all previous conversations (title, date, provider icon); **search box** across full chat history (FTS5 over messages, including attachment metadata).
- Thread view: streaming responses, attribution links (M365), attachment references, "ok, please do this" confirmations for action proposals. The widget's fixed prompt list (§5.3) replaces the old template picker.
- Conversations persist in the Git vault; the SQLite index provides history/search.

**Tab 3 — Wiki**
- Accepted knowledge entries are Markdown + YAML frontmatter (title, tags, created, source chat/todo/screenshot), stored in the configured Git data vault.
- AI-generated entries (chat draft turns) enter the **request pipeline** (§6.10) as a `WikiDraft` request proposing the `wiki.create_entry` skill; the Requests tab is their review surface. Until approved, they are excluded from search, embeddings and chat context.
- Manual entries may be saved directly to the accepted Wiki; AI-generated entries must pass through the pipeline.
- Search: FTS5 + embedding similarity (BLOB + manual cosine, §16).
- Entries can be toggled as **chat context** (grounding) — used as `additionalContext` for M365 Copilot calls and as system context for local/cloud LLM calls.

**Tab 4 — WorkLog**
- Timeline of worklog entries (§6.1 — interaction-based time tracking): date/time, kind (interaction / inactivity / idle capture / manual), project, task/activity, source, confidence (idle captures), **optional Jira ticket number** per entry (used for Tempo submission, §6.10).
- Day/week grouping, filters, export (Markdown/CSV), edit; entries with a Jira ticket feed the daily `WorkLogSubmission` request.

### 5.6 Request-type icons & pending counts

**Policy (Phase 10, §6.10; count definition superseded §16, 2027-01-01): every request-type icon shows the type's PENDING count — the number of pointer files in the task type's workflow stages `01-Requests` + `02-AiActionProposals` + `03-ApprovedActions`.** The collector adapters fill the pipeline; the icon counts the pending work (quarantine subfolders excluded; terminal requests carry no pointer, so the pointer sum IS the pending count). One number, one source of truth.

- **Green dot overlay:** an icon carries a green dot while its pending count is ≥ 1; no count number is rendered in the widget (the dot is the signal; the Requests subtab shows NN).
- **Click →** Requests tab (§5.5 Tab 1), subtab filtered to that type.

| Icon | Task type | Filled by adapter |
|---|---|---|
| ✉ | `Mails` | `graph` (inbox messages, per item) |
| 💬 | `Teams` | `graph` (unread chats, per item) |
| ◆ | `ToDo` | manual quick-add, voice extraction, actions |
| 🎫 / ▦ | `JiraTickets`, `RoadmapReady`, `ToBeDocumented` | `jira` (configurable JQL) / manual — adapter lands with the JIRA wave |
| ⎇ | `GitLab` | `gitlab` (MRs/branches) — adapter lands with the GitLab wave |
| 📕 | `WorkLogSubmission` | built-in daily worklog collector (§6.10) |

Pending counts are derived from the vault (pointer files), cached in SQLite, and refreshed with every pipeline transition (SSE `request-updated`). A failing adapter degrades gracefully: the last known pending count stays with a stale indicator while the rest of the pipeline keeps running.

---

## 6. Components

### 6.1 Worklog pipeline (interaction-based time tracking)

The worklog is **always-on** (no recording toggle, §5.4) and tracks the user's time through **every interaction with the app**. The old 60 s screen-recording tick and the segment/break toggle model are **replaced** by this model (2026-12-25 change request).

**Entry kinds:**

| Kind | Trigger |
|---|---|
| `interaction` | Every user interaction with Eva: prompts sent (quick chat / new chat), actions approved/rejected/refined, todo/wiki/worklog edits, captures (record stop, screenshot), voice commands, settings changes. Logged as timestamp + kind + short description (+ project via the rule engine when unambiguous). |
| `inactivity` | System idle detected (§6.2 idle sources): an inactivity period is logged with start/end timestamps. |
| `idle-capture` | User is **active at OS level but has not interacted with the app for 10 minutes** (configurable): Eva takes a screenshot and creates a worklog entry from it — stage-1 VLM classification when available (schema below), otherwise a metadata-only entry (window title/process + timestamp). |
| `manual` | "Add to worklog" action (§5.2) — user-written entry. |

**Idle-capture screenshots — retention (binding):** screenshots created for `idle-capture` entries are stored **outside the vault** (Eva data dir, `worklog-captures/`, never committed to Git) and **deleted after 5 days** by a startup + daily prune. This is the single exception to the RAM-only snapshot rule and supersedes it for this feature only (§16). All other captures stay RAM-only per the privacy rules below.

**Jira ticket field:** every worklog entry may carry an **optional Jira ticket number** (editable in the WorkLog tab). It is the anchor for Jira Tempo worklog submission: the daily `WorkLogSubmission` request (§6.10) groups the day's entries, and approved `action-01` submits them to Tempo per ticket.

**Capture mechanics (unchanged building blocks):**

```
Stage 0 (~5 ms, free):    foreground window title + process name
                          → rule engine (config-based patterns, e.g. regex per project)
Stage 1 (~1–4 s):         snapshot → NATIVE resolution (downscaling to ~1024 px
                          long edge is opt-in via `vision:maxLongEdge` > 0 —
                          2026-12-26 user directive, §16)
                          → llama-server (VisionPsy2) with prompt + JSON schema
                          → entry with confidence value
```

Stage 0 remains the context source while the app is in use (interactions inherit the foreground project); stage 1 runs only for `idle-capture` entries (and on-demand vision requests). Dedupe: consecutive identical contexts do not create duplicate entries — the span is extended instead. Entries are written to the Git vault, indexed in SQLite, shown in the WorkLog tab, and exported on demand.

**VLM response schema (stage 1):**

```json
{
  "project": "string | null",
  "task": "string | null",
  "activity": "coding | meeting | writing | email | browsing | design | other",
  "confidence": 0.0,
  "summary": "short description in English"
}
```

**Privacy rules (binding):**
- Snapshots exist only in RAM for classification — **except** `idle-capture` screenshots, which follow the 5-day retention above (stored outside the vault, pruned, never committed).
- Persisted: timestamp, entry kind, window title, process name, classification result, confidence, optional Jira ticket number.

### 6.2 Capture

All capture runs **in the .NET backend** (not in the browser), behind platform interfaces so a Linux port only swaps implementations.

**Decision (binding): screen capture uses Windows.Graphics.Capture (WGC) on Windows and the PipeWire ScreenCast portal on Linux — two separate implementations behind the same `IScreenCaptureProvider` interface, not one shared implementation.** There is no cross-platform pixel-capture path: Wayland blocks global framebuffer access by design (a transparent overlay can only ever show its own pixels), so the capture layer is inherently per-platform. The interface, the region-select overlay, the downscale step and all consumers are shared; only the pixel source differs.

- **Windows implementation — Windows.Graphics.Capture** (WinRT): per-monitor DPI aware, faster than BitBlt, works with DWM composition; per-window/per-monitor/region targeting without admin rights.
- **Linux implementation — two paths behind the same interface:** on **X11** sessions a direct root-window `XGetImage` grab (implemented 2026-12-26; no consent needed; per-window capture = root grab + crop to the window's absolute rectangle, so occluded pixels show whatever is on top; monitor targeting via RandR with a full-virtual-desktop fallback when RandR is unavailable). On **Wayland** sessions the PipeWire ScreenCast portal (xdg-desktop-portal) is the only safe path — continuous-capture stream, one user consent per session, then unlimited snapshots (the interactive `org.freedesktop.portal.Screenshot` portal requires a consent dialog per grab and is unusable for background capture) — and is still unimplemented. Session type is detected at startup (`XDG_SESSION_TYPE`).
- **Degraded mode (Wayland without portal support):** stage 0 window info is unavailable (Wayland blocks global window enumeration by design) and stage 1 is skipped; the worklog records nothing until capture becomes available. KDE's KWin D-Bus APIs are a possible KDE-only shortcut, not a supported path.
- **Region select:** transparent fullscreen overlay window (Avalonia shell) for the drag rectangle — shared code on all platforms; the backend performs the capture and crop from a single grab.
- **Window titles/process:** P/Invoke on `user32.dll` (`GetForegroundWindow`, `GetWindowText`, `GetWindowThreadProcessId`, `EnumWindows`) — no heavy dependencies. (Linux/X11: X11 APIs; Wayland: blocked by design → stage 0 degrades to stage 1 there.)
- **Clipboard:** `Clipboard.GetText` with format fallbacks; optional restore-after-send.
- **Audio:** NAudio/WASAPI microphone capture **and** system-audio loopback capture (default render device), both in the backend; WAV chunks sent to the sidecar via HTTP. (`IAudioCaptureProvider`; Linux: PipeWire monitor source / `pw-record` later.)

### 6.3 LLM providers

Four implementations, selected by configuration (and platform):

| Provider | Base URL | Purpose | Platform |
|---|---|---|---|
| `M365GraphProvider` | graph.microsoft.com (beta) | M365 Copilot knowledge (§6.4) — conversation semantics, not stateless OpenAI form | **Windows only** (MSAL + corporate tenant) |
| `GitHubCopilotProvider` | GitHub Copilot via the official Copilot SDK + installed Copilot CLI | cloud chat via the user's GitHub Copilot subscription | Windows + Linux |
| `OpenAiCompatProvider` | any OpenAI-compatible `/v1` endpoint (e.g., `http://127.0.0.1:8080/v1`, llama-server, Azure OpenAI, OpenRouter) | generic cloud/local chat; also the vision path for VisionPsy2 via llama-server | Windows + Linux |
| `LocalModelLlmProvider` (`local-model`) | Eva's own ModelManager-hosted llama-server (dynamic loopback port + per-run API key) | local chat + vision LLM (built-in catalog model `gemma4-e4b-it`, Gemma 4 E4B-it Q4_K_M + mmproj-F16); endpoint/key resolved per request, thinking disabled by default (`chat_template_kwargs.enable_thinking=false`), image content parts ride RAM-only to the LLM as **image part(s) first, then the text part** (Gemma 4 multimodal input-order convention) | Windows + Linux |
| `MockProvider` | — | canned responses for tests and UI development without models | all |

- **Default selection:** Windows → M365 Copilot if signed in, else GitHub Copilot; Linux → GitHub Copilot or the configured OpenAI-compatible endpoint.
- **Selection:** `llm:provider` = `mock` (default, §13) · `openai-compat` · `local-model` · `m365-graph` · `github-copilot` · `auto` (M365 Copilot if enabled and already signed in at startup, else GitHub Copilot if a client id and a secure token store exist, else OpenAI-compatible, else local-model if `llm:localModel:modelId` is set, else mock). `llm:localModel` config: `modelId` (default `gemma4-e4b-it`), `temperature`, `maxTokens`, `topP`, `topK` (Gemma 4 model card: 1.0 / 0.95 / 64), `enableThinking` (default false), `timeoutSeconds` (default 300).
- **GitHub Copilot setup (Windows):** install the Copilot CLI (a real `copilot.exe`, SDK protocol 4, verified with 1.0.126; not bundled or downloaded by Eva). GitHub → Settings → Developer settings → OAuth Apps → New OAuth App (or under the organisation's settings); name `Eva`, homepage and callback `http://127.0.0.1:5080` (callback unused), tick **Enable Device Flow**, copy the **Client ID** (no secret). Organisations may require an owner to approve the app. Put `{"llm":{"provider":"github-copilot","githubCopilot":{"clientId":"…"}}}` into `%APPDATA%\Eva\config.json`, restart Eva, press *Sign in* in the maximized view and enter the code on github.com. Tokens go to Credential Manager (`Eva/llm/githubCopilot/tokens`). The CLI's own `copilot login` is **not** reused (§16). Optional: `model`, `cliPath`, `scope` (default `read:user`), `idleTimeoutSeconds` (120), `backgroundCalls`.
- **What leaves the machine:** chat turns. Eva's own background calls (voice-todo extraction, todo proposals, wiki drafts) go to Copilot **only** with `llm:githubCopilot:backgroundCalls=true` (default `false`; proposals and drafts then use the deterministic fallback, transcripts stay unextracted). Images are refused.
- **API:** `GET /api/llm/status`, `POST /api/llm/github/signin` (returns user code + URL), `POST /api/llm/github/signout`.
- **Chat web search:** Disabled by default. When the selected provider reports `supportsWebSearch`, the Chats composer names the destination and lets the user enable search for the next text message. Search turns require the per-run credential held by the server-side Chats client; plain chat callers do not need it. On Windows, only GitHub Copilot search is supported; on Linux, Tavily is available only with the configured private loopback OpenAI-compatible endpoint. Both modes use an installed Copilot CLI, and neither falls back to another search provider. See §16 for setup and limits.
- **Search transport checks:** Windows search currently requires the qualified CLI build `1.0.130-12`; other CLI builds remain usable for plain chat. Linux search forwards completions through a per-turn authenticated loopback relay to the configured numeric loopback model address (such as `127.0.0.1`); the relay does not follow redirects or use a proxy.
- **Chat Fetch URL:** Independently configured and disabled by default. When `GET /api/llm/status` reports `supportsWebFetch`, sending an eligible text message with one distinct explicit HTTP(S) URL authorizes that starting URL and bounded follow-up GETs on the same origin for that turn, without a separate confirmation. The Chats composer sends the matching URL as nullable `webFetchUrl` on `POST /api/chat/stream`, using the same per-run server-side credential as search. The backend requires an exact match against the URL extracted from the current message, not chat history. Explicitly armed search takes precedence in the composer; the API rejects turns requesting both. The installed Copilot CLI runs the tool loop, but Eva performs HTTP GET via its `eva_web_fetch` SDK tool. See §9 and §16.
- **Vision** (stage-1 classification, on-demand screenshot text extraction) always goes through `OpenAiCompatProvider` pointed at the local llama-server (VisionPsy2) — identical on both platforms. **Chat images** are answered by VisionPsy2 only when `vision:useLocalVisionOnly=true`; with the default `vision:useLocalVisionOnly=false` they ride to the configured LLM provider (e.g. `local-model` → Gemma 4 E4B-it). `vision:backgroundEnabled=true` keeps VisionPsy2 available for background classification (worklog stage 1, idle capture) while chat images still go to the LLM.

### 6.4 M365 Copilot (direct via Graph) — experimental

- **API:** `POST https://graph.microsoft.com/beta/copilot/conversations`, then `.../{id}/chatOverStream` (SSE). One Graph conversation per request; system context and earlier turns travel as `additionalContext`. Citations are appended to chat answers as a source list. Web grounding is off unless `m365:webGrounding=true`. No tools, no images.
- **Constraints:** `/beta` (Microsoft: not supported for production), `max_tokens`/temperature ignored, model is Microsoft's choice, M365 Copilot licence per user required.
- **Auth:** MSAL public client, delegated only; Windows broker (WAM) preferred, else system browser; token cache DPAPI-encrypted in Eva's data directory (`m365.tokens.bin`), no plaintext fallback, so Windows only (Linux builds, reports "unsupported"). Packages (all MIT): `Microsoft.Identity.Client`, `.Broker`, `.Extensions.Msal` 4.94.0.
- **Config** (all default off / empty): `m365:enabled`, `tenantId`, `clientId`, `broker` (true), `features:chat` (false; must be set for the seven chat permissions, also with `auto`), `features:mailCounter` (true), `features:teamsCounter` (true), `features:mailDraft` (false), `backgroundPolling` (false: counters are not queried), `backgroundCalls` (false: proposals, voice extraction and wiki drafts are not sent to Copilot), `webGrounding` (false).
- **Delegated permissions** (only those of enabled features are requested): chat — `Sites.Read.All`, `Mail.Read`, `People.Read.All`, `OnlineMeetingTranscript.Read.All`, `Chat.Read`, `ChannelMessage.Read.All`, `ExternalItem.Read.All` (all seven are required by the API); mail counter `Mail.ReadBasic`; Teams counter `Chat.Read`; mail draft `Mail.ReadWrite`. No application permissions, no `Mail.Send`, no Teams write permission.
- **App registration (for IT):**
  1. Entra admin center → App registrations → New registration: name `Eva`, *Accounts in this organizational directory only*.
  2. Authentication → Add a platform → *Mobile and desktop applications* → redirect URIs `http://localhost` and `ms-appx-web://microsoft.aad.brokerplugin/{Application (client) ID}`. No client secret, no certificate; "Allow public client flows" stays **No**.
  3. API permissions → Microsoft Graph → *Delegated*: the permissions above for the wanted features (plus `openid`, `profile`, `offline_access`) → **Grant admin consent**.
  4. Optional: Enterprise applications → Eva → Properties → *Assignment required* = Yes, assign the user.
  5. Hand over *Directory (tenant) ID* and *Application (client) ID*: `{"m365":{"enabled":true,"tenantId":"…","clientId":"…"}}` in `%APPDATA%\Eva\config.json`, restart, press *Sign in* in the maximized view.
- **State:** `GET /api/m365/status`, `POST /api/m365/signin|signout`; the UI shows not supported / not configured / signed out / consent required.

### 6.5 Voice

**Capture (.NET backend):** NAudio/WASAPI microphone capture (plus optional system-audio loopback, §5.4). Sessions: ● record (manual start/stop → attachment), ◎ bullseye rolling ring buffer (10 min), on-demand transcription of audio attachments. WAV sent to the sidecar via HTTP. Behind `IAudioCaptureProvider` so the Linux port swaps in PipeWire capture without core changes.

**TinyASR engine, live streaming and the shared voice language (2026-12-31):** `EVA_STT_ENGINE = tinyasr | nemotron | whisper`, default **tinyasr** (CPU only, ~46 MB RAM per loaded pack, no VRAM, batch RTF ~0.02, models downloaded on first use into the platformdirs cache, override `EVA_STT_CACHE_DIR`, `EVA_STT_OFFLINE=1` forbids downloads). tinyasr recognises ONE concrete language per request (no `auto`; `auto` -> honest 400, the backend maps `auto` to the shared language): `de` -> pack `fr-de`, `en` -> `en-es-it-pt`. **Live streaming contract:** `WS /v1/audio/transcriptions/stream` (loopback, browser `Origin` rejected). Client: text `{"type":"start","language":"de","sample_rate":16000}`, then binary frames of raw 16 kHz mono s16le PCM (~160-320 ms, server slices at 1 s), then text `{"type":"finish"}`. Server JSON messages: `ready`, `partial` `{committed, draft}` (draft REPLACES the old one), `commit` `{committed, draft:""}`, `final` `{text, language, duration_s}`, `error` `{code, message}` (`streaming_unsupported` for nemotron/whisper -> client uses the batch endpoint). `/health` and `/v1/models` report `streaming`. Backend: `voice:stt:streaming` (default on) relays mic blocks (`MicrophoneCaptureOptions.PcmBlockSink`, RAM only) while recording; live text via `GET /api/voice/state` (`liveCommitted`, `liveDraft`, `liveVersion`) and SSE `voice-partial`; stop = `finish` -> `final`; any failure or <90 % relayed audio -> batch upload of the buffered WAV. **Shared language:** `voice:language` (`en|de`, default **`en`**; runtime key `voiceLanguage` via `PUT /api/settings`, widget settings popup English/Deutsch) feeds STT and TTS when a request names none (explicit per-request values win). **Voice rule (simple):** an explicit request voice wins, else the user's runtime setting `voiceName` (widget settings popup; any of the 8 Libra voices, e.g. Nina or the German Omar; blank = unset), else `voice:sidecar:defaultVoice`, else `nina` - the voice never changes implicitly with the language. It is independent of the UI language (§10, config `language`).

**Sidecar (Python, stateless):**

| Endpoint | Form | Purpose |
|---|---|---|
| `GET /health` | JSON | liveness + loaded models |
| `GET /v1/models` | JSON | available voices/capabilities |
| `POST /v1/audio/transcriptions` | multipart: `file`, `language` (default `en`, `de` or `auto` selectable) | STT via the configured engine (nemotron default \| whisper fallback; device/compute_type per config below) → `{text, language, duration_s}` — with `language=auto` the response reports the DETECTED language |
| `POST /v1/audio/speech` | JSON: `{input, voice, language, speed}` → audio stream | TTS via Libra-TTS, 24 kHz mono — **streaming**: the response is chunked into ≥320 ms audio blocks (§ below) |

- **STT device (GPU support, 2026-12-25 change request):** `voice:stt:device` = `auto | cuda | cpu` and `voice:stt:computeType` (default `int8` on cpu, `float16` on cuda). `auto` probes for CUDA + available VRAM and picks `cuda` when usable, else `cpu`. The Linux dev machine keeps `cpu` by default (the GPU belongs to Strata, §8); the Windows work machine may run cuda. `/health` reports the active device so the UI/logs stay honest.
- **STT engine (Wave 1, 2026-12-25):** `voice:stt:engine` = `nemotron` (default) | `whisper` (fallback), forwarded to the sidecar as `EVA_STT_ENGINE`. Nemotron = NVIDIA Nemotron 3.5 ASR streaming 0.6B via a community fp16 ONNX export (weights NVIDIA OpenMDW-1.1, engine code Apache-2.0, pinned HF revision, ~1.3 GB) — **CPU-only by design** (§8: the dev-box GPU belongs to Strata; the sidecar always forces `CPUExecutionProvider`), ~3.8× realtime, built-in language-ID prompt (`auto` → detected `<xx-XX>` tag → normalized contract code). faster-whisper large-v3-turbo stays the fallback (`language=auto` → native detection). The engine is selected at sidecar startup; `/v1/models` reports the active engine.
- **STT default language (Wave 1 addendum, 2026-12-25):** `voice:stt:defaultLanguage` = `auto` (default) | `en` | `de` — used whenever a request carries no explicit language (Talk without a per-recording pick, uploads, attachment transcription, Audio→TODO). With `auto` the engine detects the language and the sidecar response reports the DETECTED code (response keeps `auto` when detection emits no tag — honest, never invented). TTS is untouched: it always voices a concrete language (`voice:sidecar:defaultLanguage`, `en`/`de`). Measured caveat: Nemotron's `<xx-XX>` tag is emitted sporadically on SHORT utterances (probe: 2/7 short samples; ≥2-sentence utterances detect reliably; whisper's native detection is reliable for both languages) — use the whisper engine when reliable detection is required.
- **TTS streaming (2026-12-25 change request, frame-level since Wave 3):** `POST /v1/audio/speech` with header `X-Eva-Stream: 1` streams the utterance as **complete WAV chunks of ≥320 ms audio** (4 frames @ 12.5 frames/s) — generated block-by-block while later frames are still being synthesized (`libra_stream.py` re-runs the pinned LibraTTS generate+decode loop with an online `end_run_on`-equivalent trim; the wire protocol — RIFF-framed chunks — is unchanged). Clients (`AudioPlaybackService` → continuous single-`pw-cat` player) start playback on the first chunk and keep a configurable cushion (`voice:sidecar:playbackPrebufferMs`, default 750 ms — with 320 ms blocks the cushion now genuinely gates the first flush; the earlier per-sentence chunks exceeded it, making it a no-op). Sentence splitting remains for the non-streaming path and for the frontend's utterance boundaries. **Known limitation (measured, user-accepted 2026-12-25):** at Libra-TTS fp32 CPU RTF ≈ 0.91–1.0 the synthesis cannot build a growing cushion, so each utterance transition (prompt build + encode + first frame, ~0.9 s) still surfaces as a short gap — measured: first audio ~2.9 s → ~1.0 s, worst gap 3.97 s → 0.94 s, total silence 8.7 s → 5.46 s on the 7-sentence DE reference text. A true gap-free read would need per-utterance lookahead (synthesizing utterance N+1 while N plays); deferred (RTF headroom ≈ 2 % caps the gain).

- **Lifecycle:** .NET starts the sidecar exe on first voice use, stops it after ~5 min idle. The sidecar loads models lazily on first request (with 64 GB RAM it may also keep them resident — configurable).
- **Voices/language:** default English voice (`nina`); German (`de`) selectable with a matching voice (e.g., `omar` — Libra-TTS ships per-voice language samples; `nina` stays the English default). **TTS default LANGUAGE is `de`** (Wave-4 decision, 2026-12-25 — §16): user-verified that DE conditioning pronounces English text correctly while EN conditioning degrades German text to unnatural German; `en` remains a per-request manual override. Unlike STT there is NO `auto` for TTS — the library's `lang="auto"` is script-based ("Latin script = English") and would read German as English (§16 row "TTS default language de").
- **TODO extraction:** voice-sourced todos arrive as `ToDo` requests (§5.5/§6.10): an audio attachment (or a transcript the user acts on) is transcribed and proposed as a todo request with source `voice`.
- **Replaceability:** the sidecar is stateless and speaks HTTP; a future .NET implementation can replace it without core changes.

### 6.6 Model manager & llama-server lifecycle

- **Model directory:** `%LOCALAPPDATA%\Eva\models\<model>\` with `manifest.json` (URL, SHA256, size). Download with progress in the UI; hash verification; resume on abort.
- **llama-server start (spawned by .NET):**

```powershell
llama-server.exe `
  -m  "$env:LOCALAPPDATA\Eva\models\VisionPsy2-850M\VisionPsy2-850M-q4_k_m-imat.gguf" `
  --mmproj "$env:LOCALAPPDATA\Eva\models\VisionPsy2-850M\mmproj-VisionPsy2-850M-q8.gguf" `
  --host 127.0.0.1 --port <dynamic-free> `
  -c 8192 -ngl <auto> `
  --api-key <random-local>
```

- **GPU policy per platform:** on the Windows target, `-ngl <auto>` offloads as far as the 8 GB VRAM budget allows; on the Linux dev machine the GPU is occupied by the user-managed Strata server, so Eva starts its runtimes **CPU-only** (`-ngl 0`) — see the §8 Linux-dev-machine note. `models:ngl` accepts `auto` (`-1`, the `-ngl` flag is omitted so llama-server `--fit` chooses the offload) or an integer. A manifest's own `ngl` overrides the shared setting per model: VisionPsy2 and Nemotron-3-Embed are pinned `0` so a GPU-enabled chat LLM does not drag them into VRAM on the 8 GB laptop; `gemma4-e4b-it` leaves `ngl` unset (inherits `models:ngl`).
- **Lifecycle policy (adjusted for 8 GB VRAM):** VisionPsy2 stays **resident by default** (avoids the 2–5 s cold start on every 60 s tick; ~1.5–2 GB VRAM). An optional local chat LLM loads on demand and is evicted after idle when VRAM headroom is needed. One llama-server process holds one model: ModelManager manages one process + dynamic port + per-run API key per catalog entry, all resident while the app runs by default.
- **Gemma 4 E4B-it (`gemma4-e4b-it`, built-in catalog entry):** `unsloth/gemma-4-E4B-it-GGUF` pinned revision, `gemma-4-E4B-it-Q4_K_M.gguf` (4,977,171,584 bytes, SHA-256 `85a896a047553e842f25297ee5b031d64ff30147d9c4af17b1e4b394cd1fab87`) + `mmproj-F16.gguf` (990,372,672 bytes, SHA-256 `ddf46c21d7078e95338cfc22306b19b276a29a5ad089023449dd54d4b6170a51`). Spawn flags: `--mmproj`, `-c 16384` (8 GB laptop-safe start), `--flash-attn on`, `--cache-type-k q8_0`, `--cache-type-v q8_0`, `--jinja`, `--api-key-file <0600 temp>`. Image budget stays llama-server's default capped 280 tokens (step-down order 280→140→70 / ctx 16384→8192 if OOM on 8 GB, AddGemmaE4B.md). Gemma 4 thinking is off by default per request (`chat_template_kwargs {"enable_thinking": false}`); any `reasoning_content` frames are ignored by the stream/complete parsers.
- **Dedicated embedding runtime:** Nemotron-3-Embed-1B-Q4_K_M-GGUF runs in a separate `llama-server` process with a dynamic local port and API key. It is a text-only embedding model; it does not replace VisionPsy2 or any chat LLM. The embedding server defaults to CPU inference to preserve the 8 GB VRAM budget, may stay resident, and its model/version is fixed for the lifetime of the SQLite index. GPU offload remains optional and must be measured against the coexistence policy.
- **Local security:** bind to 127.0.0.1 only, dynamic port, API-key header against foreign local processes.
- **VisionPsy2-490M** (~360 MB) selectable as a speed option for stage 1.

### 6.7 Storage (Git vault + SQLite index)

Eva uses a **separate Git data repository** as the durable source of truth. It is not the Eva source-code repository. The repository path is configurable in settings and can be existing or newly initialized by Eva.

The storage model has two layers:

- **Git vault:** durable, portable, human-readable data. It is the source of truth for user and machine-generated records.
- **SQLite:** local, rebuildable operational index/cache. It provides fast queries, relationships, FTS5 search and embedding lookup. SQLite is never the source of truth and is not committed to Git.

The Wiki embedding contract is fixed:

- **Model:** `Nemotron-3-Embed-1B-Q4_K_M-GGUF`, exact repository revision and GGUF SHA-256 stored in the model manifest. The selected GGUF file is `nemotron-3-embed-1b-q4_k_m.gguf`, SHA-256 `9a74166f51dbc280073748fa199bea49283bd21f7f9280f2dec2b4d975ddfd1d`.
- **Output:** one 2048-dimensional, L2-normalized float vector per text input.
- **Input prefixes:** `query: ` for search queries and `passage: ` for Wiki document text.
- **Similarity:** cosine similarity or dot product (equivalent for normalized vectors).
- **Index identity:** model ID, exact revision, GGUF SHA-256 and vector dimensions are stored in the SQLite index metadata. A model/revision change requires a complete embedding index rebuild; old and new vectors must never be mixed.
- **Text preparation:** Wiki title, tags and Markdown body are normalized into a deterministic document string; chunking and truncation rules are implementation details to verify in Phase 6.

The .NET backend is the normal writer. It owns Eva-generated records and writes them atomically. The vault may also be edited by the user or another tool; Eva must detect external changes and reconcile them instead of silently overwriting them.

#### Vault layout

```text
EvaData/
├── wiki/
│   ├── inbox/                    # pending AI-generated Markdown proposals (retired by Phase 10 — see §6.10)
│   └── *.md                      # accepted Markdown entries
├── todos/                        # Markdown + YAML frontmatter
├── conversations/                # one file per conversation
├── worklog/                      # append-oriented JSONL, one file per day
├── transcripts/                 # append-oriented JSONL
├── settings/
│   └── settings.json
├── templates/                    # durable template records (CRUD per §5.3)
├── attachments/                  # only explicit user-attached files
├── requests/                     # §6.10 pipeline: per type config.json + Workflow/ + Data/
├── skills/                       # §6.10 Skill.md action contracts (user-extensible)
├── Agents.md                     # §6.10 global LLM policy (persona, output contract, safety)
└── .eva/
    ├── index.sqlite              # local cache/index; never committed
    └── lock                      # backend write coordination; never committed
```

The vault's `.gitignore` excludes `.eva/`, temporary files and any locally generated artifacts. The `.eva/index.sqlite` cache can be deleted and rebuilt from the vault. **Implementation note (Phase 1):** the cache lives outside the vault at `LocalApplicationData/Eva/eva-cache.db` and write coordination uses an in-process semaphore instead of the `.eva/lock` file — see §16.

#### Record formats

- **Wiki and Todos:** Markdown with YAML frontmatter. One file per record keeps user edits and Git conflicts bounded.
- **Wiki inbox:** AI-generated proposals are durable Markdown files under `wiki/inbox/` with frontmatter for status, source, source context, confidence and timestamps. They are reconciled into the SQLite cache but are excluded from accepted Wiki search and chat context.
- **Wiki approval:** approving a proposal edits/normalizes it, moves it from `wiki/inbox/` to the accepted Wiki, and commits the move. Discarding deletes the proposal file and commits the deletion. Manual entries bypass the inbox and save directly to the accepted Wiki.
- **Worklog and transcripts:** JSONL for append-oriented records. A daily worklog file is preferred. A derived Markdown view may be generated for human reading, but it is not the source of truth.
- **Conversations:** one durable file per conversation, with YAML metadata and ordered message content. The exact representation may be Markdown or JSON, but it must preserve message order and attachment references.
- **Settings:** JSON, separate from secrets. Secrets remain in the platform credential store.
- **Attachments:** persisted only when the user explicitly attaches a screenshot or another file. Their paths and metadata are recorded in the owning record. Incoming request attachments (§6.10) are a separate category — they live in the request's own `attachments/` folder.
- **Requests (§6.10):** one data folder per request (`requests/<Type>/Data/yyyy/MM/dd/#####/`) with `metadata.json` (current state only), `request.md`, append-only `log.jsonl` (the event trail — the single source of truth), `action-NN.md` files (YAML frontmatter + payload + result) and `attachments/`. Workflow state = pointer files (`.ptr`, one relative path line) in `01-Requests`/`02-AiActionProposals`/`03-ApprovedActions`, moved by atomic rename — never edited in place.
- **Skills (§6.10):** `skills/<Name>/Skill.md` — Markdown with a machine-readable YAML frontmatter block (name/purpose/whenToUse/taskTypes/implementedBy) plus Input contract / Validation rules / Safety sections. Adding a skill = adding a folder; no code registration for discovery.

#### Writing, reconciliation and Git

- Eva writes vault files with a temporary file followed by an atomic rename.
- Eva coordinates its own writes through one backend writer/lock. A lock file is coordination only; it is not a substitute for checking the file's current content.
- User-editable files are partitioned into user-owned fields and Eva-owned fields. Eva preserves user-owned fields and never silently overwrites them. A conflicting edit is surfaced for resolution.
- A `FileSystemWatcher` or equivalent detects external changes. The backend re-reads changed files and updates the SQLite index.
- After a vault write, SQLite is updated from the durable file. SQLite update failure does not invalidate the vault; the cache is rebuilt on the next startup or reconciliation.
- Git commits are batched, not created for every 60 s tick:
  - worklog: once per day or on explicit synchronization;
  - conversations/transcripts: at conversation close or in bounded batches;
  - Todos/Wiki: on save;
  - cache/index files: never committed.
- Startup reconciles the vault, rebuilds missing/stale SQLite data and commits any previously uncommitted durable changes.

#### SQLite cache schema draft (v1)

The following tables are cache/index structures. Their IDs must map to durable vault record IDs. The cache may be regenerated from the vault and therefore must not contain the only copy of a record.

```sql
CREATE TABLE worklog_entries (
  id TEXT PRIMARY KEY,              -- durable vault record id
  started_at TEXT NOT NULL, ended_at TEXT,
  project TEXT, task TEXT, activity TEXT,
  source TEXT NOT NULL,            -- stage0 | stage1 | manual | voice
  window_title TEXT, process_name TEXT,
  confidence REAL, notes TEXT,
  exported_jira_id TEXT, exported_wiki_path TEXT
);
CREATE VIRTUAL TABLE worklog_fts USING fts5(project, task, notes, content=worklog_entries);

CREATE TABLE segments (            -- work segments and breaks
  id TEXT PRIMARY KEY,
  kind TEXT NOT NULL,              -- work | break
  started_at TEXT NOT NULL, ended_at TEXT,
  trigger TEXT NOT NULL            -- toggle | idle-suggestion
);

CREATE TABLE conversations (
  id TEXT PRIMARY KEY, provider TEXT NOT NULL,   -- m365 | local | azure
  external_conversation_id TEXT, title TEXT, created_at TEXT
);
CREATE TABLE messages (
  id TEXT PRIMARY KEY, conversation_id TEXT REFERENCES conversations(id),
  role TEXT NOT NULL, content TEXT NOT NULL, created_at TEXT,
  attachment_json TEXT             -- screenshot refs, text quotes
);
CREATE VIRTUAL TABLE messages_fts USING fts5(content, content=messages);

CREATE TABLE todos (
  id TEXT PRIMARY KEY, title TEXT, body TEXT,
  status TEXT, due TEXT, created_at TEXT, updated_at TEXT,
  source TEXT,                     -- manual | voice | worklog | screenshot | template
  attachment_path TEXT,            -- only set for explicit screenshot todos
  wiki_path TEXT
);
CREATE TABLE todo_actions (
  id TEXT PRIMARY KEY, todo_id TEXT REFERENCES todos(id),
  proposal TEXT NOT NULL, handler_id TEXT,
  status TEXT NOT NULL,            -- proposed | accepted | done | rejected
  outcome TEXT, created_at TEXT
);

CREATE TABLE templates (
  id TEXT PRIMARY KEY, name TEXT NOT NULL, body TEXT NOT NULL,
  context_requirements TEXT, target TEXT,
  sort_order INTEGER, enabled INTEGER DEFAULT 1
);

CREATE TABLE transcripts (         -- audio→TODO recordings
  id TEXT PRIMARY KEY, chunk_path TEXT, text TEXT,
  language TEXT, created_at TEXT, todo_proposal_ids TEXT
);

CREATE TABLE wiki_entries (
  id TEXT PRIMARY KEY, title TEXT, path TEXT NOT NULL,
  tags TEXT, created_at TEXT, updated_at TEXT,
  embedding BLOB,                  -- 2048 normalized floats; or sqlite-vec (verify)
  embedding_model TEXT NOT NULL,
  embedding_dimensions INTEGER NOT NULL
);
CREATE TABLE wiki_inbox (
  id TEXT PRIMARY KEY, title TEXT, path TEXT NOT NULL,
  source TEXT, source_context TEXT, confidence REAL,
  created_at TEXT, updated_at TEXT
);

CREATE TABLE counters (
  id TEXT PRIMARY KEY, value INTEGER, fetched_at TEXT, stale INTEGER DEFAULT 0, source TEXT   -- v6: who produced the value
);

-- Phase 10 (schema v7): request pipeline & skills (§6.10)
CREATE TABLE requests (
  id TEXT NOT NULL, task_type TEXT NOT NULL, path TEXT NOT NULL,
  external_id TEXT, status TEXT NOT NULL,       -- requested | proposed | approved | completed | rejected | failed
  priority TEXT, subject TEXT, created_at TEXT, updated_at TEXT,
  PRIMARY KEY (task_type, id)                   -- the sequence is per task type per day (§6.10): id alone is NOT unique
);
CREATE TABLE request_actions (
  id TEXT NOT NULL, task_type TEXT NOT NULL, request_id TEXT NOT NULL,
  skill TEXT NOT NULL, status TEXT NOT NULL,    -- proposed | approved | rejected | executed | failed
  summary TEXT, approved_at TEXT, executed_at TEXT, outcome TEXT,
  PRIMARY KEY (task_type, request_id, id),      -- action-NN is unique only within a request
  FOREIGN KEY (task_type, request_id) REFERENCES requests(task_type, id)
);
CREATE TABLE skills (
  name TEXT PRIMARY KEY, path TEXT NOT NULL, purpose TEXT, when_to_use TEXT,
  task_types TEXT, implemented_by TEXT NOT NULL
);

CREATE TABLE settings (key TEXT PRIMARY KEY, value TEXT);
```

The cache also stores a per-record source hash/revision where needed to detect stale or externally changed records. FTS5 tables and embedding indexes are cache artifacts and are rebuilt with the rest of the index.

**Schema v7 (Phase 10):** `requests`, `request_actions` and `skills` are added; the legacy proposal mirrors (`wiki_inbox`, `voice_proposals`, the `todo_actions` table and the todo's `actions:` frontmatter) are **retired** — the pipeline (§6.10) is the single proposal store, and its UIs render from `request_actions`. All retired tables were rebuildable cache artifacts; no durable data is lost (the migration moves pending legacy proposals into request data folders — see §16).

### 6.8 Scheduler, JIRA, Wiki, Actions

- **Scheduler:** `BackgroundService` + `PeriodicTimer` (60 s worklog tick, counter polling per §5.6, transcript TODO passes). Quartz.NET later if cron-like reminders are needed.
- **JIRA (Wave 7, §14.1):** saved-view JQL search, issue lookup and approved issue creation. Explicit `jira:authMode=server` uses REST v2 with a Bearer PAT; `cloud` (default) uses REST v3 with Basic email/API token. Set `jira:baseUrl` to the site root (including its context path, if any). Jira credentials are scoped to that local site URL and auth mode: vault `settings.baseUrl` and `settings.authMode` are optional and must match; vault task types still choose their own JQL. Jira and Tempo require HTTPS except for localhost/numeric loopback test fixtures and never follow redirects.
- **Tempo:** approved worklog submission supports the Tempo Cloud v4 dialect only and only with Jira Cloud. It requires the dedicated `Eva/tempo/apiToken` Bearer credential and the Jira Cloud author's account ID. The default endpoint is `https://api.tempo.io`; any `tempo:baseUrl` change must be explicit in local app configuration. Jira credentials never go to Tempo.
- **Wiki/Todos:** Markdown files with YAML frontmatter in the configured Git data vault (path in settings); saving = commit (LibGit2Sharp or git CLI). AI-generated Wiki proposals are saved to `wiki/inbox/` and remain excluded from accepted Wiki search/context until approval. Approving moves the proposal to accepted Wiki and commits it; discarding commits deletion. Embeddings are stored in the SQLite cache and rebuilt from the vault.
- **ActionHandlers ("ok, please do this"):** a small registry of executable proposals. v1 handlers:

| Handler id | Action |
|---|---|
| `jira.create_issue` | create a JIRA issue from the proposal (project/title/body configurable) |
| `wiki.create_entry` | create a pending Wiki inbox proposal from proposal text |
| `todo.create` | add/extend a todo |
| `todo.schedule_reminder` | set a reminder (scheduler) |
| `mail.draft` | create an e-mail draft via Graph (Drafts folder; Eva has no send call) |
| `teams.draft` | open a Teams chat deep link with the text prefilled (Graph has no Teams draft); the user sends |
| `text.copy` | put result text on the clipboard |
| `url.open` | open a URL/path (browser/explorer) |

The registry is extensible; every proposal shows its handler and outcome on the todo.

**Phase 10 (§6.10):** every handler becomes a v1 skill — exposed as a `skills/<Name>/Skill.md` contract (frontmatter `implementedBy` = handler id) with per-skill Validation rules and Safety sections. The registry stays the executor's resolution target; outcomes are logged into the request's `log.jsonl` and onto the owning record.

**Execution-time body fallback (§6.10):** when an approved action's payload leaves a **body-like** skill field EMPTY — the field-schema free-text MULTI-LINE types (`textarea`/`markdown`; the single-line `text` type is NOT body-like, and a skill WITHOUT a field schema keeps its raw payload — no marker, no guessing) — the executor's handler bridge resolves the sibling `request.md`'s `## Body` section from the action's OWN data folder at execution time and injects it into the empty field(s): one source of truth (no 64 KB duplicated per action), never stale. A value the user FILLED is never overwritten (the filled path stays byte-identical); the persisted `action-NN.md` is never rewritten — the resolution is execution-time only and audited as an `action.body_resolved` log event (field + UTF-8 byte count, actor `executor`). The injected value always survives the handler's own validation: schema `maxLength`, the per-handler body caps (`todo.create`/`text.copy` 8 KB, `jira.create_issue` 32,000 — JIRA Cloud's REMOTE description cap; the handler caps its own body at the same number, so neither a typed nor an injected body can 400 remotely; otherwise the 64 KB vault cap) and an exact whole-payload fit for handlers that validate `proposal.Body` itself (`teams.draft` ≤ 1000); truncation carries the explicit truncation marker INSIDE the cap. A payload carrying the key on MULTIPLE lines is malformed for the bridge's last-wins parse — such a field is skipped (honest empty, no audit event). Missing/unreadable/body-less `request.md` → the field stays EMPTY and the handler's existing behavior applies (throttled warning, never a crash).

### 6.9 Config & secrets

- Config: `%APPDATA%\Eva\config.json` (user) + `appsettings.json` defaults in the install directory.
- Secrets (Graph tokens, JIRA token, Azure keys): Windows Credential Manager / DPAPI. Never plaintext.
  - LLM API key: `cmdkey /generic:Eva/llm/openaiCompat/apiKey /user:eva /pass` (PowerShell/cmd; prompts for the key), remove with `cmdkey /delete:Eva/llm/openaiCompat/apiKey`; restart Eva. The `EVA_LLM_API_KEY` environment variable overrides it.
- Logging: Serilog, rolling files under `%LOCALAPPDATA%\Eva\logs`, level `Information` by default.

### 6.10 Request pipeline & skills (SPECS2 integration, Phase 10)

Eva adopts the AIWorkFlow concept from **`SPECS2.md`** (repo root — kept as the reference document) **semantically**: its file contracts become the vault format and its workflow rules bind, but its four-process split does **not**. Collector/Proposer/ReviewApp/Executor are in-process services of the existing host (scheduler-driven, vault-first writes, SSE events); the file contract stays verbatim so the acceptance criteria hold — every stage is inspectable with plain tooling, restarts lose nothing, transitions are atomic.

#### Directory contract (vault)

```text
requests/
└── <TaskType>/                        # PascalCase, one folder per request type
    ├── config.json                    # adapter selection + settings (below)
    ├── Workflow/
    │   ├── 01-Requests/               # pointer files: yyyy-MM-dd-#####.ptr
    │   ├── 02-AiActionProposals/      # pointer files: yyyy-MM-dd-#####.ptr
    │   └── 03-ApprovedActions/        # pointer files: yyyy-MM-dd-#####-action-NN.ptr
    └── Data/
        ├── .seen.json                 # dedup index: externalId → request id
        └── yyyy/MM/dd/#####/          # ONE folder per request — the permanent record
            ├── attachments/           # inbound/outbound binaries, never modified later
            ├── metadata.json          # current state only (no history)
            ├── request.md             # human/LLM-readable request description
            ├── proposal.md            # AI-generated proposal summary + frontmatter (IMMUTABLE after creation;
            │                          #   machine-readable action block = the proposal-time action list)
            ├── accepted-actions.jsonl # Wave 12: append-only snapshot of the FINAL accepted action set,
            │                          #   written once per approval (decision record for future learning)
            ├── action-NN.md           # one file per proposed action
            └── log.jsonl              # append-only event trail — single source of truth
skills/
└── <SkillName>/Skill.md               # action contract, user-extensible (frontmatter + sections)
Agents.md                              # global LLM policy — persona, output contract, safety
```

Binding rules (SPECS2 §2–§4, adopted verbatim):

- **Pointer files:** `.ptr`, UTF-8, exactly one line — the relative path to the data folder. Moved between workflow folders by atomic rename, never edited in place. A pointer exists in **exactly one** workflow folder at a time; its location IS the status (`requested` → `proposed` → `approved`).
- **Ownership:** each workflow folder has exactly one writer (producer) and one reader (consumer): `01` Collector→Proposer, `02` Proposer→ReviewApp, `03` ReviewApp→Executor.
- **No `04-Completed`:** the executor deletes the pointer once all actions are terminal; the data folder is **never deleted** — it is the permanent audit record.
- **Request id:** `yyyy-MM-dd-#####` — sequence zero-padded per task type per day, assigned by the collector; action pointers append `-action-NN`.
- **`metadata.json`:** current state only (`id`, `taskType`, `externalId`, `source{kind,reference,url}`, `createdAt`, `status`, `priority`, `subject`, `participants`); immutable except `status`. Events never go here — they live in `log.jsonl`.
- **`log.jsonl`:** append-only JSON Lines (`{"at","actor","event",...}`; actors: `collector`, `proposer`, `user`, `executor`; events dotted: `request.created`, `proposal.created`, `request.approved`, `action.executed`, …). A half-written last line (crash mid-write) is detected by JSON parse failure and truncated on next read.
- **`action-NN.md`:** YAML frontmatter (`id`, `skill`, `status: proposed|approved|rejected|executed|failed`, `approvedAt`, `executedAt`, plus the Wave-12 review fields `selected: true|false` (default true when missing — the persisted checkbox state) and `removed: true` (Wave-12 add/remove — a removed action keeps its file and audit record but is excluded from the Actions tab, the approval subset and every live-action view)) + Summary + YAML payload + Result section (filled by the executor).
- **Conventions:** UTF-8 no BOM, LF, ISO 8601 timestamps with offset (SPECS2 §8).

#### Adapters & per-type configuration (SPECS2 §5.1)

`requests/<Type>/config.json` fully describes collection: `taskType` (must match the folder name), `adapter` (built-in engine: `graph`, `jira`, `gitlab`, `manual`, `custom`), `pollIntervalMinutes` (overrides the default), and `settings` (adapter-specific, e.g. JQL / mailbox folder / channel ids). Adapters are implemented once and parameterized by config — a new Jira project or monitored channel is a new `config.json`, never new code. Secrets are **never** in config: only named references resolved through `ISecretStore` (§6.9). The collector validates every config at startup; invalid configs are logged and skipped — the rest of the system keeps running. An adapter whose prerequisite is missing (no sign-in, no credential — `CollectorUnavailableException`) is a **state, not a failure**: its warning stays throttled (once per transition + hourly) and its due gate retries after a short fixed delay (60 s, `UnavailableRetryDelay` — not configurable) instead of the full `pollIntervalMinutes`, so recovery (e.g. re-pasting a RAM-only token) does not wait the whole poll interval (§16).

**Deduplication (SPECS2 §5.1.1):** every request carries a flat namespaced `externalId` (`graph:inbox:<msgId>`, `jira:comment:<KEY>:<commentId>`, `manual:<uuid>`, …) identifying the *specific event*. The collector keeps `Data/.seen.json` (externalId → request id), prunes entries beyond a retention window (default 90 days) and rebuilds the index from recent `metadata.json` files when missing/corrupt. Scheduled checks choose a `reReportPolicy` per adapter: deterministic (report once per condition) or dated (re-report every run).

#### Proposer (in-process)

Watches `01-Requests` (in-process trigger + debounce; no FileSystemWatcher bus). For each pointer: reads `request.md` + `metadata.json`, **discovers skills** (`skills/*/Skill.md` frontmatter, filtered by `taskTypes` including the current type, plus `[*]`), calls the LLM with `Agents.md` + the matching `Skill.md` contents + the request, and parses the structured response into `proposal.md` + `action-NN.md` stubs, appends `log.jsonl`, updates `metadata.json`, and moves the pointer to `02`. On LLM/parse failure the pointer stays in `01` with a retry counter; after N attempts it moves to `01-Requests/_failed/` (manual retry only) and the error is logged. Bounded by the same CTS discipline as the other LLM paths (15 s, deterministic fallback where a fallback exists).

#### ReviewApp = Blazor Tab 5 (§5.5)

The Requests tab is the review surface for every task type (§5.5 Tab 1 — the shared workspace: overview tab + dynamic detail tabs; Wave 12 superseded the Wave 5b horizontal split). For a selected request the user can **refine** an action (edit summary/typed fields or change its SKILL → rewrite of `action-NN.md`; the action id and file slot stay stable), **add** a new action (next free slot, `proposed`, selected by default) or **remove** one (`removed:` flag — the file and audit record survive), **approve** one or more actions (subset; `status: approved` + pointer → `03` — the remaining proposed actions flip to `rejected` in the SAME transition, logged as `action.declined`, §16; the approved set is additionally snapshotted to `accepted-actions.jsonl`), or **reject** the whole request (pointer deleted, `status: rejected`, data kept). Rejected action files stay in the data folder with `status: rejected`. Add/remove/selection/skill changes are allowed ONLY while the action is `proposed` (post-approval mutations are 409s). The list API gained a paged contract (`GET /api/requests/page` — `taskType`/`status` (`all|pending|done`)/`page`/`pageSize`, server-side filter BEFORE pagination, ≤100 records per page); the array contract `GET /api/requests` stays for existing callers. Request detail projects the ToDo extension (status/due/project/attachment metadata) and the attachment inventory (name, relative path, size, MIME, kind, skipped state) with a guarded download route.

#### Executor (in-process)

Watches `03-ApprovedActions`. For each pointer: reads the data folder, finds all `action-NN.md` with `status: approved`, and executes them **sequentially per request** in `action-NN` order (bounded parallelism across requests). For each action it loads the skill's `Skill.md`, applies its **Validation rules + Safety** section, then resolves `implementedBy` to the registered handler (§6.8 table = the v1 skill implementations). **Body fallback (§6.8):** an EMPTY body-like field (schema type `textarea`/`markdown`) resolves the sibling `request.md`'s `## Body` at execution time — capped to survive the handler's validation, audited as `action.body_resolved`. Results are written into the action file (`status`, `executedAt`, Result section) and `log.jsonl`; the pointer is deleted when all actions are terminal. **Idempotency:** never re-execute an `executed` action; external side effects use the action id as idempotency key. Transient failures retry with exponential backoff (max 5 attempts per action per run); permanent failure sets `status: failed` + error, and the pointer is deleted only when no action is pending — otherwise it stays in `03` for manual retry. A global `_deadletter/` per stage catches repeatedly failing pointers (e.g. corrupt proposals).

#### Skills system (SPECS2 §6)

Separation of concerns: `Agents.md` = policy, `skills/` = discovery, `Skill.md` = contract. `Agents.md` never enumerates skills — the what/when of each skill lives only in its `Skill.md`, so there is a single source of truth that cannot drift.

- **`Agents.md` (vault root):** persona, tone/language/privacy rules, the proposal output contract, general safety rules ("never propose sending to external domains without an explicit approval flag", "prefer `NoAction` when unsure"), and the pointer that skills are discovered at runtime. Loaded into every proposal prompt.
- **`Skill.md` frontmatter:** `name` (must match the folder), `purpose` (LLM prompt), `whenToUse` (LLM prompt), `taskTypes` (`[*]` = all), `implementedBy` (executor resolution). Body sections: Input contract, Validation rules, Safety.
- **Machine-readable field schema (Wave 12):** a `## Field schema` section carries a fenced `yaml` block — a list of typed field definitions (`key`, `label`, `type` ∈ text/textarea/email/url/date/datetime/number/boolean/markdown/json, `required`, `maxLength`, `default`, `allowed`, hint) per skill. The ReviewApp renders typed action fields from it and the refine endpoint validates against it; discovery validates the block and degrades honestly (a malformed schema logs a warning and yields NO schema — the skill still works with a raw payload, the tolerant-parser discipline). Built-in skills ship their schemas from code (`SkillDefaults`); user-authored skills declare theirs in `Skill.md`. Exposed via `GET /api/skills?taskType=<Type>` (applicable definitions) and `GET /api/skills/{name}` (one definition).
- **Discovery:** the proposer scans at proposal time; the executor resolves at run time. **Adding a skill = adding a folder** — no `Agents.md` change, no config registration (only the implementation assembly must be registered in code for the executor).
- **`NoAction`** ships as a built-in skill (explicit do-nothing proposal option).
- Existing handlers migrate 1:1 as v1 skills: `todo.create`, `todo.schedule_reminder`, `wiki.create_entry`, `text.copy`, `url.open`, `mail.draft`, `teams.draft`. Wave 7 adds `jira.create_issue` and `jira.tempo.submit` (§14.1).

#### Attachments (SPECS2 §3.4.1 — integrated early per decision)

Each data folder has an `attachments/` subfolder: sanitized original file names with `-1`/`-2` collision suffixes (never overwrite), referenced from `request.md`/`action-NN.md` with relative paths so the folder is self-contained. Size limit per task type in `config.json` (default: skip above 25 MB and record a placeholder note instead). Written by the collector (inbound) or executor (outbound), never modified afterwards, never deleted — part of the permanent audit trail. The executor validates every attachment path before use: it must resolve inside the request's own data folder (no traversal, no absolute paths, no `..`). **Privacy line (§6.1 stays intact):** incoming attachments are user data in the vault — committed to Git like every other vault record; the RAM-only rule continues to cover screen captures and microphone audio only.

#### Task types (2026-12-25 change request)

| Task type | Folder | Filled by | Notes |
|---|---|---|---|
| `ToDo` | `requests/ToDo/` | manual quick-add, voice extraction, widget "Add to Todo list" | **The todo list IS this task type** (§5.5) — there is no separate todo store tab; the existing `todos/` vault store migrates over (one-shot, pending todos become `ToDo` requests) |
| `Mails`, `Teams` | as Phase 10 | `graph` adapter | unchanged |
| `JiraTickets`, `RoadmapReady` | as Phase 10 | `jira` adapter | adapter lands with the JIRA wave (§14); saved JQL views configured per site |
| `GitLab` | `requests/GitLab/` | `gitlab` adapter | views: old unmerged merge requests, old unmerged branches |
| `ToBeDocumented` | `requests/ToBeDocumented/` | manual intake + proposer skill | no external collector in v1 |
| `WorkLogSubmission` | `requests/WorkLogSubmission/` | **built-in daily collector** | see below |
| `WikiDraft`, `TodoFollowUp` | as Phase 10 | producers | unchanged plumbing; `WikiDraft` keeps its own Requests subtab |

#### WorkLogSubmission (daily)

One request per day (`Data/yyyy/MM/dd/00000/` — the sequence is fixed at `00000`, the 5-digit canonical form of the §6.7 `#####` folder contract), created by a scheduled collector at end-of-day (configurable hour, default 18:00 local) from that day's worklog entries (§6.1):

- `request.md` contains the recorded worklog (day's entries, with Jira ticket numbers).
- The proposer produces `proposal.md` — the AI-cleaned-up version of the worklog.
- `action-01.md` — skill instructing submission to **Jira Tempo** (per ticket number; requires the JIRA wave).
- `action-02.md` — skill instructing submission to **EasyStep** or a **report in the LLM Wiki** (config-selected target).
- Unapproved requests from a previous day stay in `01`/`02` until reviewed; the collector never duplicates a day (`.seen.json` dedup on the date).

#### Counters & migration

Counter tiles count the task type's PENDING requests (§5.6 — pointers in the workflow stages `01`/`02`/`03`). **Migration is immediate replacement (no parallel stores):** every AI-proposed action in Eva becomes an action inside a request data folder; the legacy proposal stores are retired — the todo's `actions:` frontmatter, `wiki/inbox/` + `wiki_inbox` cache table, and `voice/proposals.json` + `voice_proposals` table — and their UIs (TODO proposal band, Wiki inbox band, voice suggestion band) render from pipeline stage `02` via `request_actions`. Pending legacy proposals are moved into request data folders by the migration (cache rebuild reconciles). The "ok, please do this" chat confirmation (§6.8/§16) keeps its binding semantics: it approves the conversation-bound pipeline action; unbound confirmations still execute nothing.

---

## 7. Interfaces (C#, v1 draft)

```csharp
public interface ILlmProvider
{
    Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken ct = default);
    IAsyncEnumerable<LlmChunk> StreamAsync(LlmRequest request, CancellationToken ct = default);
    LlmProviderInfo Info { get; }              // name, models, capabilities
}

public interface IVisionProvider
{
    // Structured answer (JSON schema from §6.1); downscaling is the caller's job
    Task<VisionResult> DescribeAsync(VisionRequest request, CancellationToken ct = default);
    bool IsAvailable { get; }
}

public interface IEmbeddingProvider
{
    // EmbeddingRequest.Kind selects query: / passage: prefixing.
    Task<EmbeddingResult> EmbedAsync(
        EmbeddingRequest request,
        CancellationToken ct = default);
    EmbeddingProviderInfo Info { get; }     // fixed model ID, revision, dimensions
}

public interface IVoiceProvider
{
    Task<TranscriptResult> TranscribeAsync(Stream wav, string language = "en", CancellationToken ct = default);
    IAsyncEnumerable<AudioChunk> SpeakAsync(SpeakRequest request, CancellationToken ct = default);
    IReadOnlyList<VoiceInfo> Voices { get; }
    VoiceCapabilities Capabilities { get; }    // streaming, offline, de, …
}

public interface IScreenCaptureProvider
{
    // Snapshot, downscaled to maxLongEdge (default 1024). Image lives in RAM only.
    // Two implementations behind this interface, not one:
    //   Windows: Windows.Graphics.Capture (WGC)
    //   Linux:   root-window XGetImage (X11); PipeWire ScreenCast portal (Wayland, unimplemented)
    // There is no cross-platform pixel-capture path — Wayland blocks global
    // framebuffer access by design, so the pixel source is always per-platform.
    Task<CaptureResult> CaptureForegroundAsync(int maxLongEdge = 1024, CancellationToken ct = default);
    // Primary monitor, or all monitors stitched by position (§5.2 Screen button)
    Task<CaptureResult> CaptureScreenAsync(bool allMonitors = false, int maxLongEdge = 1024, CancellationToken ct = default);
    // Region capture (overlay rectangle comes from the Avalonia shell; backend crops).
    // maxLongEdge default 1024 serves the VLM paths; user-facing endpoints pass
    // CaptureOptions.NativeLongEdge (2026-12-26, §16)
    Task<CaptureResult> CaptureRegionAsync(Rectangle screenRegion, CancellationToken ct = default, int maxLongEdge = 1024);
    // Stage-0 info without snapshot: title, process, class, idle state
    ForegroundInfo GetForegroundInfo(CancellationToken ct = default);
}

public interface IAudioCaptureProvider
{
    // Microphone capture (record button, bullseye ring buffer, on-demand transcription)
    IAsyncEnumerable<AudioChunk> CaptureMicrophoneAsync(CancellationToken ct = default);
    // True when MicrophoneCaptureOptions.IncludeSystemAudio (mixed into the mic stream) works
    bool SupportsSystemAudio { get; }
    // No separate loopback stream: system audio is only ever mixed into the microphone
    // stream, so it cannot bypass the opt-in (Windows: WASAPI; Linux: PipeWire monitor later).
}

public interface ICounterProvider
{
    string Id { get; }                         // mail | teams | jira_new | roadmap_ready
    Task<CounterValue> GetAsync(CancellationToken ct = default);  // value, fetchedAt, stale
}

public interface IActionHandler
{
    string Id { get; }                         // e.g. "jira.create_issue"
    Task<ActionOutcome> ExecuteAsync(ActionProposal proposal, CancellationToken ct = default);
}

// Phase 10 (§6.10) — request pipeline & skills:
public interface IRequestCollector          // adapter engine: graph | jira | gitlab | manual | custom
{
    string AdapterId { get; }                // must match config.json "adapter"
    Task<CollectedRequests> CollectAsync(TaskTypeConfig config, CancellationToken ct = default);
}                                        // returns new items (externalId-deduped) for the collector to file

public interface ISkill                     // one Skill.md, resolved via implementedBy → IActionHandler
{
    SkillManifest Manifest { get; }         // name, purpose, whenToUse, taskTypes, implementedBy
    Task<SkillValidation> ValidateAsync(ActionPayload payload);   // Input contract + Safety rules
}
```

Sidecar contract: see §6.5. VLM JSON schema: see §6.1.

---

## 8. Performance Budget (64 GB RAM / 8 GB VRAM)

| Component | System RAM | VRAM | Policy |
|---|---|---|---|
| Windows baseline | ~3–4 GB | — | |
| STT tinyasr (default engine, 2026-12-31) | ~46 MB per loaded language pack | none (CPU only) | lazy per language; Python >= 3.12 for the sidecar |
| Eva (Avalonia shell + core) | ~300 MB | — | |
| llama-server (VisionPsy2 Q4) | ~1 GB | **~1.5–2 GB** | **resident by default** (no cold start on the 60 s tick) |
| Nemotron embedding server | ~1 GB | — (CPU default) | resident or lazy; optional GPU offload must be measured |
| Local chat LLM (optional, e.g. 7–8B Q4) | ~2 GB | ~5–6 GB | on demand; coexistence with VLM: prefer ≤4–5B class, or evict after idle |
| faster-whisper turbo int8 | ~1.5 GB | optional (GPU speeds it up) | may stay resident given 64 GB; lazy also fine |
| Libra-TTS (CUDA via PyTorch, Windows when available) | ~1–2 GB | **~1.7 GB** (≈2.3 GB process incl. CUDA context) | lazy; released on sidecar idle-stop; `auto` (Windows only) only when ≥ 2 GiB VRAM free on GPU 0, else ONNX/CPU (RTF 1.7+, slower than realtime); explicit `cuda` allowed anywhere. Linux `auto` stays CPU/ONNX |
| Python voice sidecar | ~200 MB idle | — | |

**VRAM is the constraint (8 GB), not system RAM (64 GB).** VisionPsy2 (~2 GB) leaves room for a 4–5B-class chat LLM (~3–4 GB) resident together, or an 7–8B model when the VLM is briefly idle. The ModelManager enforces a coexistence policy: when both want to load and VRAM is tight, the chat LLM yields.

With VisionPsy2, Nemotron and Libra-TTS resident, the three model runtimes consume approximately **3–4 GB of system RAM** in total (VisionPsy2 ~1 GB + Nemotron ~1 GB + Libra-TTS ~1–2 GB). Nemotron and Libra-TTS remain CPU-based by default, so the 8 GB VRAM budget is primarily consumed by VisionPsy2. If Libra-TTS is later moved to CUDA, its measured GPU memory is expected to be approximately 2.4–3.6 GB and must be included in the coexistence policy.

**Latency targets (stage 1):** capture < 200 ms, downscale < 100 ms, VLM inference 1–4 s, tick end < 6 s (p95). With the VLM resident, stage 1 has no startup overhead.

**Linux dev machine (Phases 0–6): Eva's model runtimes use CPU inference.** The dev box's GPU is already occupied by the user-managed Strata server (the OpenCode team's model; ~14.6 of 16 GB VRAM, ~128 GB RAM available). Eva's own llama-server instances therefore start **CPU-only** (`-ngl 0`) during Linux development: VisionPsy2 and any local chat LLM; Nemotron, faster-whisper and Libra-TTS are CPU-based by default anyway (§6.6). RAM is not the constraint on the dev box — 850M-class models need only ~1–2 GB each. The GPU-based numbers above and the Phase-0 latency gates assume the Windows target: Phase 0 records the measured **CPU** latencies, and the GPU targets are re-validated from Phase 7/8 on the Windows machine.

---

## 9. Security & Compliance

- Bind to **127.0.0.1** only (llama-server, sidecar, backend/Blazor host); dynamic ports; local API keys.
- The backend serves the Blazor UI and the REST/SSE API on localhost — protect capture/upload endpoints against cross-origin requests (anti-forgery tokens / origin check) so a foreign local page cannot drive screen capture.
- **No telemetry**, no external calls beyond the configured providers (M365 Graph, JIRA, optionally Azure OpenAI). Explicitly opted-in Chat web search is limited to GitHub Copilot on Windows or Tavily in the private Linux Strata configuration (§6.3, §16).
- **Explicit Chat Fetch URL exception:** Eva may request the URL provided in the current message and bounded follow-ups discovered in previously fetched pages with the same scheme, host, and port. The model cannot invent or modify follow-up destinations. All targets must be already URL-escaped public HTTP(S) URLs (standard port, no credentials or fragment). DNS answers must all be public; the connection uses only those checked IPs, with TLS hostname validation for HTTPS. No redirects, proxy, cookies, credentials, TLS certificate downloads or subresource requests. The tool reads bounded text/HTML as untrusted data, without executing scripts. Fetched text goes to the selected chat model (including GitHub on Windows); the raw tool result is not persisted by Eva, but chat prompts and model answers retain normal conversation storage semantics.
- Snapshots never persisted unless the user explicitly attaches one (§6.1) — the single exception is the 10-minute idle-capture screenshot (§6.1), stored **outside the vault**, deleted after 5 days, never committed to Git. Window titles/processes remain the privacy-friendlier primary source.
- Recording (● record, ◎ bullseye) is user-initiated with a visible indicator in widget + tray; ring caches are RAM-only; transcripts stay local. Corporate meeting-recording policy should be checked before enabling in meetings (open question).
- Tokens/keys in Credential Manager (DPAPI); config without secrets.
- Graph permissions kept minimal: delegated only, requested per enabled feature (§6.4).
- **Code signing** for installer, sidecar exe (PyInstaller false-positive risk) and llama-server acquisition (official releases + hash check).
- Model downloads verified with SHA256.

---

## 10. Language & i18n

| Area | Language | Note |
|---|---|---|
| UI | **English** (default), German as optional string set | i18n strings from day one (`en/de` resources) |
| STT | `language="en"` default, `de` selectable | auto-detect confuses Denglisch/dialect; explicit setting avoids surprises |
| TTS | English voice by default; German selectable | system language (EN) is irrelevant |
| VLM prompts | **English** | screenshots show English UIs; prompt language follows image content |
| Worklog text | **English** (default), German optional | follows UI language setting |
| Chat (LLM/M365) | English (default), German optional | models are multilingual |

---

## 11. Distribution

- **What ships:** installer contains .NET backend + Avalonia shell, sidecar exe, llama-server binary, no models. On first start the backend launches and opens the Blazor UI in the default browser.
- **Linux build (current):** same backend + sidecar + llama-server (Linux builds) + the **same Avalonia shell** (cross-platform); only the capture/audio implementations are platform-specific — `IScreenCaptureProvider` uses root-window `XGetImage` on X11 and the PipeWire ScreenCast portal on Wayland (unimplemented), while `IAudioCaptureProvider` uses PipeWire — plus tray integration (StatusNotifierItem). Packaging: AppImage/deb/flatpak
- **Installer:** Inno Setup → `Eva-Setup.exe` (~150–250 MB: Avalonia app, sidecar exe, llama-server binary, no models).
- **First start:** model downloads with progress (VisionPsy2 ~578 MB; Whisper turbo ~0.6–1.6 GB; Libra ~1–1.5 GB) into `%LOCALAPPDATA%\Eva\models`. **Offline installer** variant (~3.5 GB) for firewalls/air-gap.
- **Updates:** v1 manual (new installer + optional version-check endpoint); MSIX/Squirrel as a later option.
- **Signing:** OV/EV certificate when available (open question); until then colleagues use "More info → Run anyway".
- **First-run setup:** hardware detection (GPU/VRAM) → `-ngl` recommendation; provider sign-in (MSAL browser flow).

---

## 12. Repository Structure (to create on Windows)

```
Eva/
├── SPECS.md                      ← this document
├── README.md
├── src/
│   ├── Eva.Backend/              ← CROSS-PLATFORM .NET 10 (net10.0) — all logic
│   │   ├── Program.cs            (Generic Host + Kestrel on 127.0.0.1)
│   │   ├── Api/                  (REST + SSE endpoints for widget & Blazor UI)
│   │   ├── Services/
│   │   │   ├── Capture/          (IScreenCaptureProvider: WGC, P/Invoke, clipboard)
│   │   │   ├── Audio/            (IAudioCaptureProvider: NAudio mic + loopback)
│   │   │   ├── Llm/              (M365Graph, GitHubCopilot, OpenAiCompat, Mock)
│   │   │   ├── Voice/            (sidecar client)
│   │   │   ├── Counters/         (Mail, Teams, Jira, RoadmapReady)
│   │   │   ├── Requests/         (§6.10 pipeline: collector/adapters, proposer, executor, store)
│   │   │   ├── Skills/           (§6.10 Skill.md discovery + validation; handlers stay in Actions/)
│   │   │   ├── Storage/          (Git vault repositories, SQLite/FTS5 cache)
│   │   │   ├── Worklog/          (pipeline stage 0/1, rule engine, segments)
│   │   │   ├── Actions/          (ActionHandler registry)
│   │   │   ├── Jira/  Wiki/  Scheduler/
│   │   │   └── Models/           (ModelManager, llama-server lifecycle)
│   │   └── Eva.Backend.csproj    (net10.0)
│   ├── Eva.Web/                  ← Blazor UI (maximized view, 4 tabs)
│   │   ├── Components/           (Todo, WorkLog, Chat, Wiki pages)
│   │   └── Eva.Web.csproj        (net10.0, Razor Class Library / Blazor app)
│   └── Eva.Shell/                ← MINIMAL Avalonia shell (cross-platform, thin client)
│       ├── App.axaml / App.axaml.cs
│       ├── Views/                (Widget, TrayIcon, Overlays/RegionSelect)
│       ├── ViewModels/
│       ├── Resources/            (i18n de/en)
│       └── Eva.Shell.csproj      (net10.0, Avalonia 11.x)
├── sidecar/
│   └── voice/
│       ├── app.py                (FastAPI: /health, /v1/models, /v1/audio/*)
│       ├── stt.py                (faster-whisper, lazy load)
│       ├── tts.py                (Libra-TTS wrapper)
│       ├── requirements.txt      (pin revisions!)
│       ├── build.ps1             (PyInstaller → voice-sidecar.exe)
│       └── tests/
├── models/
│   └── download.ps1              (manifest + SHA256)
├── tests/
│   └── Eva.Tests/                (xUnit; MockProvider-based)
├── docs/
│   └── adr/                      (ADRs; §16 serves as seed)
└── .gitignore                    (models/, logs/, sidecar/build/, …)
```

**Pragmatic start:** three projects from day one (`Eva.Backend`, `Eva.Web`, `Eva.Shell`) — the split is the whole point of the Linux-port strategy, so don't merge them later.

---

## 13. Testing

- **xUnit** for core logic: rule engine (stage 0), segment/break logic, dedupe, JSON schema parsers, vault repositories (temporary Git/data directories), cache repositories (in-memory SQLite), reconciliation/conflict handling, counter providers (mock HTTP), action handlers, template placeholder rendering.
- **Golden-file tests:** 20+ real screenshots (English UIs, German content) with expected VLM classifications → accuracy measurement for VisionPsy2 on DE/EN screen content.
- **Sidecar tests (pytest):** endpoint contract tests with tiny audio files; TTS roundtrip (text → WAV → non-empty).
- **UI smoke tests:** widget layout at default size, overlay region select, tab switching (manual checklist in early phases; UI automation later if worth it). The Blazor UI is testable with standard web tooling (bUnit for components, Playwright for end-to-end) — a bonus of the browser UI.
- **Manual spike** (Phase 0) before everything else — see §14.
- **MockProvider throughout:** UI development and tests run without models loaded.

---

## 14. Roadmap / Milestones

**Development order (binding):** development starts on **Linux** — everything cross-platform is implemented and verified there first. Windows-only features (screen/audio capture, M365 provider, installer/signing) are implemented **at the end**, after switching to the Windows work machine.

| Phase | Content | Definition of Done |
|---|---|---|
| **0 — Spike (1–2 days)** | Console/mini-app: llama-server + VisionPsy2 → JSON → measure latency. On Linux, using a screenshot file as input (the WGC snapshot path is Windows-only and comes with Phase 8). | Tick end < 6 s p95; JSON success > 90 % on 20 golden screenshots; VRAM usage documented |
| **1 — Skeleton** | Backend host (Kestrel on 127.0.0.1) + minimal Avalonia shell (tray icon, widget chrome with mock data, buttons present but inert), DI, config, Serilog, separate Git data-vault foundation, SQLite cache schema, MockProvider | App starts, tray icon, widget renders, settings persist; vault write/reconciliation and cache rebuild are verified |
| **2 — Chat interface** | Blazor app served by the backend: Chat tab with history + search, streaming responses (SSE); widget one-line prompt + send + template dropdown (8 defaults) + attachment buttons (Text, Clipboard; Screen attachment activates with Phase 8) via backend API; OpenAiCompatProvider (llama-server / Azure OpenAI / OpenRouter) | End-to-end: prompt with text attachment → conversation persisted in the vault, indexed in SQLite and searchable in the browser UI |
| **3 — Vision & Voice sidecars** | ModelManager + llama-server lifecycle (VisionPsy2 resident, dynamic port, API key); Vision sidecar path: VLM classification, "Extract text from screenshot" (VisionPsy2), screenshot→todo (manual image attach on Linux); Voice sidecar (Python: faster-whisper + Libra-TTS + wrapper, HTTP contract per §6.5), Talk button (STT→prompt), Read-aloud TTS | VLM classifies and extracts text from attached screenshots; speech command (EN default, DE optional) → transcript → prompt; TTS reads text aloud |
| **4 — Worklog generation** | Stage 0/1 pipeline (rule engine + VLM), segments/breaks, dedupe, Work Log tab, review/edit; on Linux: stage 0 degrades per §6.2 (no window enumeration on Wayland), stage 1 runs on manually attached screenshots; full 60 s automatic tick verified on Windows in Phase 8 | Pipeline produces entries with confidence values; segments and breaks recorded; review/edit works |
| **5 — ToDo list maintenance** | TODO tab, AI action proposals, Audio→TODO toggle (transcripts + TODO extraction), action-handler registry ("ok, please do this") with platform-independent handlers (`todo.create`, `todo.schedule_reminder`, `wiki.create_entry`, `text.copy`, `url.open`) | Voice TODO appears with suggestion; todo suggestion executes end-to-end |
| **6 — Wiki maintenance** | Markdown + YAML frontmatter in the configured Git data vault, saving = commit (LibGit2Sharp or git CLI), AI-generated proposals reviewed in a Wiki inbox, Nemotron embedding search, Wiki tab | AI-generated proposal enters Inbox; edit/approve commits it; discard removes it; accepted cache/search works after rebuild; query/passage prefixes and 2048D vectors are verified |
| **7 — Windows switch** | Move to the Windows work machine; verify backend + Avalonia shell + Blazor UI unchanged; platform-specific config paths (`%APPDATA%`, `%LOCALAPPDATA%`), Credential Manager secrets | Eva runs on Windows with the Linux implementation intact |
| **8 — Windows capture & audio** | `IScreenCaptureProvider` WGC implementation, `IAudioCaptureProvider` (NAudio/WASAPI mic + system-audio loopback), screen-recording toggle, full 60 s automatic worklog tick (stage 0 window titles + stage 1 WGC snapshots), Screen attachment button, Partial-screenshot overlay (shell) + backend crop | 60 s tick stable over a workday; region capture works; VRAM policy holds |
| **9 — Windows providers** | M365GraphProvider (MSAL + Graph: mail/Teams counters, Copilot chat, wiki entry creation), GitHubCopilotProvider; provider selection by platform/config; Graph-based action handlers (`mail.draft`, `teams.draft`) | Counters live; Copilot question answered with M365 context; wiki proposal enters Inbox and an approved entry is committed; GitHub Copilot chat works |
| **10 — Requests pipeline & skills (SPECS2 integration)** | Request domain in the vault (§6.10): pointer workflow folders, data folders (`metadata.json`/`request.md`/`log.jsonl`/`action-NN.md`/`attachments/`); config-driven adapters (`graph`/`jira`/`manual`/`custom` first) with `externalId` dedup + `.seen.json`; skill contracts (`skills/*/Skill.md`, `Agents.md` policy) + 1:1 migration of the existing handlers; **immediate replacement** of the todo-proposal / wiki-inbox / voice-suggestion stores by the pipeline; Blazor Requests tab (refine/approve/reject); attachments with size limit + path validation; counter tiles = `01-Requests` backlog (§5.6). Cross-platform — verified on Linux with mock/graph-fake adapters; real Graph traffic verified on Windows | An incoming item (mock adapter + manual) travels requested → proposed → approved → executed with a complete `log.jsonl` trail; a new task type works with only `config.json` + `Skill.md` (no code); restarting mid-flight loses nothing and duplicates no side effect; legacy pending proposals migrated |
| **11 — JIRA integration** | JIRA client (REST v3, PAT: counters, issue create/transition/assign, sprint context), `jira` adapter task types (`JiraTickets`, `RoadmapReady` via JQL config), `jira.create_issue`/`jira.comment` skills, Roadmap Ready counter tile | **A new Jira task type runs with only `config.json` + skill files — proving §6.10 extensibility**; todo suggestion executes end-to-end (JIRA issue created) |
| **12 — Polish & distribution** | Inno Setup installer, code signing, i18n EN, offline installer, error handling, docs | `Eva-Setup.exe` installs cleanly on the target machine |

### 14.1 Change request program (2026-12-25 — `CHANGE_REQUESTS.md`)

The user's change requests restructure UI + recording + worklog (binding spec: §5, §6.1, §6.5, §6.10 above). **Decision: the redesigns land BEFORE the JIRA/GitLab adapters** — those subtabs ship as honest "not configured" placeholders first; real adapters follow. GPU STT is implemented here and verified on the Windows work machine (§8 discipline unchanged).

| Wave | Content | Definition of Done |
|---|---|---|
| 1 | Chat draft bug (prompt remains in text field after send); STT GPU seam (`voice:stt:device`); streaming TTS (sentence-pipelined playback) | Bug reproduced + fixed + regression test; sidecar reports active STT device; TTS first audio before full synthesis; pytest + xUnit green |
| 2 | Template system removed (API/vault/UI; flows re-pointed); new capture & attachment model: ● record → attachment, 📷 screenshot, ◎ bullseye (10 min audio ring + 10 s screenshot ring, RAM-only), attachment list API + 📎 popup | Templates gone (no dead routes); record/screenshot/bullseye round-trip through the attachment API; harness checks rewritten |
| 3 | Worklog overhaul: interaction logging, inactivity logging, 10-min idle capture (5-day retention, outside vault), optional Jira ticket field | Entries of every kind appear in the WorkLog API/UI; prune works; Jira field editable |
| 4 | Widget redesign (§5.1/§5.2): icon row + green dots, ● 📷 ◎ 📎 + ▷ ▾ ⚙, ✕ minimize, □ maximize, resizable growing text area, cache pickers, fixed prompt list | New layout renders per §5.1; all controls drive the real APIs; ui-review SHIP |
| 5 | Blazor redesign (§5.5): no title; tabs Requests/Chats/Wiki/WorkLog; Requests subtabs per task type with NN counts; horizontal split; per-file detail tabs; Todo dissolved into `ToDo` subtab (+ migration of the `todos/` store) | Tab order + subtabs per §5.5; todo quick-add/status/Do-it work from the subtab; ui-review SHIP |
| 6 | New task types: `GitLab`, `ToBeDocumented`, `WorkLogSubmission` (daily collector, proposal, action-01/02 skills — handlers honest stubs until Wave 7) | A `WorkLogSubmission` request is created daily from the worklog with proposal + two actions; extensibility criterion holds (config + Skill.md, no code) |
| 7 | JIRA adapter (JQL config, saved views, `jira.create_issue`/Tempo worklog submission) + GitLab adapter (MR/branch collectors); WorkLogSubmission actions wired | A new Jira task type runs with only `config.json` + skill files; Tempo submission works for a ticket-tagged day — real traffic verified on Windows |
| 9 | Widget compaction + UX feedback (user 2026-12-25): full icon set always rendered, 2×2 capture/right grids per the §5.1 sketch, compact spacing + smaller default window, no-scrollbar actions dropdown, glyph optical centering | Fresh-vault icon row complete; grids per §5.1 sketch; all actions fit without a scrollbar at 380×240; ui-review SHIP against the compact bar |
| 8 | Full-program QA: complete harness run, ui-review of both surfaces, code-review sweep, known-weakness report | QA PASS with no CRITICAL/MAJOR defects |
| 10 | Post-program widget UX round 2 (user feedback 2026-12-25): resize on every edge + corner, default height hugs content, bottom-right startup placement, drag-anywhere (threshold-based), 🎤 mic→STT→prompt button, ▾ Speech-to-text action | Every edge/corner resizes; the default window hugs its content with no dead space; the widget opens bottom-right; dragging from any control works while clicks still fire; mic→text and attachment-transcription round-trips proven; harness + ui-review SHIP |

**Execution order: 1 → 2 → … → 7 → 9 → 8** — Wave 9 runs after the adapters and BEFORE the final QA, so the final QA covers it (the wave numbers follow CHANGE_REQUESTS.md; the table is execution-ordered, not numeric-ordered). **Wave 10 is a post-program feedback round:** it executes after the closed program (commits `26ee250`…`03cda81`) with its own review + QA gate.

Phase 11 (JIRA) of the original table is superseded by Wave 7; Phase 12 (Polish & distribution) follows the program.

---

## 15. Risks & Verification Points

| # | Risk | Mitigation / Verification |
|---|---|---|
| 1 | **VisionPsy2 license:** Apache 2.0, but marketing wording "for research and education" | Check the license text; clarify before corporate distribution. Fallback: any other llama.cpp-native VLM behind the same `IVisionProvider` |
| 2 | **VisionPsy2 very new (12/2026):** llama.cpp support version, German quality | Pin the llama.cpp release; golden-file tests with real DE/EN screenshots (Phase 0) |
| 3 | **Graph Copilot Chat API is `/beta`** (MS: not supported for production) | Label the feature experimental/optional; core features (worklog, todos) do not depend on it |
| 4 | **Admin consent + Copilot license** on the corporate tenant | Clarify with IT early (Phase 9); until then Mock/other providers |
| 5 | **Libra-TTS young** (vendor benchmarks only, German unverified) | Pin revision; own-ears test with German sentences; Piper as fallback engine in config |
| 6 | **faster-whisper turbo on CPU** (if GPU path has issues) | Measure latency in Phase 3; int8; sidecar lifecycle tuned |
| 7 | **sqlite-vec extension loading** in Microsoft.Data.Sqlite | Verify; fallback BLOB + manual cosine similarity (corpus is small) |
| 8 | **VisionPsy2 as the only text-extraction path** (no Windows.Media.Ocr fallback) | Golden-file tests (§13) measure extraction quality on DE/EN screenshots; if quality is insufficient, add an OCR engine behind the same interface later |
| 9 | **VRAM coexistence (8 GB):** VLM + local chat LLM | ModelManager coexistence policy (§8); prefer smaller chat model or eviction |
| 10 | **PyInstaller false positives** (antivirus) | Code-sign the sidecar exe; publish hashes |
| 11 | **.NET 10 Avalonia single-file publish** | Test early (self-contained, `PublishSingleFile`); two-file publish as fallback; verify tray (StatusNotifierItem) and always-on-top on the target Linux compositor (KDE: window rules as fallback) |
| 12 | **Continuous mic/system-audio recording in corporate environment** | Off by default, visible indicator, transcripts local; check meeting-recording policy (open question) |
| 13 | **Nemotron embedding license and provenance** | The selected GGUF repository is an independent conversion under OpenMDW-1.1, not an official NVIDIA GGUF release; verify the license for Eva's deployment and retain the repository revision, SHA-256 and notices |
| 14 | **Attachment vault growth + third-party data in incoming mail (Phase 10, §6.10)** | Incoming request attachments are committed to Git like every vault record. Mitigations: per-task-type size limit (default 25 MB, placeholder note instead of the file), retention/pruning config, path validation in the executor; §6.1 RAM-only stays scoped to captures. Revisit compression of data folders older than one year (SPECS2 §7.4) if the vault grows |
| 15 | **Idle-capture screenshots on disk (CR 2026-12-25, §6.1)** | The only persisted-screenshot feature: stored outside the vault, 5-day prune (startup + daily), never committed to Git, visible recording indicator. If corporate policy rejects it, the feature gate (`worklog:idleCapture:enabled`) turns it off without touching interaction logging |
| 16 | **Ring-buffer memory (bullseye)** | 10 min audio (~19 MB at 16 kHz mono) + ~60 downscaled screenshots (≤1024 px) is bounded and RAM-only; caps are config-bound and enforced at insert time |

---

## 16. Decision Log (ADR summary, 2026-12-19)

| Decision | Rationale |
|---|---|
| **Execution-time body fallback for empty body-like action fields (2027-01-01; §6.8/§6.10)** | A ReviewApp action whose payload body-like field was left EMPTY lost the "what to document" information — a mail request's `request.md` carries the FULL body (≤ 64 KB). The executor's handler bridge (the one synthesis point shared by the 03-scanner and the direct chat/reminder execution) now resolves the sibling `request.md`'s `## Body` from the action's OWN data folder at execution time and injects it into the empty field(s): one source of truth, no 64 KB duplicated per action, never stale. **Body-like = the field-schema free-text MULTI-LINE types** (`textarea`/`markdown`) — a schema marker, not a naming convention; the single-line `text` type is excluded (titles/subjects carry a label, not the content) and a skill WITHOUT a field schema keeps its raw payload (no marker, no guessing). User-filled values are NEVER overwritten (byte-identical payload path); the persisted `action-NN.md` is never rewritten (execution-time resolution only, audited as `action.body_resolved` with field + UTF-8 byte count, actor `executor`). The injected value always survives the handler's own validation — schema `maxLength`, per-handler body caps (`todo.create`/`text.copy` 8 KB, `jira.create_issue` 32,000 — JIRA Cloud's REMOTE description cap; the handler caps its own body at the same number too, review M1, else the 64 KB vault cap) and an exact whole-payload fit for handlers validating `proposal.Body` itself (`teams.draft` ≤ 1000) — with the explicit truncation marker INSIDE the cap; a payload carrying the key on MULTIPLE lines is malformed for the bridge's last-wins parse → the field is skipped (honest empty, no false audit event, review m1); missing/unreadable/body-less `request.md` → the field stays empty and the handler's existing behavior applies (throttled warning, never a crash). The UI prefill round must recognize the SAME fields (schema-driven, not name-driven) |
| **Chat Fetch URL: bounded same-origin navigation, Eva-hosted HTTP (2027-01-01; §6.3/§9)** | Set `llm:githubCopilot:webFetchEnabled=true` on Windows with Eva's signed-in GitHub provider and installed Copilot CLI, or `llm:openaiCompat:strataWebFetchEnabled=true` on Linux with the private numeric-loopback OpenAI-compatible Strata endpoint and installed CLI. Neither switch enables search; Strata fetch needs no Tavily key. Each fetch-only turn has a separate locked-down SDK profile with only `eva_web_fetch` allowed, RAM-only session state, and the same authenticated loopback BYOK relay on Strata as search. `webFetchUrl` (2,048 chars max) must match the one distinct explicit URL in the current message. Ordinary Send authorizes up to six sequential GET attempts; the starting URL must succeed before the model can request a same-origin follow-up. No redirects or cross-origin requests. HTML extraction can provide a bounded list of same-origin links to preserve navigation and pagination. Missing per-run authorization returns 403; unsupported or incompatible turns and mismatched or invalid URLs return 400 before SSE; DNS/HTTP blocks are tool failures. User-initiated text only, without attachments, wiki drafts, action confirmations or implicit wiki grounding; plain chat and search are unchanged. Fetch: 10 s per attempt, 32 KiB headers, uncompressed `text/plain`/`text/html` up to 256 KiB, up to 12,000 characters of UTF-8-decoded text plus a truncation marker; 90 s overall turn deadline. No file tools, arbitrary tool access or active page content. |
| **tinyasr = default STT engine (2026-12-31)** | User decision: tiny CPU-only engine (RTF ~0.02, ~46 MB RAM, no VRAM), perfect German sample, built-in punctuation, true streaming. nemotron/whisper stay selectable fallbacks (batch only). en pack `en-es-it-pt` chosen over `en-ru-uk`: smaller, WER 0 on both in a 3-sentence TTS check |
| **tinyasr licence flag** | The PyPI wrapper `tinyasr` (yshalsager) is GPL-3.0-or-later; engine + models are Apache-2.0. Used only as a pip dependency of the separate sidecar process (HTTP/WebSocket boundary, no linking into the .NET core); lead decision, user informed. Revisit before any distribution (Phase 12) |
| **Live STT over WebSocket** | Chosen over chunked HTTP: `ClientWebSocket` on the .NET side, uvicorn+`websockets` on the Python side, full duplex. Batch endpoint stays as fallback and for non-streaming engines |
| **One shared voice language `voice:language`** | STT + TTS follow one en/de setting (default **en**, user decision 2026-12-31; Deutsch selectable in the widget; runtime-changeable, no restart); the TTS voice is a separate setting `voiceName` (default nina, Omar selectable) - no automatic language->voice mapping; replaces `voice:stt:defaultLanguage` / `voice:sidecar:defaultLanguage` (legacy keys only used without the shared setting). Not coupled to the UI language |
| **Windows-first, Linux-ready** | Windows is the target; all logic in a cross-platform .NET 10 backend; the Avalonia shell is cross-platform too (same widget code on Windows and Linux) |
| **Minimal Avalonia shell + Blazor browser UI** | Avalonia only for tray icon + always-on-top widget; the maximized view (4 tabs) is Blazor served by the backend — written once, reused unchanged on Linux |
| **Server renders, shell displays (thin-client widget)** | The widget contains no business logic: the backend renders state via REST/SSE, the Avalonia shell displays it and sends commands — the same API the Blazor UI uses, so widget and maximized view can never drift apart |
| **Avalonia instead of WPF for the shell** | Cross-platform (Windows + Linux from one codebase), Skia-rendered (identical look everywhere), frameless/always-on-top/transparent windows first-class, small footprint (~few MB, no Electron-style runtime); KDE honors always-on-top via `Topmost=true` or window rules |
| **Capture & audio in the backend** | Browser capture (getDisplayMedia/getUserMedia) can't run the 60 s background pipeline reliably and is Windows-limited for system audio; backend capture (WGC/WASAPI) works headless and maps cleanly to Linux equivalents (PipeWire/portal) |
| **Meeting audio: microphone + system audio, explicit opt-in** | Audio→TODO is a v1 capability for meeting audio. The backend captures microphone plus default render-device loopback when **Include system audio** is enabled; the setting is off by default because corporate recording policy and consent may apply |
| **Screen capture: WGC + PipeWire ScreenCast, two implementations behind one interface** | No cross-platform pixel-capture path exists — Wayland blocks global framebuffer access by design (a transparent overlay only shows its own pixels). `IScreenCaptureProvider` is shared; the pixel source is WGC on Windows and the PipeWire ScreenCast portal on Linux (XFixes on X11). One consent per session on Wayland, then unlimited snapshots for the 60 s tick |
| **VisionPsy2 as the only text-extraction path** | One VLM path on all platforms; drops the Windows.Media.Ocr dependency and its language-pack risk |
| **LLM providers: M365 Graph + GitHub Copilot + OpenAI-compatible** | M365 Copilot is Windows-only (corporate tenant); GitHub Copilot and any OpenAI-compatible endpoint work on both platforms; provider selection by platform/config |
| **Chat web search: per-turn opt-in, platform/provider pinned (2026-12-31; §6.3/§9)** | `POST /api/chat/stream` accepts `webSearch` (default `false`); `GET /api/llm/status` exposes top-level `supportsWebSearch` for the selected provider. Only explicitly opted-in text chat without attachments is eligible (no wiki drafts, images, confirmations, or background work); search turns omit implicit wiki grounding, but retain chat history. Unsupported requests return 400 before streaming; no cross-provider fallback. **Windows:** set `llm:githubCopilot:webSearchEnabled=true` and use the selected GitHub provider, installed Copilot CLI, and Eva's authenticated OAuth token. Separate CLI process/profile with only `github-mcp-server/web_search` allowlisted, RAM-only session state and reject-all manual callback. The verified CLI 1.0.130-12 / SDK 2.0.16 internal search does not invoke that callback; the turn opt-in authorizes model-written queries without a separate prompt per query. **Linux:** set `llm:openaiCompat:strataWebSearchEnabled=true` to identify the configured loopback OpenAI-compatible endpoint as private Strata; supply `TAVILY_API_KEY` and the installed Copilot CLI. Only opted-in turns use SDK BYOK completions against Strata (CAPI off, no GitHub sign-in, no synthetic model key); plain chat stays on direct HTTP. The only custom search tool searches fixed `https://api.tavily.com/search`: basic search, up to three calls of at most 400 characters, up to three title/URL/snippet hits per call, no redirects, raw content or extras, 10 s per call, 90 s search-turn deadline. Only model-written queries and the Tavily credential leave Eva for Tavily; the key is removed from the startup environment before configuration/child launch, never sent to the CLI/model or logged. Windows GitHub chat/queries are sent to GitHub Copilot. Search profiles do not allow page fetch, file tools, or arbitrary tool use. |
| **llama-server as local runtime** | Single binary, OpenAI-compatible HTTP API, supports VisionPsy2 GGUF + mmproj; Eva controls lifecycle |
| **Dedicated Nemotron embedding model** | Nemotron-3-Embed-1B-Q4_K_M-GGUF provides one 2048D normalized text vector per input; fixed model/revision, query/passage prefixes, full rebuild on model change |
| **VisionPsy2-850M Q4 + mmproj** | ~578 MB, Apache 2.0, official GGUF, #1-below-4B benchmarks, fits the 8 GB VRAM budget |
| **Heuristic stages before VLM** | Accuracy, privacy ("reads window titles" ≠ "takes screenshots"), speed |
| **Libra-TTS + faster-whisper behind a stateless HTTP sidecar** | Most mature paths for DE voice; HTTP contract keeps the sidecar replaceable later |
| **M365 direct via Graph (MSAL)** | Official API, streaming available, no intermediary; conversation semantics mapped to Eva |
| **Git vault + SQLite/FTS5 cache (+ sqlite-vec)** | The Git data repository is the durable source of truth; SQLite is a rebuildable local index, FTS5 is included in Microsoft.Data.Sqlite |
| **Wiki inbox for AI-generated entries** | AI output is proposal-grade and can hallucinate or be low quality; drafts remain isolated in `wiki/inbox/` until user approval, preventing unreviewed entries from entering search or chat grounding |
| **Inno Setup + runtime model download** | Slim installer, current models; offline variant available |
| **Compact always-on-top widget + maximized 4-tab view** | User's explicit UI spec: counters, attachments, editable templates, one-line prompt, recording toggles, TODO/WorkLog/Chat/Wiki tabs |
| **English by default, German optional** | English is the default for UI, STT/TTS, worklog and chat; German available as a setting (i18n resources from day one). **Superseded for STT (Wave 1 addendum, 2026-12-25): the STT default is `auto` (engine language detection; response reports the DETECTED code) — see the "Nemotron 3.5 ASR" row below; TTS keeps the concrete-language default** |
| **AI agent team for development** | Lead orchestrator + 7 subagents — read-only verifiers (`qa`, `ui-reviewer`, `code-reviewer`) and domain engineers (`platform-engineer`, `backend-engineer`, `ui-engineer`, `voice-engineer`). Workflow in `AGENTS.md`, roles in `.opencode/agents/`, phase prompts in `prompts/` — kept outside this spec so it stays tool-agnostic |
| **Nemotron 3.5 ASR as the default STT engine (Wave 1, 2026-12-25)** | Community fp16 ONNX export of `nvidia/nemotron-3.5-asr-streaming-0.6b`: WER 0.0137 vs the PyTorch reference, ~3.8× realtime on CPU, numpy+onnxruntime only (no PyTorch), built-in auto language detection; faster-whisper large-v3-turbo stays the config-selectable fallback. CPU-only enforcement (§8 — Strata owns the dev GPU); weights NVIDIA OpenMDW-1.1 + engine Apache-2.0 attribution in `sidecar/voice/vendor/`. **Addendum:** STT default language becomes `auto` (configurable to en/de) — detection report, not invented codes; measured caveat: Nemotron's `<xx-XX>` tag is sparse on SHORT utterances (probe 2/7; ≥2 sentences reliable; whisper native detection reliable) — transcript quality unaffected (cross-engine similarity 0.989–0.992); TTS untouched (concrete languages only) |
| **Gapless streaming TTS: continuous player + frame-level blocks (Wave 2+3, 2026-12-25)** | Wire protocol unchanged (RIFF-framed WAV chunks per synthesizable unit); backend plays ONE continuous `pw-cat` stdin player per read (WasapiStreamPlayer analog on Windows) with a start cushion (`voice:sidecar:playbackPrebufferMs`, default 750 ms); Libra-TTS pinned to `threads=8` (measured RTF 0.913 = 1.10× realtime, `EVA_TTS_THREADS` forwarded). Wave 3 replaces per-sentence chunks with **frame-level blocks** (`libra_stream.py`: 4 frames = 320 ms, generate+decode loop 1:1 vs the pinned `libra_tts` ONNX backend, online trim replicating `end_run_on` sample-exactly; engine lock held for the generator lifetime → concurrent streams serialize, client disconnect releases via `finally`). Measured (DE 7-sentence reference, electrical loopback capture): first audio ~2.9 s → ~1.0 s, worst gap 3.97 s → 0.94 s, total silence 8.7 s → 5.46 s. **Known limitation (user-accepted):** the residual ~0.5–0.9 s gaps at utterance transitions are a lookahead problem — RTF ≈ 1.0 under player backpressure leaves no accumulation headroom; pre-buffer tuning (750→2000 ms) measurably does NOT reduce them (only adds start latency). A sidecar-side per-utterance lookahead (synthesize N+1 while N plays) is the only structural fix — deferred; Piper was rejected by the user as a fallback (voice quality). |
| **TTS default language `de` (Wave 4, 2026-12-25)** | `voice:sidecar:defaultLanguage` defaults to `de` (unknown/empty values degrade to `de`; the sidecar contract still receives only concrete `en`\|`de`). **Empirical basis (user test, 2026-12-25):** DE conditioning reads English text correctly (test sentence: "I am speaking English only. Let's see what the output is if I select German"), while EN conditioning degrades German text to unnatural English-sounding German — so `de` is correct in both directions for this user's EN/DE mix; `en` stays a per-request manual override (widget items send explicit `de`/`en`; the widget fallback and the backend default both use `de`). **Rejected alternatives:** (a) the library's `lang="auto"` — `libra_tts`' `sentence_language` is script-based and documents "Latin script = English", so German text would be phonemized as English (dead end, verified in the pinned source); (b) Eva-side en/de text detection (umlaut/function-word scoring) — unnecessary complexity once DE conditioning proved correct for English text too, and a misdetection would reproduce exactly the bad-output complaint it was meant to fix. **Asymmetry with STT:** STT keeps `auto` (model-based language detection is reliable there); TTS has no reliable auto mode, hence a fixed sensible default. |
| **Feature scope: worklog, voice, M365 chat, JIRA, Wiki, Todos, scheduler, widget UI** | Confirmed v1 feature list; Wiki and Todos are separate areas |
| **Roadmap Ready Tracker: MP sprint tickets with Epic + active OnRoadmap Initiative** | Project `MP`; current sprint via `openSprints()` on the configured board; ticket must have an Epic Link, and the Epic's Parent must be an Initiative labeled `OnRoadmap`; the Initiative must be active by its start/end dates. Board ID and date fields remain to be checked on Windows |
| **Teams counter: unread messages** | The `Messages to answer` counter counts unread Teams messages |
| **M365 cloud traffic is opt-in per kind (Phase 9)** | `m365:enabled` for any use, `backgroundPolling` for counter queries, `backgroundCalls` for Eva-initiated Copilot prompts; all default off |
| **M365 chat is stateless per request (Phase 9)** | Replaces the `conversationId` ↔ Eva conversation mapping: the vault stays the only history and no Graph conversation id is stored |
| **`teams.draft` is a deep link (Phase 9)** | Graph offers no draft for Teams messages; posting would mean sending. The text is part of the URL (visible in browser history), capped at 1000 characters |
| **Counter todos carry numbers only, one open per category (Phase 9)** | `project` = counter id; increments update the open counter todo with the current number instead of adding more (no flooding); a new one once it is done. No sender, subject or text. No baseline across sources or accounts (`counters.source`, schema v6). **Superseded (Phase 10E-c):** the counter tiles are pipeline backlog counts — increments no longer create todos; see "Counter tiles = pipeline backlog, implemented (Phase 10E-c)" |
| **Draft actions are never confirmed blind (Phase 9, §9)** | Recipients and full text are shown and a second click is required; the chat confirmation only previews. Model-supplied recipients are kept only if written in the todo; drafts are proposed and executed only when enabled |
| **Counter click opens the filtered TODO list** | Widget tile → `/?project=<counter id>` in the maximized view (replaces the source-app deep link for now). **Superseded (Phase 10E-c):** the tile click targets the Requests tab (§5.5 Tab 5) filtered to the task type (§5.6); the deep link follows in 10E-d — see "Counter tiles = pipeline backlog, implemented (Phase 10E-c)" |
| **Action-handler registry: all v1 handlers in scope** | `jira.create_issue`, `wiki.create_entry`, `todo.create`, `todo.schedule_reminder`, `mail.draft`, `teams.draft`, `text.copy` and `url.open` are all v1 candidates; implementation order remains phase-dependent |
| **Provider priority: GitHub Copilot + M365 Copilot; Azure OpenAI is not primary** | Windows primarily uses GitHub Copilot and M365 Copilot; Azure OpenAI is not assumed to be available |
| **Image attachments: metadata-only in vault + thread, thumbnails deferred (Phase 2, 2026-12-21)** | §5.5 mentions "attachment thumbnails" but §6.1 forbids persisting image data — the vault stores only kind/mimeType/sizeBytes and the thread renders a metadata chip. RAM-only thumbnails for the just-streamed turn are a possible later polish; persisting image bytes is out. |
| **Template placeholder rendering lives in the backend (Phase 2)** | "Backend renders, shell displays": `TemplateRenderer` + `POST /api/templates/{id}/render` is the single substitution implementation; widget and Blazor must never re-implement it, so previews and sent prompts can never drift. |
| **Chat send carries rendered text, not templateId (Phase 2)** | Clients pre-fill the prompt from the backend-rendered body and send plain text; sending `templateId` alongside would make the backend re-render already-rendered text (double substitution). WYSIWYG is preserved; the API field stays for future server-side attribution. |
| **Vault commit granularity: one commit per completed chat turn (Phase 2)** | The user message is written without a commit; the completed assistant answer commits the turn — bounded batches per §6.7. A cancelled or failed turn persists no assistant message at all (crash-safe: uncommitted files are flushed at startup). |
| **M365 Copilot license present, admin consent pending** | The Copilot license exists; admin consent will be requested only when the project is proven useful |
| **JIRA: project MP at https://jira.bottomline.tech** | Project `MP`; JIRA Cloud vs. Server/Data Center, auth mode, board ID and initiative date fields remain to be checked on Windows |
| **Git data vault: new Eva-Data repository** | Initialize a new repository named `Eva-Data`; use the directory structure and conventions from §6.7 |
| **Counter click: filtered Todo List** | Clicking a counter switches to the Todo List and filters it by the counter category; every counter increment creates a Todo entry assigned to that category. **Superseded (Phase 10E-c):** same decision as "Counter click opens the filtered TODO list" above — the tile click targets the Requests tab filtered to the task type (§5.6, deep link in 10E-d) and increments no longer create todos — see "Counter tiles = pipeline backlog, implemented (Phase 10E-c)" |
| **Continuous recording: consent-based opt-in** | Recording is allowed with explicit consent; the setting remains off by default and the UI shows recording status |
| **Templates: full CRUD per §5.3 (supersedes earlier "settings.json only")** | §5.3 defines an editable dropdown (add/edit/delete/reorder + "New template…"); the 8 defaults are seeded from code, user templates are stored durably in the Git vault (`templates/`) and mirrored in the rebuildable SQLite cache. The earlier "settings.json only, no CRUD" decision is withdrawn — it contradicted §5.3 and the Phase 1/2 missions |
| **SQLite cache lives outside the vault** | Cache DB at `LocalApplicationData/Eva/eva-cache.db` (per-platform data dir), not `vault/.eva/index.sqlite` as sketched in §6.7; keeps the durable vault clean and the cache trivially deletable/rebuildable |
| **No `.eva/lock` file lock (Phase 1)** | Single-process app: writes are coordinated by an in-process per-vault semaphore + atomic tmp+rename; the `.eva/lock` file from the §6.7 sketch is deferred until a second writer exists |
| **`EvaRectangle` instead of `System.Drawing.Rectangle` (§7)** | Cross-platform net10.0 without Windows-only drawing assemblies; same semantics (x, y, width, height) |
| **GitHub Copilot: browser OAuth like OpenCode** | Use the browser/GitHub-Copilot login flow like OpenCode for the corporate GitHub account. SDK vs. direct API vs. LiteLLM proxy remains an implementation decision |
| **GitHub Copilot through the official SDK and the user's CLI (Phase 9, 2026-12-23)** | `Microsoft.Copilot.SDK` 2.0.16 (MIT, published by GitHub) is the documented route; no direct calls to undocumented Copilot endpoints, no LiteLLM, no borrowed client ids or editor headers. The CLI runtime is proprietary and is neither downloaded nor shipped (`CopilotSkipCliDownload`); Eva drives the installed CLI. 1.x of the SDK (`GitHub.Copilot.SDK`) cannot talk to current CLIs (protocol 3 vs 4) |
| **Copilot sign-in: user-registered OAuth app with device flow only (Phase 9)** | Replaces the 'like OpenCode' wording: OpenCode's client id is not ours to use. The CLI's `copilot login` cannot be reused: that needs the user's `~/.copilot` and keychain, while Eva isolates the runtime in its own home with the keychain disabled (SDK `Empty` mode); a token stored by the CLI there would be plaintext. Tokens (and refresh tokens) live only in the credential store (`ISecretStore` write/delete, no plaintext fallback) |
| **Copilot is plain chat only (Phase 9, §9)** | No tools; every permission request rejected; no MCP servers (built-in one disabled), skills, plugins, extensions, repository or user hooks, instruction discovery; session and runtime telemetry and runtime logging off; `COPILOT_*`, `OTEL_*`, `GH_*`, `GITHUB_*`, `NODE_OPTIONS` stripped from the CLI's environment (proxy variables pass); CLI in Eva's kill-on-close job. Earlier turns travel as a transcript inside one prompt; temperature/max-tokens are not supported by the SDK |
| **Copilot session state stays in RAM; no images (Phase 9, §6.1)** | The SDK's `SessionFs` serves the event journal, workspace and temp files from memory; Eva's own Copilot home/tmp are emptied at startup. Verified with the real CLI 1.0.126 against a loopback fake model: no chat text in any file under Eva's data directory during or after a turn. That does not cover the Copilot API path or image attachments, so `SupportsVision=false` and images are rejected. Revisit only with proof for that path |
| **Background LLM calls to Copilot are opt-in (Phase 9)** | `LlmRequest.Background` marks calls Eva makes on its own; Copilot refuses them unless `llm:githubCopilot:backgroundCalls=true`. Other providers are unchanged |
| **Blazor: interactive server-side rendering via SignalR** | The maximized view is served by the same local backend process; server-side rendering avoids separate WASM hosting and keeps the REST/SSE contract shared |
| **Linux dev (Phases 0–6): Eva model runtimes CPU-only** | The dev GPU is occupied by the user-managed Strata server (the OpenCode team's model, ~14.6 of 16 GB VRAM; ~128 GB RAM). Eva starts its own llama-server instances (VisionPsy2, local chat LLM) with `-ngl 0`; Nemotron/faster-whisper/Libra-TTS are CPU-based by default anyway. Phase 0 records CPU latencies; the GPU-based targets (§8) are re-validated on the Windows target from Phase 7/8 |
| **Image library: SkiaSharp 4.159.0 (MIT), pinned (Phase 3)** | Image downscaling (§5.2 ≤1024 px) needs a cross-platform decoder. SixLabors.ImageSharp rejected: Split License requires a paid commercial licence for closed-source for-profit use ≥$1M revenue, 4.x enforces a build-time licence key, 3.1.x carries high-severity advisories. SkiaSharp is MIT with no advisories; pin 4.159.0 (its ref assembly omits `SKFilterQuality` — use `SKSamplingOptions`; Linux native assets must be referenced explicitly) |
| **`IVisionProvider` surface: ClassifyAsync + ExtractTextAsync (Phase 3)** | Refined from the §7 v1 draft (`DescribeAsync(VisionRequest)`) to the two real §5.3 consumer flows: worklog stage-1 classification (§6.1 schema) and template-6 text extraction, plus `IsAvailable` for the §13 MockProvider gate. The old draft surface was unreferenced |
| **CatmullRom-cubic as the LANCZOS-equivalent downscale kernel (Phase 3)** | SkiaSharp exposes no Lanczos kernel; the spike measured PIL Lanczos3 on golden fixtures. CatmullRom-cubic is near-identical for screenshot content; deviation documented in `ImagePreprocessor.cs` and covered by dimension tests |
| **Voice sidecar runs without an API key (Phase 3)** | The sidecar binds 127.0.0.1 on a dynamic port and is stateless (no user data at rest); §6.5's contract requires no auth. The llama-server key (§6.6) protects a resident model endpoint and stays. Rationale documented in `VoiceSidecarHost.cs`; revisit if the sidecar gains stateful endpoints |
| **TTS voice/language mapping: `nina`=en default, `omar`=de (Phase 3)** | §6.5's earlier "(e.g., `omar`/`nina`)" example implied both voices suit German; the Libra-TTS card ships `nina` as the English default and `de_omar` as the German sample. Spec wording corrected; code is internally consistent (`defaultVoice=nina`, `defaultLanguage=en`) |
| **Linux idle source: KScreenLocker `GetSessionIdleTime` (ms); unavailable → NOT idle (Phase 4)** | The Phase-4 brief assumed `org.freedesktop.ScreenSaver.GetActivityTime`; this box's KScreenLocker does not expose it — introspection shows `GetSessionIdleTime` and `GetActiveTime`, BOTH returning **milliseconds** (measured +5013 ms over a 5 s interval). `GetSessionIdleTime` ("time since last user input") is the correct idle signal and is tried first; `GetActiveTime` is a last-resort fallback (it never resets on input, so it can over-report idle on long sessions). Failure (no D-Bus/timeout) degrades to **not idle**: the recording toggle stays authoritative (§5.4) — idle may only suppress ticks, never invent activity. Transport: one `qdbus` subprocess per probe with a hard timeout; no new DBus package dependency earns its keep |
| **Stage-1 X11 auto capture defaults OFF: `Worklog:Stage1Capture=false` (Phase 4)** | XGetImage is broken on this machine class (Phase-0 spike finding, `spike/REPORT.md`), and the Wayland pixel path is the PipeWire ScreenCast portal (detection + honest degradation only in Phase 4 scope). The flag flips the capability seam where capture is known to work (a future X11 fix; Windows WGC in Phase 8); until then the snapshot call is an honest, logged-once null. Stage 0 on X11 (window titles/processes via libX11 `_NET_ACTIVE_WINDOW`/`_NET_WM_NAME`/`_NET_WM_PID` + `/proc`) WORKS and stays the privacy-friendlier primary source (§6.1); Wayland/unknown sessions degrade stage 0 visibly per §6.2 instead of faking window contexts |
| **Stage 0 collects title + process only — window class dropped from §6.1 (Phase 4)** | The §6.1 stage-0 box earlier listed "window class" alongside title/process, but the binding persisted-fields list omits class and no consumer (rule engine, Work Log tab, export) uses it. Spec box corrected to "foreground window title + process name"; collecting `WM_CLASS`/window class would add a third property read and a persisted field for zero current value. Revisit only if a rule-engine matcher or UI filter ever needs it |
| **Xlib I/O errors are process-fatal by design; X11 stage 0 opens/closes the connection per tick and installs a custom IO error handler (Phase 4, review M2)** | Xlib's default I/O error handler calls `exit(1)` on a socket error (X server crash / GPU driver reset) — no managed `catch` can intercept it, so a cached long-lived `Display*` would violate the "never throws / loop survives" contract process-wide (no graceful-shutdown flush, no singleton disposal chain, uncommitted vault changes). Eva minimizes the window (a local-socket `XOpenDisplay` is ~1 ms against a 60 s tick: every `TryGetForeground` opens → reads → `XCloseDisplay`s, nothing is cached; the 30 s open backoff + log-once semantics are preserved) and makes the death diagnosable (a custom `XSetIOErrorHandler` delegate, pinned in a static field for the process lifetime, logs the cause to app.log before exiting). No managed catch can prevent it |
| **Action outcomes live on the todo record, not a separate §6.7 table (Phase 5)** | The §6.7 sketch implied a standalone `todo_actions` table, but no code path ever wrote one. Actions are instead an `actions:` frontmatter entry on the todo's vault file (a JSON flow sequence — valid YAML, one physical line, every string escaped by System.Text.Json), mirrored into rebuildable SQLite rows. The vault file stays the source of truth and human-editable; the cache is disposable. Execution outcomes (status/executedAt/outcomeText/error) are logged back onto the same record |
| **Wiki proposals go to `wiki/inbox/` only, `status: pending` (Phase 5)** | `wiki.create_entry` writes proposal-grade Markdown to `wiki/inbox/<yyyy-MM-dd>-<slug>-<shortid>.md` with frontmatter (title/tags/created/source/status: pending). The inbox directory is the ONLY location the handler may write (prefix-verified); inbox entries are excluded from accepted-wiki search/context until a user approves them (Phase 6 owns the approval flow). Accepted wiki paths are never touched |
| **`url.open` allows http/https only, launched as an argument array (Phase 5, §9)** | The §6.8 "open a URL/path" handler is gated to absolute `http:`/`https:` URLs: `javascript:`, `file:`, `data:`, unknown schemes and unparseable URLs are rejected with a failed outcome + warning log BEFORE the opener is reached. The opener (`xdg-open` on Linux, Windows `ShellExecute` later) launches via an argument array — never a shell string — so a hostile URL can never become a command line |
| **Chat confirmation phrase list is config-bound; unbound confirmations never execute (Phase 5)** | "ok, please do this" (§5.5) matches a config-bound list (`todos:confirmationPhrases`, EN + DE defaults ship together) after punctuation-tolerant normalization (lowercase alphanumeric words, whitespace collapsed, exact match) — adding a language is a config change, never code. A confirmation only executes the most recent PENDING action BOUND to the current conversation (via the same single-flight path as the API); an unbound confirmation executes NOTHING and returns a deterministic clarification with no LLM call. Template and attachment turns never confirm |
| **Audio→TODO capture v1: fixed ~30 s chunks + RMS trailing-silence trim — no VAD model (Phase 5, §5.4 deviation)** | §5.4 sketches VAD/silero-vad as an optional chunker; v1 ships the simpler, dependency-free design instead: the loop accumulates raw PCM 16 kHz mono and flushes at `voicetodo:chunkSeconds` (default 30), trimming the tail with 50 ms RMS windows (≈ −56 dBFS threshold, 0.4 s min-kept floor, whole-buffer-silence → empty) so a quiet ending never eats a short utterance and pure-silence chunks never reach STT. No model download, no extra latency, deterministic in tests; a silero-vad swap stays possible behind the flush seam. The chunk length is user-configurable (1–300 s) |
| **Transcripts vault shape: daily `voice/transcripts/YYYY-MM-DD.jsonl`, snake_case, audio NEVER persisted (Phase 5, §6.1/§6.7)** | One JSONL line per STT transcript (`id/started_at/ended_at/language/text` — the worklog JSONL policy), vault-first with batched commits (sync/shutdown boundaries, never per chunk) and a cache mirror (`transcripts` + FTS5 `transcripts_fts`). §6.1 is absolute: the audio itself stays RAM-only — the partial chunk buffer is dropped on toggle-off/shutdown and no `.wav` ever reaches the vault. The §6.7 v1 draft `transcripts` table (with `chunk_path`/`todo_proposal_ids`) is reshaped in cache schema v3: it shipped with no writer and `chunk_path` implied persisting audio — both dropped |
| **Voice-proposal persistence: single mutable `voice/proposals.json` (Phase 5)** | Proposals are NOT append-only JSONL: their lifecycle (pending → accepted/rejected, edits while pending) rewrites entries, so the durable shape is one JSON file (`{"proposals":[...]}`, camelCase to match the REST/SSE contract) maintained by atomic conflict-checked read-modify-write with a commit per mutation. Rebuildable into the cache `voice_proposals` table (no FKs on `transcript_ids`/`todo_id` — those link across domains and must never block a rebuild). The vault stays the source of truth |
| **Extraction watermark `extracted_at` is cache-only metadata (Phase 5)** | The transcripts table's `extracted_at` column marks what the LLM pass already saw, but it is deliberately NOT mirrored to the vault: a full cache rebuild re-imports transcripts with the watermark NULL, and the extraction pass's normalized-title dedupe (vs recent proposals AND voice todos) keeps the proposal set stable across re-processing. Losing the watermark costs one duplicate-prone LLM call at worst — never a duplicate proposal; the alternative (persisting the watermark) would put mutable bookkeeping into the durable record for no user value |
| **Config-gated E2E seam `voicetodo:e2e` — fixture WAV + optional STT override, OFF by default (Phase 5, §13)** | QA needs the FULL pipeline (chunk → STT → vault → FTS → extract → propose → accept) deterministically, without a microphone or a real sidecar. The seam replaces the mic with a fixture WAV (1 s slices, repeating) and can inject the STT answer; it rides the production code path byte-for-byte. The gate is config-bound (`voicetodo:e2e:enabled`), defaults to false, and production config never enables it — tests and demos assert exact transcript text and proposal shapes through it |
| **`IAudioCaptureProvider.CaptureMicrophoneAsync` gained an optional `MicrophoneCaptureOptions` parameter (Phase 5)** | The Talk button and the Audio→TODO rolling capture share one provider but need different sessions: Talk caps at 120 s (user-attended), the rolling loop must run until the toggle turns off. The optional parameter (call-site compatible — existing callers unchanged) lets the Audio→TODO driver request `MaxDuration = null` while merging the configured device; the external provider honors it, the fake accepts and ignores it |
| **Talk-vs-Audio→TODO collision: rolling capture yields, Talk-during-capture 409s (Phase 5, documented limitation)** | One microphone, one owner at a time (v1): the Audio→TODO loop polls `IMicrophoneCapture.IsRecording` and yields (2 s polls) while a Talk recording holds the provider — Talk always wins. Starting Talk WHILE rolling capture runs surfaces the provider's "already in progress" 409 instead of fighting for the device. The UI is expected to disable Talk while Audio→TODO is on; a mixer/queue design is deferred until a real need appears |
| **Wiki vectors: BLOB + manual cosine, no sqlite-vec (Phase 6, §15 risk 7)** | The spike proved the extension is mechanically loadable (Microsoft.Data.Sqlite 10.0.16 exposes `EnableExtensions()`/`LoadExtension()` and the bundled `e_sqlite3` exports `sqlite3_load_extension`), but only via a per-RID native `vec0` library that would have to ship beside the app and load on every connection. For a single-user corpus, managed cosine over `wiki_entries.embedding` BLOBs is dependency-free, cross-platform (net10.0 rule) and fast enough |
| **Template-3 drafts auto-save to the Wiki Inbox, never directly accepted (Phase 6)** | §5.5's draft flow ends in review: the inbox IS the approval gate — nothing AI-generated becomes searchable or chat context without an explicit user approve (one-commit inbox→accepted move). The draft turn always persists a proposal even on LLM timeout/fault (bounded 15 s, deterministic fallback), and the client receives ONE readable preview message — the raw draft JSON is never streamed |
| **Accepted wiki files: `wiki/<slug>-<idslice>.md`, frontmatter `id/title/tags/created_at/updated_at/source/context`, no `status` key (Phase 6)** | Slug frozen at creation (ids/paths never renamed on edits); the `context:` boolean is the §5.5 chat-context toggle; `status: pending` lives only in inbox files — accepted-ness is structural (location), not a flag. Approval keeps the proposal's provenance (`source`/`source_context`) on the accepted file |
| **Wiki embeddings: default OFF, provider-selectable `mock`/`nemotron` (Phase 6, §13/§8)** | `wiki:embeddings:enabled` defaults to false (the `vision:useLocalVisionOnly=false` precedent; the production default is decided in Phase 7). When enabled, `wiki:embeddings:provider` selects the deterministic `MockEmbeddingProvider` (SHA-256 token hashing → 2048 signed buckets → L2-normalized; bit-stable across runs; prefix tokens included so `query: X` ≠ `passage: X`; whitespace text → the honest zero vector) or `NemotronEmbeddingProvider` (dedicated llama-server for Nemotron-3-Embed-1B, `--embedding -c 2048 -ngl 0`, lazy spawn via ModelManager, `/v1/embeddings`, loopback guard, defensive renormalization). Disabled ⇒ no provider registers, nothing spawns, search stays FTS-only |
| **Vault commits a `.gitattributes` with `* -text` (Phase 7, §6.7)** | Git for Windows defaults to `core.autocrlf=true`; records are content-hashed, so a checkout or clone must never rewrite line endings. Committed (not local config) so clones inherit it; existing vaults get it at next startup; a user-provided `.gitattributes` is left alone |
| **Secrets: `ISecretStore` (read-only until Phase 9); Windows = Credential Manager generic credentials (Phase 7, §9)** | Precedence env var > credential store > literal user config (kept as fallback; only non-Windows source besides env). Eva never writes secrets. Target `Eva/llm/openaiCompat/apiKey`, stored by the user with `cmdkey /generic:Eva/llm/openaiCompat/apiKey /user:eva /pass` (prompts) or the Credential Manager control panel. Keys are read once, at provider creation |
| **Windows `url.open` uses ShellExecute on the re-validated `Uri.AbsoluteUri` only (Phase 7, §9)** | The default browser is a protocol registration, so ShellExecute is the OS way to reach it; no `cmd.exe`, no argument string, http/https gate twice, percent-encoding prevents quote/space argument injection |
| **Windows child processes join a kill-on-close job object (Phase 7, §6.6)** | llama-server and the voice sidecar die with Eva even on crash or task kill |
| **Windows reports no foreground window until Phase 8 (Phase 7, §6.1/§13)** | The former placeholder reported a made-up window, so a matching rule wrote invented entries into the vault. Production now reports none and the degraded state says so; `worklog:e2e:*` is an explicit, default-off test seam for the QA harness |
| **No batch files as child processes on Windows (Phase 7, §9)** | `.cmd`/`.bat` run through cmd.exe, where argument escaping does not hold; the resolver accepts only `.exe`/`.com` and the process host refuses batch files |
| **Embedding document string + `embedding_hash` idempotence (Phase 6, cache schema v5)** | §6.7's "deterministic document string" concretized as title + `tags:` line + body (CRLF→LF, blank-line collapse, first 4000 chars — fits the server's `-c 2048`); its SHA-256 (lower hex) is stored in the new `wiki_entries.embedding_hash` column. Unchanged document + unchanged model identity ⇒ never re-embed. The index identity (model id + pinned revision + GGUF SHA-256 + dims) lives in `settings.wiki_embeddings_identity`; a mismatch clears ALL vectors before any new one lands — old and new never mix (§6.7) |
| **Hybrid ranking: RRF (k=60) over FTS + cosine legs; `searchMode` is honest (Phase 6)** | FTS5 bm25 hits and cosine hits (vectors L2-normalized ⇒ dot = cosine; cos ≤ 0 filtered) fuse via Reciprocal Rank Fusion k=60 with deterministic tie-breaks. `searchMode` reports what actually contributed: `"fts"` (embeddings disabled / no vectors / query-embed failure / LIKE-degrade) or `"hybrid"` (vector leg contributed). The hit `Score` is mode-dependent (fts: bm25 ≤ 0, smaller better; hybrid: RRF ≥ 0, larger better; LIKE: 0) — clients must never compare scores across modes |
| **Real Nemotron runtime verified on llama.cpp b13558 (Phase 6, DoD)** | `nemotron-3-embed-1b-q4_k_m.gguf` (SHA-256 `9a74166f…ddfd1d`, repo revision `06df1fde…` pinned in the manifest) serves via `/v1/embeddings` with `--embedding`: 2048-dim, ‖v‖₂ deviation < 1e-8; prefix-sensitive (same text query vs passage cos = 0.843; no-prefix control 0.271 — the prefixes are load-bearing); similar ≫ dissimilar ranking (0.82 vs 0.31); warm embed 32–49 ms CPU, warm hybrid search 38–48 ms, cold create path (seed copy + hash + spawn + load + embed) ~2.2 s; server RSS ~1.3 GB (§8's ~1 GB estimate holds); graceful shutdown stops the server |
| **v4→v5 migration repairs the wiki FTS with one 'rebuild' command (Phase 6)** | The external-content FTS5 table syncs only via triggers on FUTURE writes — a legacy DB whose rows predate the triggers (or whose FTS table was missing and got created empty) would silently lose search. `MigrateV4ToV5Async` now issues `INSERT INTO wiki_entries_fts(wiki_entries_fts) VALUES('rebuild')` once per migration (idempotent, cheap for a single-user corpus) so every migrated DB leaves search consistent |
| **WGC through the raw WinRT ABI, no Windows target framework (Phase 8)** | CsWinRT needs `net10.0-windows10.0.19041.0`, which would split TFMs/output paths or add a Windows-only project that `dotnet build/test Eva.slnx` on Linux cannot use unchanged. The one-shot grab needs a handful of vtable calls, so it lives in `Services/Capture/Windows/` behind `IScreenCaptureProvider`, compiles in plain `net10.0` and is only constructed on Windows (10 2004+). Revisit if streaming capture or more WinRT APIs are needed |
| **What is captured (Phase 8, §5.2/§6.1)** | The 60 s stage-1 tick captures only the FOREGROUND WINDOW (less data than the screen, same context as stage 0). The 🖥 Screen button captures the primary monitor (`capture:allMonitors=true` stitches all), hence `CaptureScreenAsync` on `IScreenCaptureProvider`. Eva's widget/flyout are excluded from that shot with `WDA_EXCLUDEFROMCAPTURE`, set only for the duration of the capture so users can still screenshot or share Eva |
| **Region select: one overlay window per screen (Phase 8, §5.2/§6.2)** | A single window spanning monitors renders wrongly with mixed DPI. Each drag corner is converted to physical virtual-desktop pixels (`PointToScreen`), so cross-monitor and negative coordinates work; the backend grabs only the monitors the rectangle touches. Eva's windows are hidden while selecting, overlays are closed (and excluded from capture) before the grab. Selections under 8 px are ignored |
| **Windows audio through `NAudio.Wasapi` 2.2.1 in plain `net10.0` (Phase 8)** | It is netstandard2.0, so the Linux build is unchanged; WASAPI objects are only constructed on Windows. Device formats are converted by our own managed downmix + windowed-sinc resampler (unit-tested everywhere) instead of Media Foundation. `audio:provider` defaults to `wasapi` on Windows and `external` (pw-record/arecord) on Linux since 2026-12-25 — the original `fake` default is superseded by the row below; tests and QA force `fake` |
| **System audio is mixed into the microphone stream (Phase 8, §5.4)** | One 16 kHz mono stream feeds the existing STT path. The microphone drives the clock (loopback is silent-less when nothing plays; backlog capped at 1 s). A failing loopback degrades to microphone-only and says so. Talk never includes system audio. The opt-in is the persisted `includeSystemAudio` setting, controlled in the TODO tab; the widget chip reads `Audio+Sys→TODO`. No echo cancellation: speakers are also heard by the mic, and Read-aloud is part of system audio |
| **Read-aloud on Windows plays from RAM (Phase 8, §5.3)** | WASAPI default output; no temp WAV and no player process. `audio:playback=silent` for tests/QA |
| **Screenshot attachments stay in the backend (Phase 8)** | `POST /api/capture/screen` returns metadata and an id; pixels sit in a RAM store (max 4, 10 min) and are consumed by the one chat turn that references the id. Clients never receive the image; the vault gets metadata only |
| **`worklog:stage1Capture` default is per platform (Phase 8)** | Unset = on for Windows (WGC), off on Linux (XGetImage broken). No screenshot is taken while `vision:useLocalVisionOnly=false` (default); `/api/state` then reports `captureAvailable=false` with that reason. Idle on Windows = no input for `idleAfterSeconds` or a locked/disconnected session |
| **Temporary M365 test-token mode (2026-12-24, §6.4/§9)** | `m365:testTokenMode` (default off, Windows only, needs `m365:enabled`) replaces MSAL with a pasted Graph Explorer access token, held in RAM only, entered in a widget dialog (`POST /api/m365/test-token`, write-only; optional start value `EVA_M365_ACCESS_TOKEN`). Only a 401 invalidates it. A test seam, not the production flow. Limitations: short-lived token, no refresh, no local API token (another local process could set one), no broker/MSAL or app-registration validation |
| **SPECS2 (AIWorkFlow) adopted semantically, not as a four-process split (Phase 10, §6.10)** | `SPECS2.md` (repo root) describes a folder-driven workflow bus with Collector/Proposer/ReviewApp/Executor as separate processes. Eva is a single host: the FILE CONTRACT is adopted verbatim (pointer workflow folders `01/02/03`, per-request data folders with `metadata.json`/`request.md`/`log.jsonl`/`action-NN.md`, single-writer/reader ownership, atomic-rename transitions, append-only audit, restart safety) but the services run in-process (scheduler-driven, vault-first writes, SSE). Rationale: same inspectability/recovery guarantees without duplicating Eva's host, cache and UI plumbing |
| **Legacy proposal stores are replaced immediately, not run in parallel (Phase 10)** | The todo `actions:` frontmatter, `wiki/inbox/` + `wiki_inbox` table and `voice/proposals.json` + `voice_proposals` table are retired in Phase 10: every AI-proposed action lives in a request data folder (`action-NN.md`), and the TODO/Wiki/voice UI bands render from pipeline stage `02` via `request_actions`. Pending legacy proposals are migrated into request data folders; all retired stores were rebuildable or movable, so no durable data is lost. Decision rationale: one proposal machinery = one audit trail, no drift between parallel stores |
| **Skills and Agents.md live in the vault (Phase 10, §6.10)** | `skills/<Name>/Skill.md` + `Agents.md` sit in the Git vault (not the app directory): users can add/extend skills and policy without a release, changes are versioned and portable, and the proposer/executor read them at runtime. `implementedBy` resolves to code-registered handlers — discovery needs no registration, execution does |
| **Counter tiles count the `01-Requests` backlog (Phase 10, §5.6)** | User decision 2026-12-24: counter policy follows the number of pointer files in the task type's `01-Requests` folder — one source of truth, no drift between "unread" (Graph aggregate) and "awaiting processing" (pipeline). Adapters still fetch per item (graph/jira); the tile is derived from the vault, not from a separate aggregate query. Semantic change vs. Phase 9 (mail tile was `unreadItemCount`): a mail stops counting once proposed, and a failed adapter shows the last known backlog stale |
| **Roadmap renumbered: Phase 10 = Requests pipeline & skills, JIRA → 11, Polish → 12 (Phase 10)** | The pipeline lands before JIRA so JIRA becomes the first config-driven adapter — proving §6.10's extensibility criterion (new task type = `config.json` + `Skill.md`, no code) with a real source. Phase 10 is cross-platform (Linux-verified with mock/fake adapters); real Graph/Jira traffic is Windows-verified in Phase 11 |
| **Incoming attachments enter the vault early, with limits + path validation (Phase 10, §6.10/§15 risk 14)** | User decision 2026-12-24: attachments (SPECS2 §3.4.1) ship with the pipeline, not deferred — sanitized names, `-1`/`-2` collision suffixes, per-type size limit (default 25 MB → placeholder note), executor-side path validation (no traversal/absolute/`..`), permanent audit record. Privacy line kept explicit: §6.1 RAM-only stays scoped to screen captures and microphone audio; incoming attachments are user data like any vault record |
| **Request cache keys are composite `(task_type, id)` — §6.7 sketch corrected (Phase 10, §6.7/§6.10)** | The §6.7 v7 sketch had `requests.id TEXT PRIMARY KEY` (global uniqueness), but the binding file contract allocates the sequence **per task type per day** (SPECS2 §3.2; §6.10) — the same `yyyy-MM-dd-#####` id can exist under two task types, and `action-NN` ids are unique only within a request. The file contract wins: `requests` is keyed `PRIMARY KEY (task_type, id)`, `request_actions` keyed `(task_type, request_id, id)` with a composite FK, and the API routes carry the type (`/api/requests/{taskType}/{id}…`). The vault layout is unchanged and the cache stays disposable/rebuildable — only the mirror's key follows the namespace the vault actually uses |
| **Skill seeding repairs a non-empty `skills/` folder instead of skipping it (Phase 10D, §6.10)** | The v1 seeder checked all-or-nothing ("skills/ empty → seed everything") — a seed interrupted mid-run (crash window) or a user-deleted default folder left the missing contracts stranded forever: `HasAnySkill()` was true, so nothing was ever written again and discovery/execution stayed wedged. The seeder now compares against `SkillDefaults.All` on every run and adds ONLY the missing default contracts (warning-logged as a repair); existing skill folders are user-owned and never touched, `Agents.md` seeds independently, one commit covers the seed and the run stays idempotent — a partial seed no longer disables the pipeline's skill resolution (§6.10) |
| **Subset approval REJECTS the remaining proposed actions in the same transition (Phase 10D-2b, §6.10)** | The ReviewApp may approve a subset of a request's proposed actions — but the request then moves to `approved`→`completed`, and every per-action transition (approve/reject/refine) requires the `proposed` status: leftovers would be orphaned forever, silently. The approve transition now flips every unselected proposed action to `rejected` in the SAME commit boundary (logged as `action.declined`, UI hints it before the click). Whole-request approval selects everything and leaves no remainder. Alternative considered: a second approve pass while `approved` — rejected because the executor can finalize between passes (race) and the state machine stays single-status |
| **Template system removed; fixed prompt list replaces it (CR 2026-12-25, §5.3)** | User decision: templates are dropped ("I want to do it in a different way") — full removal (API, vault `templates/` store, widget dropdown/manager, Blazor picker), not a UI hide. The flows they drove are re-pointed: read-aloud → ▾ action (DE/EN), wiki drafts → chat draft flow + proposer skill, screenshot→todo → *Add to Todo list* action, VLM extraction → chat/vision path. In their place: the six fixed prompts of the widget **+** menu. Earlier §16 rows about template CRUD/rendering are superseded |
| **Capture model: record = audio-only → attachment list; separate screenshot button; bullseye ring buffers (CR 2026-12-25, §5.2/§5.4)** | The old ⏺ Rec 60s + 🎙 Audio→TODO toggles are removed. ● records audio only and files the clip into a RAM-only attachment list on stop; 📷 takes a full screenshot into the same list; ◎ bullseye toggles ambient capture — 10-minute audio ring buffer + screenshots every 10 s, RAM-only, age-evicted (user decision resolved the 1-min/6-s vs 10-min/10-s contradiction in favour of 10/10). Attachments live in RAM until an action consumes or explicitly persists them (user decision) |
| **Worklog becomes interaction-based time tracking; 10-min idle capture with 5-day retention (CR 2026-12-25, §6.1/§9)** | The 60 s toggle-driven tick + segment/break model is replaced: every app interaction and every inactivity period is logged; when the user is OS-active but app-inactive for 10 minutes, a screenshot produces a stage-1 entry. The idle-capture screenshot is the single exception to RAM-only: stored outside the vault (`worklog-captures/`), deleted after 5 days, never committed (§15 risk 15, feature-gated). Entries carry an optional Jira ticket number used for Tempo submission |
| **Todos become the `ToDo` request task type; Blazor tabs collapse to Requests/Chats/Wiki/WorkLog (CR 2026-12-25, §5.5/§6.10)** | No dedicated Todo tab: todos are requests of task type `ToDo` in the Requests tab (NN = `01-Requests` backlog); the `todos/` vault store migrates over one-shot. Tab order: Requests · Chats · Wiki · WorkLog, no header title. Requests subtabs per task type with saved JQL (Jira) / MR+branch (GitLab) views; horizontal split list/detail with per-file tabs (`metadata.json`/`request.md`/`proposal.md` read-only, `action-NN.md` editable + approve, `log.jsonl` read-only). `WikiDraft` keeps its own subtab (lead default — nothing hidden) |
| **New task types: GitLab, ToBeDocumented, WorkLogSubmission (CR 2026-12-25, §6.10)** | `WorkLogSubmission` is filled by a built-in daily collector (one request per day, sequence pinned at `00000` — 5-digit canonical `#####` form): `request.md` = the day's worklog, `proposal.md` = AI cleanup, `action-01` = Jira Tempo submission, `action-02` = EasyStep or Wiki report. `GitLab` collects old unmerged MRs/branches; `ToBeDocumented` is manual-intake only in v1. NN backlog = 0 by design (born in `02`, §5.6-literal — same shape as ToDo) |
| **Jira REST dialect follows auth mode (Wave 7 follow-up, §6.8)** | [Data Center uses `/rest/api/2/search` with `startAt`](https://developer.atlassian.com/server/jira/platform/jira-rest-api-example-query-issues-6291606/) and plain-text issue descriptions. [Cloud uses `/rest/api/3/search/jql` with `nextPageToken`](https://developer.atlassian.com/cloud/jira/platform/rest/v3/api-group-issue-search/#api-rest-api-3-search-jql-post) (not the deprecated offset search) and sends descriptions in Atlassian Document Format when creating issues. The collector visits at most 10 pages of up to 50 issues per saved view per poll. This does not establish live tenant or Tempo Data Center compatibility. |
| **Finish execution bookkeeping before consuming the last retry marker (Wave 7 Windows QA, §6.7/§6.10)** | Vault detail reads share delete access; Eva also serializes snapshot reads with the atomic replacement itself because Windows can refuse to overwrite an open destination even with that sharing flag. An executor pointer whose action file is already terminal is a local recovery marker, not an authorization to run the handler again. Restore any missing current-cycle outcome from the terminal record, finalize when no approved actions remain, and only then remove the pointer. If the terminal action write fails, the running executor remembers the handler result and retries local bookkeeping against the originally approved file hash. Incompatible edits to a still-approved action use the dead-letter budget without invoking the handler again. If the host exits before the result is durable, the external effect is still ambiguous; unrecorded retry attempts cannot be reconstructed. |
| **Scope Jira and Tempo credentials to their locally configured services (Wave 7 follow-up, §6.8/§9)** | Vault JQL configs cannot redirect Jira credentials or change their auth scheme. Invalid endpoints fail unavailable; HTTPS is required outside loopback and redirects are not followed. [Tempo Cloud v4](https://apidocs.tempo.io/) uses its own Bearer token, `from`/`to` for worklog lookups, and a required Cloud `authorAccountId` for writes. Jira Server/Data Center Tempo submission is blocked until its separate dialect is qualified. |
| **Redesigns before JIRA/GitLab adapters; GPU STT here, verified on Windows (CR 2026-12-25, §14.1)** | User decision: widget + Blazor redesigns ship first; Jira/GitLab subtabs render an honest "not configured" state until the adapters land (Wave 7). STT gains `voice:stt:device` = auto/cuda/cpu + compute type (auto probes CUDA); the Linux dev GPU stays Strata's (§8), so real GPU STT is benchmarked on the Windows work machine. TTS becomes streaming: sentence-split, pipelined synthesis + playback |
| **Counter tiles = pipeline backlog, implemented (Phase 10E-c)** | Implements the 10A policy row ("Counter tiles count the `01-Requests` backlog"): the `mail`/`teams` tiles count ONLY the top-level `*.ptr` pointers in their task type's `01-Requests` folder — the `_failed/` quarantine subfolder is EXCLUDED (inert until a human moves it back, §6.10; `TopDirectoryOnly` never descends), foreign extensions are ignored, and a missing workflow folder is an empty backlog (0, not an error). Cached in SQLite (`counters.source = "pipeline:<TaskType>"`, stable tile ids `mail`/`teams` for the widget glyph/i18n surface); a counting failure keeps the LAST value + `stale=1` (§5.6 degradation). Refresh is EVENT-DRIVEN via the new in-process `RequestPipelineService.Updated` seam (every `request-updated` transition triggers a single-flight refresh — the SSE hub is client-facing only), plus a startup refresh and a ~60 s safety-net tick (`requests:backlogScanSeconds`); kill-switch `requests:backlogLoop:enabled` (default on). The M365 unread counters (and their mock stand-ins) are DEREGISTERED as `ICounterProvider` — one number, one source; the classes stay (counter tests + the graph collector's query basis reference them), and `CounterRefreshService` skips pipeline-owned provider ids as defense-in-depth. The Phase 9 counter-todo bridge is UNWIRED (`CounterTodoCreator` + `m365.todo.*` i18n keys kept as historical references; counter todos already in a user's vault are user data and untouched). The tile click deep link (Requests tab, filtered to the type) follows in 10E-d |
| **Todos ARE `ToDo` requests — `todos/` store dissolved (Wave 5a, §6.7/§6.10)** | Implements the CR row ("Todos become the `ToDo` request task type"): the one-shot `TodoMigrationService` (marker `requests.todoMigration.v1`, set LAST; per-todo isolation; consumption semantics — migrated records LEAVE `todos/` for good; marker-loss re-run is a no-op; leftover/unreadable files block the marker so the next startup retries) converts every durable todo into a born-`requested` (or born-`proposed` when pending actions exist) `ToDo` request — title→subject, body→request.md, due/project/done/attachment-metadata ride the `todo` metadata extension, provenance `todo-legacy:<id>` (source.reference AND externalId — also the crash-window dedupe key). `TodoRequestFacade` keeps the `/api/todos` wire shape stable (id = request id `yyyy-MM-dd-#####`); the legacy `todos/` store + `todo_actions`/FTS tables retire with the migration. Cache schema v10→v11 (additive projection columns on `requests` + `conversation_id` on `request_actions`). Kill-switch `requests:todoMigration:enabled` (default on; off in test hosts) |
| **`Requested → Rejected` is a legal transition; todo DELETE = discard (Wave 5a, §6.10)** | The todo surface's delete runs through a new legal edge (`Requested → Rejected`): every pointer is deleted (all three workflow folders), the data folder STAYS as the permanent audit record, the status flips to `rejected`, and rejected requests are excluded from the todo list (the wire surface reports 404 — the P1 leak fix). This replaces the legacy file-deletion delete: nothing durable is ever destroyed, git + the data folder remember |
| **Todo q-search is sanitized LIKE, not FTS5 (Wave 5a deviation, §6.7)** | The dedicated `todos` FTS5 table retires with the store — the facade's `q` parameter runs as a sanitized LIKE (`%`/`_`/`[` escaped, wildcard-padded) over the `requests` mirror projection (subject/body). Documented deviation: ranked full-text search for todos is not yet equivalent to the legacy FTS path; the Requests tab's search (5b) is the intended replacement surface |
| **Reminder sweep books request actions PER ACTION (Wave 5a deviation, §6.8)** | The legacy sweep batched outcome writes (one commit per todo); the direct execution seam (`RequestActionExecutionService`) books each executed action in its own one-commit write-back — three due reminders cost three commits. A crash mid-sweep re-fires the remainder on the next tick; a double fire is impossible because the executed status gates re-execution. The done-check stays orthogonal to the request lifecycle (`todo.done` verification flag, m3 rule carried over) |
| **Legacy `todo_actions` stay INTERIM for pending records; consumers are dual-source (Wave 5a, §6.7)** | Pending legacy action records (chat-bound confirmations, scheduled reminders) complete via the legacy path — new producers NEVER write legacy actions. Consumers are dual-source with the request leg FIRST: chat confirmation resolves `FindBoundActionAsync` (ToDo request actions) before the legacy `todo_actions` fallback; the reminder sweep sweeps both legs; the execute endpoint gains the additive `?todoId=` seam (ToDo resolution — invalid id → 400, absent → legacy only, never ambiguous cross-request `action-NN` guessing). The fallback leg retires once the last pending legacy record completes |
| **`request-updated` replaces `todo-updated` on the facade surface (Wave 5a, §5.5/§7)** | Facade mutations publish pipeline events — `request-updated` with payload `{kind, id, taskType}` (kinds: `created` on create, `updated` on patch, `proposed` when the proposal leg attaches, `rejected` on delete/discard) — instead of the legacy `todo-updated` action names. UIs listen to both during the transition (the Blazor TODO band already does); `todo-updated` is retired for new writes. The notification SSE shape (reminders) is unchanged. Wave 5a-fix: the facade's LEGACY action-outcome writes (`SetActionOutcomeAsync`/`SetActionOutcomesBatchAsync` — migration-failed/skipped todos keep their `todos/` file + cache rows, and the legacy consumers inject the facade) route to the legacy store's durable RMW again and fire the legacy `todo-updated` event (review MAJOR-1 — the first Wave 5a shape returned null unconditionally: outcomes never booked → repeatable side effects on re-execute + due reminders re-firing forever) |
| **"Do it"/chat-confirm executes DIRECTLY through a gated booking seam — no pointer move (Wave 5a, §5.5/§6.8, review MAJOR-2/MAJOR-4)** | Wave 5a replaced the "confirm approves the bound action (pointer → `03-ApprovedActions`); the executor runs it" flow: the direct execution seam (`RequestActionExecutionService` — chat confirmation + reminder sweep) runs the handler leg OUTSIDE the transition gate (bounded backoff sleeps must not serialize user transitions), then books the outcome through the gated `RequestPipelineService.BookActionOutcomeAsync`, which reloads record + action FRESH under the gate and re-validates (action still `proposed`, request not `rejected`) before writing `action-NN.md` + `log.jsonl` + mirror + SSE as ONE commit. The REQUEST's stage does NOT move — siblings stay `proposed` for Tab 5 review (subset approval would reject them; a request-level approve would complete the todo request; both wrong for a single-action confirm). The per-action single-flight does NOT share with the 03-scanner's scan gate, so the gated re-validation is what makes a late booker harmless: superseded → the booking is SKIPPED with an honest warning (the side effect already happened — never clobber; the same honesty as the legacy lost-log path). §5.5's Tab-1 confirm sentence updated to match (M6) |
| **Tab-1 proposal band DEFERRED to Wave 5b — proposals live on the todo's OWN request (Wave 5a, §5.5, lead decision (b))** | Wave 5a re-pointed the ≥1-proposal guarantee to the todo's OWN `ToDo` request, but the Blazor TODO panel's proposal band + per-row "Do it" strip still query `TodoFollowUp` requests joined by `sourceRef == todo.Id` — a shape that matches NOTHING anymore (source refs are `todo:<guid>`/`todo-legacy:<id>`/transcript ids; proposals are actions of the todo's own request). Lead decision (b): Wave 5a ships **Requests-tab-only (Tab 5) proposals** — the band stays inert (it renders empty, no errors; `TodoFollowUp` remains a registered task type) until Wave 5b rebuilds band + per-row strip against the own-request shape; it is deliberately NOT re-pointed half-way. The guarantee itself is intact: every todo's request carries ≥1 proposed action, surfaced by Tab 5 + the API. Recorded so the drift is never silent (AGENTS.md) |
| **Widget: full icon set ALWAYS rendered; count source is the type union (Wave 9, user feedback 2026-12-25, §5.1)** | The Wave-4 widget rendered nearly an empty icon row on a fresh vault: `GET /api/requests/counts` returned only collector-seeder defaults + physically present folders. Fix: the icon set is the union of code-registered types (`TaskTypeNames.Known` + the seeder defaults + present folders) — every known type ALWAYS renders one icon, the green dot is the only backlog signal. An empty icon row is a bug |
| **Widget: 2×2 grids per the §5.1 sketch + compactness metrics + no-scrollbar dropdown (Wave 9, user feedback 2026-12-25, §5.1)** | The Wave-4 capture column (1×4) and right controls (1×3) deviated from the binding §5.1 sketch — Wave 9 restores the 2×2 grids (● 📷 / 📎 + and ▷ ▾ / ⚙). Compactness: root margin 8,6,8,6, buttons 28×28, popup rows ~24 px, default window 400×280 (min 380×240). The ▾ actions dropdown shows ALL actions without a scrollbar at default AND minimum size (natural card height; scroll fallback only for unbounded lists). Glyphs optically centered across emoji/text metrics. Judged by ui-review against a compact quality bar |
| **Widget: resize-all-edges + content-hugging default + bottom-right placement + drag-anywhere (Wave 10, user feedback 2026-12-25, §5.1)** | The frameless window previously resized only via the bottom-right grip and dragged only from empty areas (interactive controls were excluded); the Wave-9 280 px default left dead space below the content. Wave 10: edge+corner resize zones inside the existing margins (no control covered); the default height equals the laid-out content height (min height = content minimum); every startup places the window bottom-right of the primary work area — NO position persistence, the user's literal request ("when the dialog opens"), recorded as a decision; drag-anywhere uses a movement-threshold pattern so button clicks (incl. harness XTEST) still fire — text input is excluded from drag-hijack |
| **🎤 mic button + ▾ Speech-to-text action (Wave 10, user feedback 2026-12-25, §5.1/§5.2)** | The mic button (right controls row 2, left of ⚙) revives the old Talk flow as a button: record → stop → STT → transcript APPENDED to the prompt area (editable before send); ● capture recording stays record→attachment. Shared-mic collision guard with an honest busy state (Phase-5 pattern). Speech-to-text transcribes attached audio RAM-only through a new attachment-transcription seam (§6.1 — transcription never persists audio; the AttachmentResolution "audio is not auto-transcribed" contract keeps its on-demand path). The ▾ dropdown now carries 9 actions and must STILL fit without a scrollbar at default AND minimum size |
| **Linux audio default `fake` → `external` (2026-12-25 voice round, supersedes the Phase-8 row above)** | The Phase-8 factory inherited a `fake` audio default on non-Windows (Phase 3 heritage; Phase 8-C changed only the Windows default) and no audio config existed anywhere — a live user report ("every mic/STT attempt says 'No speech detected'") was traced by session-log forensics to the `FakeAudioCaptureProvider` fingerprint (exactly "2.0s of audio → 0 chars" regardless of the 2.3–71.5 s wall-clock record spans; a synthetic 440 Hz tone ≈ −4.9 dBFS passes the −50 dBFS silence gate but contains no speech). The user's microphone was never touched. Fix: the Linux default is now `external` (real pw-record/arecord; machines without the tool get an honest per-capture error, never silent fake audio); `fake` stays an explicit opt-in (tests/QA pin it); unknown provider values THROW instead of falling back (the same silent-synthesis defect class); the provider-selection line reaches the file sink (it never did — the eager bridge wrapped the console-only bootstrap logger). The two-pass STT VAD fallback (empty-with-VAD → retry without) is defensive hardening, NOT the root-cause fix — repro rounds with the real engines disproved the VAD hypothesis for the reported shape |
| **Widget menus = dedicated borderless Topmost owner-child windows (Wave 11, user feedback 2026-12-26, supersedes the Wave 9/10 "no-scrollbar at default AND minimum size" in-widget constraint)** | User requirement: the ▾ menu must be able to grow LARGER than the widget window underneath; the dim veil and the one-column/two-column adaptive layout were explicitly waived (future Settings popups reuse the pattern). The intermediate step — an Avalonia `Popup` — proved unusable on this X11/KWin stack: the override-redirect `PopupRoot` surface never delivered a click's pointer release (a synthetic capture-loss + release lands ~3 ms after the press), and popup-root-sourced events were observed reaching the widget's own pointer handlers (unresolved Avalonia-internal routing anomaly) → `BeginResizeDrag/BeginMoveDrag` → `Pointer.Capture(null)` on the SHARED mouse device → Avalonia 11.3 `Button.OnPointerCaptureLost` (Button.cs:447-452) clears `IsPressed` → the release is ignored (Button.cs:433) → `OnClick()` never fires → the click dies silently. Path B: dedicated borderless Topmost child windows (`ActionsMenuView` + `ActionsMenuController` for ▾; `WidgetPopupView` + `WidgetPopupController` for 📎 / + / ⚙) — `Show(_anchor)` makes the widget the owner, so normal top-level-window input remains reliable while KWin has a stable owner/child ordering relationship and every dropdown stays above the widget. They can exceed the widget BY CONSTRUCTION; ▾ remains one column with all nine actions and no scrollbar, while 📎 / + / ⚙ keep their compact content. The windows are positioned from their trigger (clamped to the work area), close on action / toggle / Escape / hide-to-tray / `Deactivated`, and never show a dim veil. Close is event-deferred (press-aware, race-free) instead of a time-window guard. Defense-in-depth: the widget's pointer handlers ignore any event whose visual root is not the widget itself, so a mis-routed foreign event can never again `Capture(null)` another window's button. Real-mouse verification pending the user's return (XTEST uses the same delivery path the harness exercises successfully) |
| **Attachment download = explicit user action; the proposer scan never proposes the todo-owned task type (2026-12-25 voice round)** | (1) `GET /api/attachments/{id}/download` + the widget 📎 popup ⬇ button: a download is an explicit user action on their own RAM capture — the §6.1 RAM-only rule keeps its "never background-persisted" core, the endpoint streams bytes and persists nothing backend-side (origin-guarded, sanitized filename, text-only interaction label). (2) The proposer scan skips the todo-owned task type (`TaskTypeNames.TodoTaskType`, single source): harness run 4 caught a real race — the generic scan path proposed `todo.create` for a fresh ToDo, duplicating an existing todo and winning the commit race against the inline due-date-aware `EnsureProposalsAsync` pass (conflict → abort-commit → wrong suggestion kept). The inline pass owns ToDo proposals; the manual `/propose` seam stays untouched. The same collision shape could exist for future task types with an inline proposal owner — the ownership boundary is documented in the constant |
| **Linux/X11 screen capture implemented via root-window `XGetImage` (2026-12-26, §6.2)** | The 📷 button and `/api/capture/*` now work on X11 sessions: `LinuxScreenCaptureProvider` (Services/Capture/Linux) grabs the ROOT window (measured on the NVIDIA/KWin dev box: 1920×1080 ZPixmap, 14 126 distinct colors, ~0.1 s, real pixels). Per-window/region capture = root grab + crop to the window's absolute rectangle (occluded pixels show the occluder — inherent to a compositor-independent grab; WGC on Windows has no such caveat). Monitor targeting via RandR (`primary`); full-virtual-desktop fallback (logged once) when RandR is unavailable or reports no primary. This SUPERSEDES the Phase-0 spike claim "XGetImage is broken on this machine class" (`spike/REPORT.md`) FOR ROOT-WINDOW GRABS — that finding applied to per-window image requests on accelerated windows. The Phase-4 row ("Stage-1 X11 auto capture defaults OFF") and the Phase-8 row ("off on Linux (XGetImage broken)") keep their DECISIONS — the worklog stage-1 auto-capture seam (`LinuxWorklogEnvironment.TryCaptureSnapshotAsync`) still returns null and its reason string still cites the spike; wiring it to the new grab is a deliberate follow-up (it would flip automatic capture behaviour, §6.1/§9) — but their stated premise no longer holds for the manual capture path. Wayland remains unimplemented (PipeWire ScreenCast portal still open). Per-call connection lifecycle (M2) mirrors `X11ForegroundWindowProvider`; a process-wide X request-error handler turns a BadWindow race (window closed mid-capture) into a failed call (503) instead of Xlib's default handler `exit(1)`; manual-capture pixels stay RAM-only (§6.1/§9). CAVEAT: the `WorklogIdleCaptureService` (default-ON since the Wave 3a CR) was dormant on X11 only because the provider threw — it now activates: on X11 an app-idle ≥ 10 min writes a real screenshot to `<dataDir>/worklog-captures/` with 5-day retention (the §6.1-sanctioned RAM-only exception); kill switch `worklog:idleCapture:enabled`. The request-error handler is process-wide: other X11 read paths (worklog stage 0) degrade to log-and-continue instead of `exit(1)` |
| **User-facing screenshots capture at native resolution (2026-12-26, §5.2)** | User feedback after the Linux capture landed: a downloaded 📷 screenshot must match the screen, not the model input. The `/api/capture/screenshot`, `/api/capture/screen` and `/api/capture/region` endpoints now pass `CaptureOptions.NativeLongEdge` (no downscale). Supersedes the "≤1024 px long edge" wording for the attachment endpoints; the Windows WGC path behaves identically. The capture-interface default (1024) remains for callers that want the old VLM size — but see the next row: the vision pipeline itself no longer downscales by default |
| **Vision pipeline: `vision:useLocalVisionOnly` + NATIVE by default (2026-12-26, user decision)** | (1) RENAME: `vision:enabled` → `vision:useLocalVisionOnly` — when true, EVERY chat-image turn is answered by the local VisionPsy2 (the configured LLM provider never sees the pixels) and the background classifiers (worklog stage 1, idle capture) activate. The legacy key keeps working as a Bind fallback (the new key wins when both are present) so an old config.json never silently loses its setting; `VisionOptions.Enabled` → `UseLocalVisionOnly`. (2) NATIVE: `vision:maxLongEdge` default 1024 → **0 = native** — `ImagePreprocessor`/`CaptureImage.Encode` treat ≤0 as "never downscale" (the decompression-bomb header probe still runs; negative values fall back to native). Rationale: a downscaled screenshot may become unreadable for the model (user directive; outranks the old §8 token-saving default). Positive values still clamp to [64, 8192] for anyone who wants the old behaviour. (3) UNCHANGED bounds: idle capture still caps its STORED png at 1024 px at capture time (`WorklogIdleCaptureService`) and the bullseye ring keeps its ≤1024 interface-default captures (risk 16) — idle-capture classification therefore sees 1024-px input; raising that cap is a separate decision. (4) The repo default stays OFF (`useLocalVisionOnly: false`, §13 zero-models discipline); the user's machine config enables it for testing (2026-12-26) |
| **Gemma 4 E4B-it as local chat + vision LLM, hosted by ModelManager; VisionPsy2 stays background-only (2026-12-26, user decision)** | Replaces the external Strata Qwen4 endpoint (`openai-compat` at `127.0.0.1:8080`) with a built-in catalog model `gemma4-e4b-it`: `unsloth/gemma-4-E4B-it-GGUF` @ revision `bfc15c…`, `gemma-4-E4B-it-Q4_K_M.gguf` + `mmproj-F16.gguf` (pinned URLs, SHA-256, sizes) — chosen so the same catalog entry and config run on the 8 GB RTX PRO 2000 laptop (sm_120, CUDA 13.5 build) and the 16 GB desktop. One llama-server holds one model, so ModelManager runs a per-model process (dynamic port, per-run key via 0600 file — never argv); background models VisionPsy2/Nemotron are pinned `ngl: 0` in their manifests while Gemma inherits `models:ngl` (`auto` omits `-ngl` → llama-server `--fit`). Spawn: `--mmproj`, `-c 16384`, `--flash-attn on`, `--cache-type-k/v q8_0`, `--jinja`. New `llm:provider=local-model` (`LocalModelLlmProvider`, wrapping `OpenAiCompatProvider` with a per-request ModelManager endpoint resolver + loopback guard): streams SSE, sends image content parts (chat images to the LLM, source remains null), sampling forwarded via `llm:localModel:{temperature,maxTokens,topP,topK}`, thinking disabled by default via `chat_template_kwargs.enable_thinking=false` and `reasoning_content` ignored. Vision pipeline decoupled: new `vision:backgroundEnabled` enables VisionPsy2 only for background classification (worklog stage 1, idle capture) while `vision:useLocalVisionOnly=false` routes chat images to the configured LLM; `useLocalVisionOnly=true` keeps the old all-chat-via-VisionPsy2 behavior. `ModelDownloader` HttpClient timeout now infinite (multi-GB models were aborted at the default 100 s; cancellation is caller-bounded). Repo defaults stay mock/vision-off (§13). Measured on the 4070 Ti Super: 4.6 GB VRAM (process), text first answer ~2.1 s incl. lazy spawn, 131 tok/s generation, image answer ~0.1–1.5 s, 3-blue-squares count = 3, German text/Markdown screenshot answers correct; graceful stop leaves no orphan. Desktop config: `llm.provider=local-model`, `llm.localModel.modelId=gemma4-e4b-it`, `vision.{useLocalVisionOnly:false,backgroundEnabled:true}`, `models.{ngl:"auto",llamaServerPath:<CUDA wrapper>}`; seed/download supports laptop materialization |
| **Chat image content parts are IMAGE-FIRST (2026-12-26, bugfix)** | User report: after restarting on Gemma, sending a 1920×1080 screenshot asked "Was siehst du auf dem Screenshot?" answered "Ich kann keine Screenshots sehen, da ich ein reines Textmodell bin" while still quoting terminal text from the image. Root cause: `OpenAiCompatProvider.BuildContentParts` put the text part BEFORE the `image_url` part. Gemma 4 was trained with image content before text (multimodal input-order convention; its chat template emits `<|image|>`/media tokens in content-parts order). Direct probes with llama.cpp b13558 on a real 1920×1080 screenshot: text-first 5/15 denials ("reines Textmodell"/"keinen Screenshot"), image-first 0/15; isolated-app repro reproduced the refusal on the text-first build and was clean after the fix. Fix: build the `image_url` part(s) first, then the text part (`OpenAiCompatProvider.BuildContentParts`); regression tests pin image-first + multi-image order + image only on the last user turn with text history. `LocalVisionProvider` (VisionPsy2) keeps its own text-first prompt shape — VisionPsy2 is unaffected |
| **Partial screenshot: + menu item, hide-until-capture contract (2026-12-26, user request)** | The Phase-8 region overlay (removed in the Wave-4 widget redesign) returns as a + menu item ("✂ Partial screenshot"): a transparent topmost overlay per screen (physical-pixel drag, mixed-DPI safe), Esc/right-click/focus-loss cancel, 10 s watchdog if the WM never maps the overlay. New backend endpoint `POST /api/capture/screenshot-region` (`{x,y,width,height}` physical virtual-desktop pixels, min side 8) → `IScreenCaptureProvider.CaptureRegionAsync` at NATIVE resolution → image attachment in the Wave-2a `AttachmentStore` (the legacy Phase-8 `/api/capture/region` + `RamAttachmentStore` stays untouched). KEY cross-platform contract: ALL Eva windows stay hidden from selection until the capture POST returns (restore in the VM's `finally`, idempotent; latecomer windows shown during selection are hidden too) — the X11 root `XGetImage` grab cannot exclude windows like the Windows display-affinity trick, so hiding is the only mechanism that works everywhere; the old `ExcludeFromCaptureAsync` plumbing is deleted as dead code. QA seam `EVA_SHELL_OVERLAY_BACKDROP=synthetic` kept for harness screenshots of the overlay |
| **Markdown rendering in the Blazor UI (2026-12-26, user decision)** | Chat assistant bubbles, the Wiki entry body view and the Requests request.md/proposal.md views render sanitized Markdown via `Eva.Web.Services.MarkdownRenderer` (single contract, shared `.markdown-body` typography in eva.css). Two security layers: Markdig **1.8.0** (BSD-2) with `DisableHtml()` — raw HTML in model output is escaped into text, never emitted as markup (Markdig 1.x removed the old `UseHtml()` opt-in, so the call is load-bearing) — plus Ganss **HtmlSanitizer 11.0.103** (MIT, AngleSharp **1.11.4** pinned) enforcing a strict ALLOWLIST: headings/p/br/hr/emphasis/code/pre/blockquote/lists/tables/anchors/links with http(s)+mailto-only hrefs/inert task-list checkboxes; images BLOCKED (§6.1: no tracking pixels from model output); no script/style/iframe/on*/style/class anywhere; removed elements go with their subtree. Editing surfaces (textareas), user chat bubbles, the streaming bubble and the widget flyout stay raw plain text (user decisions). Versions pinned at decision date per project convention |
| **Requests UI unification: shared workspace, overview-first + dynamic detail tabs (Wave 12, plan01.md, user 2026-12-27)** | The Wave 5b horizontal split (list top / per-file detail bottom, one tab per action file) and the separate TodoPanel surface are REPLACED by one shared workspace for every request type incl. ToDo: subtab bar (kept) → Overview tab first (All/**Pending**(default)/Done — Pending = requested\|proposed\|approved\|failed, Done = completed\|rejected; 100-record pagination via the new `GET /api/requests/page`, filter-before-paginate; the array contract stays) + double-click-opened dynamic detail tabs (composite key taskType+id, per-type active tab, session-surviving because EvaShell keeps panels mounted — NO reload persistence, no request content in localStorage). Detail = header + exactly five tabs (Metadata · Request · Proposal · Actions · Logs); the per-action file tabs disappear; attachments render in the Request tab with a guarded download route. TodoPanel is deleted — the ToDo subtab is the workspace + its toolbar (quick-add via the existing facade, project/source filters, todo-extension editing through the detail contract); direct "Do it" leaves the overview (the direct-execution seam §16 Wave 5a stays for chat confirmation + reminders). Kept: Jira/GitLab saved-view chips as client-side overview filters, NN backlog badges, SSE live refresh, honest "not configured" state |
| **Typed action review: skill field schemas, persisted selection, add/remove, skill change (Wave 12, §6.10)** | The refine contract extends (additively) to `skill` + typed `fields` (+ optional raw `payload` compatibility): the server validates the new skill against the task type + handler resolvability and the fields against the selected skill's machine-readable field schema (`## Field schema` fenced YAML in Skill.md; built-ins ship schemas from `SkillDefaults` code), then serializes validated fields into the existing YAML payload format — unknown field keys are 400s when the skill HAS a schema (the UI only renders schema fields). Selection persists as `selected:` frontmatter (default true) so it survives tabs/reloads; the approve button approves the selected subset (unselected flip to `rejected` in the same transition — existing semantics). Add/remove actions: POST allocates the next FREE slot (ids never renumbered or reused), DELETE sets a `removed:` flag (file + audit record survive; removed actions are excluded from the Actions tab and the approval subset); both are 409s after approval/execution and log `action.added`/`action.removed`. `proposal.md` is NEVER modified by review actions |
| **Proposal immutability + accepted-actions snapshot (Wave 12, §6.10)** | `proposal.md` stays the immutable original AI proposal — its action section gains a machine-readable block (fenced YAML: id/skill/summary/payload per action) so the proposal-time action list is displayable and comparable with the live Actions tab; review edits/adds/removes never rewrite it. On approval the service appends ONE JSONL record per approval decision to `<data>/accepted-actions.jsonl` (request id/task type, per action: proposal-time vs final action id, skill, summary, payload, selected decision, approved timestamp) — append-only, separate from proposal.md and action-NN.md, OUT of the normal detail UI. It is a decision record for FUTURE LEARNING only: no training, no model call consumes it in this wave |
| **Fresh-vault demo seeding (Wave 12, `requests:seedDemoRequests` default on)** | A freshly created vault gets exactly TWO demo requests per known UI task type (ToDo, Mails, Teams, JiraTickets, GitLab, ToBeDocumented, WorkLogSubmission, WikiDraft — one pending with ≥2 actions, one done/rejected), clearly marked as test/demo (subject prefix + source kind `seed`), with valid metadata/request.md/proposal.md/actions/log. Idempotent via a vault-level marker; EXISTING vaults are never touched (the user's production vault has requests from day one — the seeder checks both the marker AND the absence of any request). **Startup ordering (Wave 12 review fix):** the collector and worklog-submission loops' INITIAL sweeps wait for `StartupRebuildSignal` — which completes only after the seeder ran — so a collector item filed milliseconds into a fresh vault can no longer trip the "already carries requests" freshness check and permanently disable the seeding (observed race: the seeder skipped on a fresh vault when the GitLab collector's first file won the startup race). Rationale: the plan's acceptance criterion "a freshly created vault contains two requests for every known task type" makes every request-type UI state immediately exercisable; the config flag exists for anyone who rejects fake data in production. WorkLogSubmission seeds use the general allocator (the fixed-00000 sequence is the COLLECTOR's dedup contract, not an allocation constraint) |
| **Libra-TTS on the GPU via PyTorch CUDA with automatic ONNX fallback (2026-12-30)** | Measured on the 8 GB RTX PRO 2000 laptop (DE `omar`, 7 s audio): ONNX/CPU RTF 1.7 (slower than realtime → audible gaps), ONNX+CUDA/DirectML no better, Libra `backend="cuda"` (torch_backend, `compile=False`, bf16) RTF 0.19, load 4–9 s, ~1.7 GB VRAM; user-verified quality. `voice:sidecar:ttsBackend` = `auto` (default) \| `cuda` \| `onnx` → `EVA_TTS_BACKEND`. `auto` = **Windows only**: cuda when CUDA torch+safetensors import and ≥ 2 GiB free VRAM on GPU 0 (NVML), else ONNX with the reason logged (explicit `cuda` works anywhere, no VRAM floor). Load is followed by a CUDA warm-up (frame state/graph capture + private-internals guard); any load/warm-up failure falls back, a runtime CUDA error before the first audio block downgrades one-way to ONNX and retries once, a mid-stream error aborts and downgrades next call (never crashes, `/health` `backend_reason` says why). `libra_stream.py` frame streaming extended to the TorchBackend (CUDA-graph frame step + stateful codec decode; same 320 ms blocks, TTFA ~0.1 s). Deps are optional (`requirements-cuda.txt`, cu130 index caveat); default requirements unchanged, so Linux stays CPU/ONNX. Active backend in `/health` + `/v1/models`. Coexistence: ~2 GB VRAM next to VisionPsy2/Gemma on 8 GB — the free-VRAM floor guards it at load time only (no eviction yet) |
| **Approved-actions snapshot crash window (Wave 12 review n6, accepted + documented)** | On approve, `accepted-actions.jsonl` + the flipped action files are written UNCOMMITTED and the transition's 02-pointer deletion carries the commit; if the pointer delete fails AFTER those writes, `AbortTransitionAsync` commits snapshot + action files with the request still `proposed` — the same abort-commit compensating pattern as 10D-2a m5. The window is tiny (inside the state gate + the vault write lock) and the retry is safe (the snapshot append is idempotent per approval decision), so the window is deliberately accepted rather than restructured |
| **Widget chat send carries text/image attachments only (Wave 12 harness root cause)** | The widget's 📎 list is rebuilt from the SERVER's RAM attachment list ("server truth is the only source" — `RefreshAttachmentsAsync`), so it always contains every attachment the backend currently holds — including ● recordings left over from earlier flows. The backend rejects untranscribed audio on `/api/chat/stream` with an honest 400 (§5.2 — on-demand STT for attachment audio is a later wave; `AttachmentResolution`), so a send blindly carrying every listed id 400s for as long as any recording exists (wave12 harness proof: the attachment-download check left an audio attachment in the RAM store; every widget send after the first post-send refresh failed 400 while the prompt visibly held the typed text). Fix: `WidgetViewModel.SendableAttachmentIds` (internal, unit-tested in `WidgetAttachmentSendTests`) excludes `kind: audio` from send/refine ids; audio stays in the 📎 popup for playback/Talk (whose STT path consumes it). Text/image attachments still ride. The Blazor chat panel sends no attachment ids in this wave — unaffected |
| **Mails collector: configurable received-date window, default 21 days (2027-01-01, §6.10)** | The graph adapter's mail query gained a per-task-type `settings.maxAgeDays` (STRING, the `maxAttachmentMb` precedent): only mail received within the last N days is collected — the OData filter extends from `$filter=isRead eq false` to `$filter=isRead eq false and receivedDateTime ge <cutoff>` (UTC, `yyyy-MM-ddTHH:mm:ssZ`; `receivedDateTime` is UTC in Graph). `0` = unlimited (no date filter); missing/blank → the 21-day default silently; invalid (unparseable/negative) → the default WITH a warning (the GitLab `ageDays` precedent — an invalid value is never silent; the warning is gate-throttled like the GitLab one: `ConfigWarningGate`, once per task type + at most hourly, never at poll cadence). Values above 36500 clamp to a ~100-year window (`DateTimeOffset.AddDays` overflow guard — beyond that the window is unlimited in practice). MAIL kind ONLY — the Teams query is untouched (chat freshness is the read point, not an age window). The seeded Mails template carries `"maxAgeDays": "21"` for fresh-vault discoverability; per the binding seeder rule existing user configs are NEVER migrated/repaired — users who want a window add the key by hand. Rationale: an unbounded unread-inbox page re-files nothing new (`.seen.json` dedup) but re-downloads attachments of unread mail forever; the window bounds the collection set to recent mail. Real-Graph verification stays on Windows at the 10E/11 boundary (§14) |
| **Mails collector fetches the FULL body — ReverseMarkdown + preview fallback (2027-01-01, §6.10)** | The graph mail adapter's `$select` gained `body` — Graph returns the full body inline in the list response (NO per-message extra call); everything else in the query (filter incl. the `maxAgeDays` window, order, top) is unchanged. The new `MailBodyFormatter` (pure/static, no Graph) formats it for `request.md`: `contentType=text` (and anything Graph has not defined) rides as-is; `contentType=html` converts with **ReverseMarkdown 6.5.1** (MIT, AngleSharp-based — its `AngleSharp >= 1.11.2` constraint is satisfied by the already-shipped 1.11.4 pin, NuGet unifies upward, no downgrade) in the **CommonMark flavor** with block pass-through + inline HTML tags OFF (Outlook wraps the whole body in `<div>`s; the request view renders Markdown with HTML disabled, so raw HTML would surface as literal text), comments removed (Outlook conditional comments), scripts/styles stripped, unknown tags BYPASSED (text kept — `<font>`/`<o:p>` never leak as markup). Cleanup pass: Outlook quoted history stripped — the explicit `-----Original Message-----` marker (optional reply/forward prefix; the German client's `-----Ursprüngliche Nachricht-----` marker matches too) OR a conservatively-detected `From:/Sent:/To:/Subject:` header block (a label line needs a partner label within 10 lines; the German client's `Von:/Gesendet:/An:/Betreff:` count too; a lone "From:" in prose is NOT history) — then runs of 3+ blank lines collapse to ONE (the canonical Markdown paragraph break). Cap at `RequestLimits.MaxBodyLength` (64 KB) with the collector's truncation marker INSIDE the limit — the marker constant moved to `RequestLimits` (single source shared with the service's adapter-item cap → a pre-capped body is never marked twice). Any converter exception → the item's `bodyPreview` + `ConversionFailed`; the collector COUNTS failures and logs ONE warning per poll (never per item — the 10E-b log discipline); missing/empty body → `bodyPreview` (today's behavior); an empty conversion (image-only mail) also falls back to the preview without being a "failure". Scope note: the call runs under `M365Options.MailCounterScope` (the Mail.ReadBasic family — the counters' proven scope); whether Graph returns the FULL body under that scope — and the RESPONSE SIZE under Mail.ReadBasic at top=100 — are real-Graph verification items for the Windows boundary (§14); the preview fallback makes a trimmed/omitted body harmless either way. Documented trade-off (same class as the attachment-before-dedup MINOR): unread mail re-delivers its body on every poll until a human reads it — bounded by `MailPageSize` × the poll interval; the `.seen.json` dedup stays authoritative. Page-level failure mode (documented, no behavior change this wave): a page of `MailPageSize` (100) full HTML bodies is a multi-MB response and `GraphClient` enforces a 60 s body deadline — ONE pathological mail can fail the WHOLE poll (zero mails file that poll; the same page is retried until the mail ages out of the `maxAgeDays` window); per-item degradation is a follow-up candidate. The Teams path is untouched (its body already carried the full text) |
| **Counter tiles count PENDING requests — pointers in stages 01+02+03 (2027-01-01, §5.6)** | SUPERSEDES the "01-backlog" count definition (the Phase 10E-c implementation row and the "Counter tiles count the `01-Requests` backlog" policy row above — their other decisions stand): a pipeline counter tile (`mail`/`teams`/`jira_new`/`roadmap_ready` and every other task-type tile behind `GET /api/requests/counts`) counts every PENDING request — the top-level `*.ptr` pointers in the task type's `Workflow/01-Requests` + `Workflow/02-AiActionProposals` + `Workflow/03-ApprovedActions` folders. Quarantine subfolders stay EXCLUDED (`_failed/` in any stage, `_deadletter/` in 03 — `TopDirectoryOnly` never descends); a missing stage folder contributes 0; a counting failure keeps the last value stale (§5.6 degradation unchanged). Rationale (user-reported, live-verified): the 01-only tile showed a MISLEADING ZERO while 94 requests awaited review — once the proposer files actions the pointers move 01→02, so "backlog in 01" no longer equals "work waiting". Terminal requests (completed/rejected/dead-lettered) carry NO pointer (pointers are deleted on those transitions — verified in `RequestPipelineService`), so the pointer sum over the three stage folders IS the pending count in the pointer-file unit (§5.5): requests in 01/02 contribute one pointer each, an approved request one per approved action. Event-driven freshness is unchanged and verified: every pointer-moving transition publishes `request-updated`/`Updated` — 01→02 `proposed`, 02→03 `approved`, pointer deletion `rejected`, retry re-creation `retried`, birth `created` — so the tiles stay fresh WITHOUT waiting for the ~60 s safety net; the two quarantine moves that DECREASE the count (proposer archive → `_failed/`, executor dead-letter → `_deadletter/`) do not publish — a pre-existing gap the safety-net tick covers (bounded ≤ one tick); a manual requeue (a human file move from `_failed/` back to 01) likewise has no app hook and converges via the safety-net tick. Unchanged: tile ids, cache shape (`source = "pipeline:<TaskType>"`), config keys (`requests:backlogScanSeconds` / `requests:backlogLoop:enabled`), the service/class names, and every UI label — only the count semantics change |
| **Vault git operations run in-process via LibGit2Sharp (2027-01-01, §6.7/§6.8)** | `GitVaultClient`'s `git` CLI process spawns (`git add -A` + `git commit` + the HEAD-hash `git log -1` per committed write — a ~180 ms spawn floor on the dev machine, ≈0.83 s per committed vault write) are replaced by in-process libgit2 via **LibGit2Sharp 0.32.0**. §6.8 already permitted either mechanism ("saving = commit (LibGit2Sharp or git CLI)") — the on-disk contract is UNCHANGED: plain files + a real `.git` repo. **License:** the managed wrapper is MIT; the bundled libgit2 native is **GPL-2.0-with-linking-exception** (unlimited permission to link and distribute the combination — NOT the MIT family; flagged for user review before distribution, tinyasr-row precedent). **Interop** is pinned in both directions by `GitVaultClientInteropTests` (runs the real `git` binary): a CLI-created repo accepts libgit2 init/add/commit/status/count; a libgit2-created repo is fully readable by the CLI (log/show/status/rev-list, byte-identical blob under the vault's `* -text`). **Preserved semantics:** local identity Eva/eva@localhost; "nothing to commit" → false (`EmptyCommitException` + an unborn-HEAD guard — never an empty root commit); porcelain v1 XY lines incl. the CLI's staged-rename detection; exact-root `IsRepositoryAsync` (case-insensitive on Windows, the qa/out/ parent-repo guard); 7-char `--oneline` hashes. **Deliberate, unobservable differences:** libgit2 lists untracked files individually instead of the CLI's `?? dir/` collapse (consumers test membership/emptiness only), and paths are not C-quoted (vault paths are generated ASCII-safe). **Error-shape deviation (review M3):** `CommitCountAsync`/`LogOnelineAsync` degrade to `0`/`[]` only for the not-found/unborn state; any OTHER failure throws `VaultException` (`git rev-list failed`/`git log failed`) — slight hardening over the old CLI wrapper, which degraded to `0`/`[]` on ANY nonzero exit; `LastCommitAsync`'s callers already handle `VaultException` (the 10B pattern). **Threading:** libgit2's Repository is not thread-safe → every operation opens and disposes its own instance (VaultStore's `_writeLock` serializes writes, but the read methods are public and tests call them directly); fresh instances also keep index/refs/HEAD fresh against interleaved external CLI operations (a cached instance would hold a stale in-memory index). **Measured:** 829 → 129 ms per committed write (6.4×, two interleaved passes) — the remainder is genuine commit work + file I/O + Defender scanning of new `.git` files, not spawns. Native binaries ship via `LibGit2Sharp.NativeBinaries` 2.0.324 (`runtimes/<rid>/native/git2-*.dll`, win-x64 + linux/osx/arm variants, ~2.0 MB per RID) — the app no longer needs an installed git |
| **Collector: unavailable adapters retry after a short delay, not the full poll interval (2027-01-01, §6.10)** | User-observed defect, lead-verified at file:line: `RequestCollectorService` stamped the per-type due gate BEFORE `CollectAsync`, so an adapter reporting `CollectorUnavailableException` (M365 off / no sign-in / consent lost; JIRA/GitLab credentials missing or refused) consumed the FULL `pollIntervalMinutes` slot — the RAM-only Graph Explorer token (re-pasted after every restart) pasted 1 s after a scan made the user wait up to 60 min behind "not signed in" while nothing collected. Fix: the unavailable catch rolls the stamp back to `now - pollInterval + UnavailableRetryDelay` (new constant, 60 s, `public static readonly`) → the next attempt lands after the short delay. Sound because the LOCAL prerequisite gates (graph: disabled/account; jira/gitlab: missing credentials) throw before any network call; the post-network credential-refusal paths (401/403, consent lost mid-call — all three adapters map those to the unavailable class) retry with one bounded call per delay — negligible against any API rate limit. No config key (documented decision): the constant covers every type — a user who wants faster retries shortens `pollIntervalMinutes`, and the parser's floor (1 min) equals the delay, so the rollback is a no-op there. The hourly log throttle counts WARNINGS, not attempts (`ShouldLogUnavailable`/`_lastUnavailableLog` unchanged — 60 retries in an hour still log once); a successful collect still clears the throttle state; the generic `Exception` path keeps the full poll cadence (a transient failure is not a user-restorable state); the success and adapter-not-registered paths are unchanged. No API/contract change |
| **Wave 13 window controls: DPI-aware placement, taskbar-minimize ✕, sticky 🗖, compact mode, move handle, icon-less NW resize (2027-01-02, §5.1)** | Six user requests on the work machine (175 % display). (1) **Placement unit contract:** `IScreen.WorkingArea` is PHYSICAL px while `Window.Width/Height` are DIP — `WidgetPlacement` now converts with `screen.Scaling` before the corner math (the mix parked the 400×156-DIP window at R=4124 on a 3840-px work area — measured; after the fix R=3812, fully inside). (2) **✕ = minimize to taskbar** (Teams-style), glyph centered, red hover wash removed; the old hide-to-tray ✕ — and with it `IWindowActions.HideToTray` + `TrayController.HideToTray` — are REMOVED as dead code (the tray menu is Show/Open Maximized/Quit; only Quit ends the process). (3) **🗖 sticky maximized view:** Chromium app-mode launch (Edge first via App Paths, then Chrome) PLUS launcher-side window tracking — the window it opened is remembered (hwnd + owning pid) and re-activated on later clicks instead of spawning duplicates, because Chromium's own app-window reuse proved UNRELIABLE on the work machine's Edge (startup boost handoff opened a fresh window per click — measured 5→6→7 windows). The hwnd-recycling guard (pid + live `msedge`/`chrome` process check) prevents misdirected re-activation after the app window is closed. The track pass POLLS (500 ms cadence, 10 s bound, cancelled by a newer launch) instead of a single diff — measured app-mode handoff latencies on the work machine are 1.0–2.1 s (startup boost → running browser), so a fixed-delay diff would sit inside the band and miss the slow end; polling stays best-effort (consequence of a wrong guess: a misdirected re-activation, never data loss). Caveat found while verifying: the launched bootstrap inherits the shell's kill-on-close job object, so closing the widget WITHIN the handoff window aborts the launch (Edge's late recovery may still surface the window minutes later) — in normal use the widget stays open and the window lands in ~1 s (measured with the widget alive: t+1 s). The ▾ "new chat" action keeps plain `Open` DELIBERATELY — re-activation cannot navigate to the just-started conversation. (4) **🗕/🗗 compact mode:** window shrinks to the AUTO icon-row height (NOT `MainGrid`'s — row 1 is a STAR row that keeps the remainder with its child hidden; measured 142.28 DIP), parks bottom-right, stays draggable, resize gated; 🗗 restores the pre-compact size clamped fully into the work area. The layout applies via `Dispatcher.UIThread.Post` with a stale-state guard + bounded retry: the rows' `IsVisible` bindings activate only when the window SHOWS — later than the code-behind subscription — so a synchronous apply measured stale rows. (5) **✥ move handle** (press-and-drag, `BeginMoveDrag`). (6) **Top-left resize corner without an icon:** `BeginResizeDrag(NorthWest)` is a NO-OP on this frameless Windows window (Avalonia gates the resize drag on `IsResizable` — which also means the compact gate must set `CanResize = true` again on restore, review M1) — the corner runs an explicit capture-based loop: screen-space delta reconstruction (window-relative deltas feed back while the window moves under the cursor — measured +208 DIP on a 45 DIP drag), scale captured at press, min-size clamp, SE corner pinned, `PointerCaptureLost` ends the drag. i18n: `tooltip.minimize`/`move`/`compact`/`expand` EN+DE; `tooltip.hide` retired; the Wave-4 retired-key assertion for `tooltip.minimize` is lifted (the key has live semantics again) |
| **Wave 14 cosmetic UI pass: four-corner grips, 400×118 content-hugging widget, separator gone, neutral send, dark reconnect modal (2027-01-02, §5.1)** | Eight user requests on the work machine. (1) **Widget shrink + prompt parity:** default/min height 156 → **118 DIP** (700×206 px @175 %) so the prompt text area equals the flanking 60-DIP button clusters; Row 1 stays STAR (grows on resize); harness size constants + prompt-click coords follow (qa/widget_windows.py live-green; the qa/run.sh X11 section refreshed with live-verification deferred to the next Linux re-verification). (2) **Dark reconnect modal:** the framework's shadow-root white dialog (dark-theme text on white ≈1.1:1) is replaced by App.razor shipping its own `#components-reconnect-modal` element — blazor.web.js (10.0.16, verified against the shipped file) drives that element when present; dark panel + violet ripple + 7 `reconnect.*` i18n keys EN+DE; `rejected` (server restarted → circuit unknown) auto-reloads mirroring the framework's own dialog, Retry mirrors the shadow `retry()` chain; the state-changed event is listened for ON the element (non-bubbling). (3) **Four-corner resize, SE grip dot removed:** the Wave-13 NW manual loop generalized to all four transparent 8×8 grips (per-corner bounds math, min + WORK-AREA clamps, compact gate, grips under the popup overlay in z-order); code-review verified every clamp/inversion/stuck-loop path. (4) **Separator above the hint strip removed** (user request). (5) **📎 glyph clip fixed** via LineHeight 15→20 (the line box, not the cell, clipped it; cell stays 28×28). (6) **Send button de-colored** from the violet round to the neutral `capture-btn` family, icon centered. (7) **Flyout ✕ centered** — content-alignment setters first, then a vector `Path` (the residual after setters was the glyph's asymmetric ink, measured −1.1/+0.9 DIP). (8) **Harness race hardening:** `requests-action-approve-confirm` lost 3× to the proposer loop in wave14 (product handled it per contract — clean 409 + abort-commit); setup now retries 7× with backoff and carries the 409 reason. Review: code-review SHIP (0 blockers, 6 NITs), qa targeted gate green at the new geometry + full harness 114/1/8 (the 1 fail = the harness race), ui-review SHIP-WITH-POLISH 8/10. Gate: user decision — reduced gate for cosmetic waves (focused parity/contract tests + targeted surface gate + broad-screenshot safety net), AGENTS.md process rule 10. **Follow-up (same day): the reduced-gate verdict was FAIL on one MAJOR — the popup-dim dismiss was dead** (0×0 dim arrange rect + overlay cards overflowing the 118-DIP widget); fixed by retiring the in-widget overlay and moving the Prompts / cache / worklog-confirm cards into owner-child popup windows (`WidgetPopupKind.Prompts/Cache/WorklogConfirm`, centered-above-widget placement with flip-below); two probe-caught bugs fixed en route (DIP-as-px re-positioning in both popup controllers; a `HasNoCacheRows` notification race that painted "cache is empty" over real rows). Driver: `park_onscreen()` before the ✕ check and a focus-gated flyout type→send retry ladder (both wave-14 gate probe artifacts, product proven good). Clean targeted widget gate after the fix: **21 pass / 0 fail / 2 retire-skips**; focused `WidgetViewModelTests` 52/52. |

---

## 17. First Steps on Linux

1. **Prerequisites:** Linux; **.NET 10 SDK**; Git; a .NET-capable IDE such as VS Code or Rider; for dev: Python 3.11+; optionally CUDA Toolkit or the CUDA build from llama.cpp releases.
2. **Create repo:** `git init`, structure from §12, commit this document as `SPECS.md`.
3. **Phase-0 spike first** (§14): download the Linux llama-server release + VisionPsy2 GGUF + mmproj, then run a small test: screenshot file → downscale → `POST /v1/chat/completions` with image → parse JSON → measure time. Start the spike's llama-server **CPU-only** (`-ngl 0`) — the dev GPU is occupied by the user-managed Strata server (§8 Linux-dev-machine note) — and record the CPU latencies in the spike report. **Only build UI after the spike is green.**
4. **Skeleton (Phase 1):** three projects — `Eva.Backend` (`net10.0`, Generic Host + Kestrel + DI + Serilog + Git vault repositories + SQLite cache, MockProvider wired in), `Eva.Web` (Blazor app served by the backend), `Eva.Shell` (`net10.0`, Avalonia 11.x: minimal thin-client shell — tray icon + widget chrome rendered with mock counters via the backend REST/SSE API).
5. **Continue on Linux:** implement phases 2–6 in order (§14), using the Linux capture/audio fallbacks and manually attached screenshots where required.
6. **Windows switch (Phase 7):** move to the Windows work machine, install Windows 10 19041+/11 + .NET 10 SDK + Git + Visual Studio 2026 (or Rider), verify the backend, Avalonia shell and Blazor UI unchanged, and validate Windows-specific paths and Credential Manager secrets. Only then implement phases 8–11.

**For AI-assisted development:** feed this document as context into every session. Open points are collected in §18 — resolve the ones that affect architecture first.

---

## 18. Open Questions

The decisions from the 2026-12-20 clarification session are recorded in the Decision Log. Remaining items:

1. **Roadmap Ready Tracker:** verify the JIRA board ID and the Initiative start/end date fields on Windows.
2. **JIRA:** verify Cloud vs. Server/Data Center and auth mode (PAT/API token/OAuth) on Windows.
3. **GitHub Copilot:** decided (SDK, §16). Still open: a real signed-in chat turn with the corporate account and whether the organisation approves an own OAuth app.
4. **M365 admin consent:** pending; Phase 9 part B is built against fakes only. After consent, verify on the real tenant: broker sign-in, streaming format of `chatOverStream`, unread counts, mail draft, Teams deep link. The Phase-9 DoD is not met until then.

Resolved/removed from the open-question list:

- Feature list; Teams unread semantics; action-handler scope; Azure OpenAI priority; JIRA project/base URL; Git vault; code signing (removed); counter click behavior; recording policy; template editing UX; and Blazor rendering mode.
- SPECS2 §11 open questions (Phase 10): **ReviewApp UI** — decided: the Blazor Requests tab (§5.5 Tab 5 / §6.10); **Proposer LLM provider/model** — decided: the existing provider abstraction (§6.3, config-selected, MockProvider default per §13). Remaining SPECS2 items (`.ptr` extension, no `04-Completed`, wiki in the repo) are adopted as written (§6.10).

## 19. Future Ideas / Exploration

The following items are **not committed to the current roadmap**. They are recorded for future product and technical exploration.

| # | Idea | Notes / open questions |
|---|---|---|
| 1 | **Three additional status counters** | Add counters for **laptop vulnerabilities**, **Veracode vulnerabilities — static**, and **Veracode vulnerabilities — SCA**. Sources, authentication, data semantics, polling intervals and click targets still need to be defined. |
| 2 | **AI-assisted ToDo execution with human verification** | Whenever possible, the AI should first propose how to complete a ToDo item. The user must confirm that proposal before execution. After execution, the user must verify the result before the item can be marked complete. The workflow should preserve proposal, confirmation, execution outcome and verification status. |
| 3 | **Read Aloud button in Chat** | The Chat tab must provide a clearly visible **Read Aloud** button for the currently displayed text/answer. It should use the existing TTS sidecar and allow the user to stop or replay playback. |
| 4 | **Investigate Work Log classification paths** | Compare whether Work Log entries should be categorized by **VisionPsy2** or by the normal AI model (currently **Strata Qwen on Linux**). Evaluate accuracy, latency, privacy, model coexistence and consistency for screenshot-based versus window-context-based classification. |
| 5 | **Evaluate a decision model for Work Log categorization** | Investigate [`laya-typed-decisions`](https://huggingface.co/convaiinnovations/laya-typed-decisions) as a dedicated decision model for Work Log categorization. Compare it against VisionPsy2 and the normal chat model, including schema adherence, latency, resource use and quality. |
| 6 | **Tool-native task logging and ToDo-driven Work Log** | When tool use is reliable, require the AI/tool layer to create a ToDo entry for every task it performs. Explore using the ToDo history as the primary Work Log source so the user does not need to rely on screen capture/OCR. The tool should retain enough structured context (task, result, timestamps, project, source tool and outcome) for learning and better automation. Define opt-in/permission boundaries, data retention, duplicate suppression, editing and how manual or non-tool work is represented. |
| 7 | **Two-hour audio ring buffer with on-demand transcription** | Maintain a configurable, RAM-only ring buffer of recent microphone/system audio (initial exploration target: two hours). When the user identifies a topic or misses something in an all-hands meeting, allow an explicit request to transcribe the past `N` seconds and create a ToDo entry or return the related transcript. Explore retention/memory limits, source selection, exact timestamp/meeting attribution, partial-segment boundaries, STT latency and cancellation. Audio must never be persisted unless the user explicitly attaches it; the feature must remain opt-in and protect against accidental recording/transcription. |

---

## Appendix A: Model Sources

| Model | Source | Size |
|---|---|---|
| VisionPsy2-850M-GGUF | `huggingface.co/qvac/VisionPsy2-850M-GGUF` (`VisionPsy2-850M-q4_k_m-imat.gguf` + `mmproj-VisionPsy2-850M-q8.gguf`) | ~578 MB |
| VisionPsy2-490M-GGUF (speed option) | `huggingface.co/qvac/VisionPsy2-490M-GGUF` | ~360 MB |
| Gemma 4 E4B-it (chat + vision LLM, built-in `gemma4-e4b-it`) | `huggingface.co/unsloth/gemma-4-E4B-it-GGUF` @ `bfc15c382204943c3a8fff0c750b94ae2364d7a3` (`gemma-4-E4B-it-Q4_K_M.gguf` + `mmproj-F16.gguf`) | ~6.0 GB; Apache 2.0 |
| Nemotron-3-Embed-1B-Q4_K_M-GGUF | `huggingface.co/zenmagnets/Nemotron-3-Embed-1B-Q4_K_M-GGUF` (`nemotron-3-embed-1b-q4_k_m.gguf`) | ~715 MiB; OpenMDW-1.1; independent conversion, not official NVIDIA GGUF |
| Whisper large-v3-turbo (faster-whisper) | via HuggingFace / `faster-whisper` download (int8) | ~0.6–1.6 GB |
| Libra-TTS | `huggingface.co/Ekam/Libra-TTS` (+ `github.com/ekambrar100/Libra-TTS`, pin revision) | ~1–1.5 GB |
| llama-server | `github.com/ggml-org/llama.cpp/releases` (win-x64, CPU or CUDA) | 10–300 MB |

## Appendix B: llama-server Quickstart (Spike)

```powershell
# 1) Download models (adjust to your models/download.ps1)
# 2) Start server:
llama-server.exe -m .\models\VisionPsy2-850M\VisionPsy2-850M-q4_k_m-imat.gguf `
  --mmproj .\models\VisionPsy2-850M\mmproj-VisionPsy2-850M-q8.gguf `
  --host 127.0.0.1 --port 8123 -c 8192 -ngl auto

# 3) Test request (image as base64 or path):
curl http://127.0.0.1:8123/v1/chat/completions `
  -H "Content-Type: application/json" `
  -d '{\"model\":\"visionpsy2\",\"messages\":[{\"role\":\"user\",\"content\":[{\"type\":\"image_url\",\"image_url\":{\"url\":\"file:///C:/path/snapshot.png\"}},{\"type\":\"text\",\"text\":\"Describe what app and task is shown. Reply JSON only.\"}]}]}'
```

*(Verify image-passing formats for llama.cpp/VisionPsy2 during the spike — `file://` vs. base64 vs. multipart; the QVAC repo `tether-ai-research/qvac-visionpsy2` examples are authoritative.)*

---

*End of SPECS.md — when changing things: update the decision log (§16) so the document keeps its context function.*
