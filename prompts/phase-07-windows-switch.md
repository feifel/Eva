# Phase 7 — Windows switch

**Platform:** Windows work machine
**Spec refs:** SPECS.md §14 phase 7, §17 (first steps), §6.9 (config paths), §9 (secrets), §15 risk 11 (.NET 10 publish)

## Mission

Move the repository to the Windows work machine and prove the Linux implementation
carries over unchanged:

1. Clone/copy the repo; install prerequisites per §17 (.NET 10 SDK, Git, Visual Studio
   2026 or Rider, Python 3.11+, optionally CUDA Toolkit).
2. `dotnet build` + `dotnet test` green on Windows.
3. Platform-specific config paths: `%APPDATA%\Eva` and `%LOCALAPPDATA%\Eva` (models,
   logs) — verify the path handling works on both platforms behind a small abstraction.
4. Secrets via Windows Credential Manager (DPAPI) — replace/augment whatever dev secret
   storage was used on Linux; nothing in plaintext (§9).
5. Run the full app: tray, widget, Blazor UI, voice sidecar, llama-server lifecycle —
   verify nothing broke. The ModelManager now runs on GPU here (`-ngl <auto>` instead of
   the Linux dev CPU-only mode, SPECS.md §8): verify GPU offload works and measure
   VisionPsy2 latency against the §8 targets (VLM 1–4 s, tick end < 6 s p95).
6. Early publish check (§15 risk 11): self-contained single-file publish of the Avalonia
   shell; two-file publish as fallback.

## Definition of Done (SPECS.md §14)

- Eva runs on Windows with the Linux implementation intact

## How to work

- Mostly a verification phase: the lead coordinates; `qa` runs the full suite + harness;
  `code-reviewer` checks platform-path handling and secret storage; fix small breakages
  directly or delegate per domain.
- Do **not** start Phase 8 work here (no WGC/NAudio yet).

## Report

What broke on Windows (expected: small things), fixes applied, QA verdict, remaining
platform risks.
Commit fixes: `Phase 7: windows switch`.