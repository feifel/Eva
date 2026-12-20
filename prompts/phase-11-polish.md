# Phase 11 — Polish & distribution

**Platform:** Windows
**Spec refs:** SPECS.md §9 (security), §10 (i18n), §11 (distribution), §13 (testing), §15 risks 5/10/11, §14 phase 11

## Mission

1. **Inno Setup installer** (§11): backend + Avalonia shell + sidecar exe + llama-server
   binary, **no models**; first-run model downloads with progress (manifest + SHA256,
   `%LOCALAPPDATA%\Eva\models`); offline installer variant (~3.5 GB) for
   firewalls/air-gap.
2. **Code signing** where possible: installer + sidecar exe (PyInstaller false-positive
   risk — §15 risk 10); publish hashes.
3. **Error-handling sweep:** every provider failure degrades gracefully (stale
   indicators, user-visible messages, Serilog context); no unhandled crashes in the
   60 s loop or SSE streams.
4. **i18n** (§10): English complete; German optional string set finished.
5. **Docs:** README, first-run setup guide (hardware detection → `-ngl` recommendation,
   provider sign-in); golden-file test suite (§13) as regression gate for VisionPsy2.
6. **Final sweep:** full `qa` run + `ui-reviewer` score + `code-reviewer` security pass
   over the §9 checklist.

## Definition of Done (SPECS.md §14)

- `Eva-Setup.exe` installs cleanly on the target machine

## How to work

- `platform-engineer` (installer, signing, offline variant), then `ui-engineer` (i18n
  polish), then `backend-engineer` (error handling) — one at a time; finish with the
  full verification sweep (qa + ui-reviewer + code-reviewer).

## Verification before phase end

- Clean-machine install test; full `qa` PASS; `code-reviewer` final §9 security pass;
  `ui-reviewer` final score.

## Report

Final report: install test results, QA verdict, security checklist status, i18n
coverage, remaining known weaknesses.
Commit: `Phase 11: polish & distribution`.