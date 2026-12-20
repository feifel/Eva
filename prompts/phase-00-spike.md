# Phase 0 — Spike: llama-server + VisionPsy2 vision path

**Platform:** Linux
**Spec refs:** SPECS.md §6.1 (VLM JSON schema), §6.6 (llama-server), §8 (budget), §14 phase 0, Appendix A (model sources), Appendix B (quickstart)

## Mission

Prove the vision path **before any product code** — a throwaway console/mini-app:

1. Connect to a llama-server running VisionPsy2-850M Q4_K_M-imat + mmproj-q8 (download
   per Appendix A if not already running; the dev model server on :8080 is separate —
   do not touch it). Start it **CPU-only** (`-ngl 0`): the dev GPU is occupied by the
   user-managed Strata server (SPECS.md §8 Linux-dev note).
2. Screenshot file → downscale to ≤1024 px long edge → `POST /v1/chat/completions` with
   image → request the §6.1 worklog JSON schema → parse.
3. Measure end-to-end latency per call; iterate the prompt until output is reliable.
   Verify the image-passing format for llama.cpp/VisionPsy2 during the spike (`file://`
   vs base64 vs multipart — see the Appendix B note).
4. Assemble 20 golden screenshots (EN + DE UIs, varied apps) and measure JSON success
   rate against them.

Keep the spike code small and throwaway (e.g. `spike/`); product structure starts in
Phase 1.

## Definition of Done (SPECS.md §14)

- Tick end < 6 s p95 — GPU target (SPECS.md §8); on this CPU-only dev machine record the
  measured CPU latency and treat the gate as the Windows-target value
- JSON success > 90 % on 20 golden screenshots
- Memory usage documented (CPU/RAM here; VRAM from Phase 7/8 on the Windows target)

## How to work

- The spike is small — the lead may implement it directly; use `explore` for
  llama.cpp/VisionPsy2 API details.
- `code-reviewer` is optional here (throwaway code), but a quick pass over the
  measurement script is cheap insurance.

## Report

End with: latency table (p50/p95, CPU-only on this machine), success rate on the 20
golden screenshots, memory footprint (CPU/RAM), the prompt that worked, remaining risks
(e.g. German quality — §15 risk 2).
Commit: `Phase 0: vision spike`.