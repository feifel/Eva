# Phase 8 — Windows capture & audio

**Platform:** Windows only
**Spec refs:** SPECS.md §5.2 (attachments), §5.4 (recording toggles), §6.1 (pipeline), §6.2 (WGC), §7 (interfaces), §14 phase 8

## Mission

1. **`IScreenCaptureProvider` WGC implementation:** per-monitor DPI aware, correct frame
   lifetimes, per-window/per-monitor/region targeting; P/Invoke window titles/process
   (`GetForegroundWindow`, `GetWindowText`, `GetWindowThreadProcessId`, `EnumWindows`).
2. **`IAudioCaptureProvider` NAudio/WASAPI:** microphone + system-audio loopback
   (default render device; off by default — §15 risk 12), device-loss recovery.
3. **Screen recording toggle (⏺ Rec 60s):** the full automatic 60 s worklog tick —
   stage 0 window info + stage 1 WGC snapshots → VLM; idle detection via
   `GetLastInputInfo` (suggestion only; the toggle is authoritative).
4. **UI:** Screen attachment button (§5.2); Partial-screenshot overlay (Avalonia shell:
   transparent fullscreen, drag rectangle, Esc cancels) + backend crop/downscale to
   ≤1024 px.

## Definition of Done (SPECS.md §14)

- 60 s tick stable over a workday; region capture works; VRAM policy holds

## How to work

- `platform-engineer` leads (WGC, NAudio, overlay, window titles), then `backend-engineer`
  (tick wiring, idle detection), then `ui-engineer` (attach button, overlay UX) — one at
  a time.
- Workday stability is a **manual** verification — the QA harness cannot cover 8 hours;
  run a real usage pass and log observations (entries missed, latency spikes, VRAM).

## Verification before phase end

- `qa` + `code-reviewer` (WGC frame lifetimes, WinRT/COM threading, NAudio buffer
  handling, privacy rules §6.1); real-world tick log reviewed.

## Report

What changed, QA verdict, workday tick results (entries, misses, latency p95, VRAM),
DoD status.
Commit: `Phase 8: windows capture & audio`.