# Phase 3 — Vision & Voice sidecars

**Platform:** Linux
**Spec refs:** SPECS.md §6.5 (voice), §6.6 (model manager), §5.2 (Talk button), §5.3 (templates 1/6), §5.4 (audio), §14 phase 3, §15 risks 5–6

## Mission

1. **ModelManager + llama-server lifecycle** (§6.6): manifest downloads with SHA256 +
   resume, dynamic free port, API-key header, VisionPsy2 resident by default,
   127.0.0.1-only. On Linux the ModelManager spawns llama-server **CPU-only**
   (`-ngl 0`): the dev GPU is occupied by the user-managed Strata server
   (SPECS.md §8 Linux-dev note); "resident" means resident in RAM.
2. **Vision path:** VLM classification via `IVisionProvider` → OpenAiCompat on the local
   llama-server; template 6 "Extract the text from the Screenshot"; screenshot→todo
   (manual image attach on Linux — WGC capture comes in Phase 8).
3. **Voice sidecar** (§6.5): Python FastAPI (faster-whisper large-v3-turbo int8 +
   Libra-TTS + OpenAI-audio-form wrapper) with `/health`, `/v1/models`,
   `/v1/audio/transcriptions`, `/v1/audio/speech`; lazy loading; pinned revisions.
4. **Voice UX:** Talk button (STT → editable transcript lands in the prompt input),
   Read-aloud TTS (template 1). Microphone capture stays in .NET behind
   `IAudioCaptureProvider` (Linux implementation: whatever works — PipeWire/PulseAudio/
   ALSA — behind the interface).

## Definition of Done (SPECS.md §14)

- VLM classifies and extracts text from attached screenshots
- Screenshot→TODO works with a manually attached image on Linux
- Speech command (EN default, DE optional) → transcript → prompt
- TTS reads text aloud

## How to work

- `platform-engineer` (ModelManager, llama-server lifecycle, sidecar process lifecycle,
  mic capture), then `voice-engineer` (sidecar), then `backend-engineer` (vision provider
  wiring, template 6) — one at a time.
- Measure faster-whisper latency on this machine and document it (§15 risk 6).

## Verification before phase end

- `qa`: attach screenshot → extraction works; Talk → transcript → prompt; read-aloud
  produces audio. `code-reviewer`: sidecar contract, lifecycle races. `ui-reviewer`:
  Talk/recording indicator states.

## Report

What changed, QA verdict, latency numbers (VLM + STT + TTS), DoD status, known gaps.
Commit: `Phase 3: vision & voice sidecars`.